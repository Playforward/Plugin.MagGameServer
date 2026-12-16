using BotBrain.Core;
using BotBrain.Core.Loadouts;
using BotBrain.Protocol;
using Plugin.MagGameServer.Battle;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// MAG custom loadouts (WO 2026-12-09): the catalog the brain is told, MAG's
/// 22-slot judge, the soldier rules, and the real brain planning against them.
/// </summary>
public sealed class BotLoadoutTests
{
    public static TheoryData<string> Versions => new() { "v100", "v212" };
    private static MagClientVersion V(string v) => v == "v100" ? MagClientVersion.Retail : MagClientVersion.Patch212;
    private static readonly MagSettings Settings = new();

    private static MagRules Rules(MagClientVersion version) => new(Settings, MagSkillTable.Embedded(version));

    private static MagCharacter Rookie(MagClientVersion version, sbyte faction, int level = 1)
    {
        MagCharacter soldier = new() { Faction = faction };
        soldier.GrantStartingSkills(Rules(version));
        if (level > 1)
            soldier.RaiseToLevel(level, Rules(version));
        return soldier;
    }

    private static IReadOnlyList<ushort[]> Kits(GameData data, int faction) => data.CharacterClasses.Find(faction, data.CharacterClasses.Mag)!.DefaultLoadouts;

    private static Persona PersonaOf(PlayArchetype archetype, int nth = 0) =>
        Enumerable.Range(1, 200_000).Select(i => Persona.Generate((ulong)i * 7919)).Where(p => p.Archetype == archetype).Skip(nth).First();

    // ---- MAG's data agrees with itself ----

    [Theory]
    [MemberData(nameof(Versions))]
    public void Every_PMC_s_default_kits_are_legal_for_a_level_one_soldier(string v)
    {
        MagClientVersion version = V(v);
        GameData data = GameData.For(version);
        MagLoadoutValidator judge = new(data, MagSkillTable.Embedded(version));
        for (sbyte faction = 0; faction < 3; faction++)
        {
            IReadOnlyList<ushort[]> kits = Kits(data, faction);
            MagCharacter rookie = Rookie(version, faction);
            for (int k = 0; k < kits.Count; k++)
            {
                List<string> errors = judge.Validate(new MagLoadout { Items = [.. kits[k]] }, rookie, kits);
                Assert.True(errors.Count == 0, $"{v} PMC {faction} kit {k}: {string.Join("; ", errors)}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public void The_catalog_is_complete_and_self_consistent_for_every_PMC_pairing(string v)
    {
        MagClientVersion version = V(v);
        GameData data = GameData.For(version);
        MagSkillTable table = MagSkillTable.Embedded(version);
        BotSoldierRules soldiers = new(data, Settings);
        foreach (int[] factions in new[] { new[] { 0, 1 }, [0, 2], [1, 2], [2, 0], [0, 1, 2] })
        {
            LoadoutRulesSpec rules = BotLoadoutCatalog.BuildRules(data, table, factions);
            Assert.Equal(v == "v100" ? 3400 : 34, rules.Budget);
            Assert.Equal(5, rules.SlotCount);
            Assert.False(rules.AllowMidMatchEdit);
            LoadoutCatalog catalog = new(rules);
            Assert.Equal(rules.Catalog.Count, catalog.Items.Count); // ids unique
            foreach (CatalogItemSpec item in rules.Catalog)
            {
                Assert.All(item.Categories, c => Assert.True(catalog.Categories.ContainsKey(c), $"{item.Label}: category {c}"));
                Assert.All(item.Tags, t => Assert.True(LoadoutTags.IsKnown(t), $"{item.Label}: tag {t}"));
                Assert.All(item.CompatibleParents ?? [], p => Assert.True(catalog.Items.ContainsKey(p), $"{item.Label}: parent {p}"));
                Assert.All(item.PrereqIds ?? [], p => Assert.True(catalog.Items.ContainsKey(p), $"{item.Label}: prerequisite {p}"));
                foreach ((string category, string child) in item.RequiredChildren ?? [])
                {
                    Assert.True(catalog.Categories.ContainsKey(category), $"{item.Label}: required category {category}");
                    Assert.True(catalog.Find(child)?.Categories.Contains(category) == true, $"{item.Label}: required {child} in {category}");
                }
                Assert.All(item.Teams ?? [], t => Assert.InRange(t, 0, factions.Length - 1));
                if (BotLoadoutCatalog.ItemOf(item.Id) is int id)
                    Assert.InRange(id, 0, 0xFFF);
            }
            // The brain's own judge agrees with MAG's about every PMC's default kits.
            for (int team = 0; team < factions.Length; team++)
            {
                MagCharacter rookie = Rookie(version, (sbyte)factions[team]);
                LoadoutStateMessage state = soldiers.State(rookie, null, 0);
                LoadoutHoldings holdings = new(catalog, state, team);
                foreach (ushort[] kit in Kits(data, factions[team]))
                {
                    List<string> errors = LoadoutValidator.Validate(catalog, MagLoadoutValidator.FromMag(new MagLoadout { Items = [.. kit] }, 0, true), holdings, state.BudgetOverride);
                    Assert.True(errors.Count == 0, $"{v} PMC {factions[team]}: {string.Join("; ", errors)}");
                }
            }
        }
    }

    // ---- MAG's judge ----

    private sealed record Bench(GameData Data, MagLoadoutValidator Judge, IReadOnlyList<ushort[]> Kits)
    {
        public ushort Id(string name) => (ushort)Data.Items.FindByName(name)!.Id;
        public MagLoadout Kit0 => new() { Items = [.. Kits[0]] };
    }

    private static Bench BenchOf(MagClientVersion version, int faction)
    {
        GameData data = GameData.For(version);
        return new Bench(data, new MagLoadoutValidator(data, MagSkillTable.Embedded(version)), Kits(data, faction));
    }

    /// <summary>The dearest free loadout a rookie can put together: over any budget MAG sets.</summary>
    private static MagLoadout Overloaded(Bench b, MagCharacter rookie)
    {
        MagLoadout l = b.Kit0;
        ItemArmoryFaction armory = b.Data.Items.ArmoryOf(rookie.Faction)!;
        ItemData? Dearest(int slot, Func<ItemData, bool>? also = null) => armory.Equipment
            .Select(e => (Entry: e, Item: b.Data.Items.Find(e.Item)!))
            .Where(x => x.Item.ItemSlots.Contains(slot) && b.Judge.Owns(rookie, x.Item) && (also?.Invoke(x.Item) ?? true))
            .OrderByDescending(x => x.Entry.BudgetCost).Select(x => x.Item).FirstOrDefault();
        ItemData primary = Dearest(0)!, heavy = Dearest(3)!, gear1 = Dearest(4)!, gear2 = Dearest(5, i => i.Id != gear1.Id)!, armour = Dearest(12)!;
        l.Items[0] = (ushort)primary.Id;
        l.Items[14] = primary.Details?.RequiredSight is { } sight ? b.Id(sight) : MagLoadout.Empty;
        for (int s = 15; s <= 17; s++)
            l.Items[s] = MagLoadout.Empty;
        l.Items[3] = (ushort)heavy.Id;
        l.Items[21] = heavy.Details?.RequiredSight is { } hs ? b.Id(hs) : MagLoadout.Empty;
        l.Items[4] = (ushort)gear1.Id;
        l.Items[5] = (ushort)gear2.Id;
        l.Items[12] = (ushort)armour.Id;
        l.Items[13] = (ushort)armory.Equipment.Select(e => b.Data.Items.Find(e.Item)!).First(i => i.Details?.ArmorDependency == armour.Name && b.Judge.Owns(rookie, i)).Id;
        l.Items[10] = l.Items[11] = MagLoadout.Empty;
        return l;
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public void MAG_s_judge_refuses_every_broken_rule(string v)
    {
        MagClientVersion version = V(v);
        Bench b = BenchOf(version, 0);
        MagCharacter rookie = Rookie(version, 0);
        List<string> Errors(MagLoadout l, MagCharacter? who = null) => b.Judge.Validate(l, who ?? rookie, b.Kits);
        MagLoadout With(Action<MagLoadout> change)
        {
            MagLoadout l = b.Kit0;
            change(l);
            return l;
        }

        Assert.Empty(Errors(b.Kit0));
        MagLoadout heavy = Overloaded(b, rookie);
        int budget = b.Judge.BudgetAt(1);
        Assert.Equal(v == "v100" ? 3400 : 34, budget);
        Assert.True(b.Judge.CostOf(heavy, 0) > budget, $"the test loadout costs only {b.Judge.CostOf(heavy, 0)}");
        Assert.Contains(Errors(heavy), e => e.Contains("budget"));

        ushort sverRifle = b.Id("ak103");
        Assert.Contains(Errors(With(l => l.Items[0] = sverRifle)), e => e.Contains("PMC"));
        Assert.Contains(Errors(With(l => l.Items[5] = l.Items[4])), e => e.Contains("both gear slots"));
        Assert.Contains(Errors(With(l => l.Items[14] = MagLoadout.Empty)), e => e.Contains("needs a sight"));
        Assert.Contains(Errors(With(l => l.Items[14] = b.Id("scope_lowfixed_green_default"))), e => e.Contains("does not fit"));
        // Heavy armour, a light armour's uniform and a cap that only fits light armour.
        ushort heavyArmour = b.Id("heavy_armor_green");
        Assert.Contains(Errors(With(l => l.Items[12] = heavyArmour)), e => e.Contains("uniform"));
        ushort lightCap = (ushort)b.Data.Items.All.First(i => i.ArmorySlot == BotLoadoutCatalog.ArmoryApparelHead && i.Faction == 0
            && i.Details?.ValidArmor is { Count: > 0 } va && va.Contains("light_armor_green") && !va.Contains("heavy_armor_green")).Id;
        Assert.Contains(Errors(With(l => { l.Items[12] = heavyArmour; l.Items[13] = (ushort)b.Data.Items.All.First(i => i.Details?.ArmorDependency == "heavy_armor_green").Id; l.Items[10] = lightCap; })),
            e => e.Contains("does not fit heavy_armor_green") || e.Contains("not owned"));
        Assert.Contains(Errors(With(l => l.Items[0] = MagLoadout.Empty)), e => e.Contains("primary"));

        if (v == "v212")
        {
            // Above level and unowned: the Kriss-class SMG of Valor's depot, by price and level.
            ItemArmoryEntry dear = b.Data.Items.ArmoryOf(0)!.Equipment.First(e => (e.Price ?? 0) > 0 && e.Level > 1 && b.Data.Items.Find(e.Item)!.ItemSlots.Contains(0)
                && b.Data.Items.Find(e.Item)!.Details?.RequiredSight is { } rs && b.Data.Items.Find(b.Kits[0][14])!.Name == rs);
            Assert.Contains(Errors(With(l => l.Items[0] = (ushort)dear.Item)), e => e.Contains("not owned"));
            MagCharacter rich = Rookie(version, 0);
            rich.AwardCash(100_000);
            Assert.True(rich.TryPurchaseItem((ushort)dear.Item, MagArmory.Embedded(version)!, out string why), why);
            Assert.Contains(Errors(With(l => l.Items[0] = (ushort)dear.Item), rich), e => e.Contains("from level"));
            rich.RaiseToLevel(dear.Level, Rules(version));
            Assert.Empty(Errors(With(l => l.Items[0] = (ushort)dear.Item), rich));
        }
        else
        {
            // 1.00: an item no skill bought yet is not owned.
            ushort locked = (ushort)b.Data.Items.ArmoryOf(0)!.Equipment.Select(e => b.Data.Items.Find(e.Item)!)
                .First(i => i.ItemSlots.Contains(0) && !b.Judge.Owns(rookie, i) && i.Details?.RequiredSight is { } rs && b.Data.Items.Find(b.Kits[0][14])!.Name == rs).Id;
            Assert.Contains(Errors(With(l => l.Items[0] = locked)), e => e.Contains("not owned"));
        }
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public void A_brain_loadout_becomes_22_legal_slots_and_survives_the_wire(string v)
    {
        MagClientVersion version = V(v);
        Bench b = BenchOf(version, 1);
        MagCharacter rookie = Rookie(version, 1);
        CustomLoadoutSpec spec = MagLoadoutValidator.FromMag(new MagLoadout { Items = [.. b.Kits[0]] }, 2, true);
        spec.Slots.Remove(BotLoadoutCatalog.PrimarySight); // the translator puts the required sight back
        spec.Slots.Remove(BotLoadoutCatalog.Uniform);      // and a uniform worn over the armour
        MagLoadout? loadout = b.Judge.Accept(spec, rookie, b.Kits, out List<string> errors);
        Assert.True(loadout is not null, string.Join("; ", errors));
        foreach (int slot in BotLoadoutCatalog.FixedSlots)
            Assert.Equal(b.Kits[0][slot], loadout!.Items[slot]);
        Assert.NotEqual(MagLoadout.Empty, loadout!.Items[14]);
        Assert.NotEqual(MagLoadout.Empty, loadout.Items[13]);

        ZipperBitWriter writer = new();
        loadout.Write(writer);
        MagLoadout back = MagLoadout.Read(new ZipperBitReader(writer.ToArray()));
        Assert.Equal(loadout.Items, back.Items);
        Assert.All(back.Items.Where(i => i != MagLoadout.Empty), i => Assert.InRange(i, 0, 0xFFF));

        rookie.Loadouts[2] = loadout;
        ZipperBitWriter record = new();
        rookie.WriteRecord(record, version);
        Assert.NotEmpty(record.ToArray());
    }

    [Fact]
    public void A_suppressed_gun_is_quieter_to_the_brain_and_a_label_says_what_a_kit_carries()
    {
        GameData data = GameData.For(MagClientVersion.Patch212);
        MagLoadout kit = new() { Items = [.. Kits(data, 0)[0]] };
        Assert.Equal(0f, BotGear.Loudness(kit, BotGear.PrimarySlot, data.Items));
        kit.Items[16] = (ushort)data.Items.FindByName("large_suppressor1_assault")!.Id;
        Assert.Equal(BotGear.SuppressedLoudness, BotGear.Loudness(kit, BotGear.PrimarySlot, data.Items), 3);
        Assert.True(BotGear.Loudness(kit, BotGear.PrimarySlot, data.Items, soundSignatureModifier: -0.5f) < BotGear.SuppressedLoudness);
        Assert.Equal(0f, BotGear.Loudness(kit, BotGear.SecondarySlot, data.Items));
        string label = BotGear.LabelOf(kit, data.Items);
        Assert.StartsWith(data.Items.Find(kit.Items[0])!.Name, label);
        Assert.Contains("suppressed", label);
    }

    // ---- the real brain against MAG's rules ----

    [Fact]
    public void Five_hundred_bots_of_every_PMC_archetype_and_level_build_only_legal_loadouts_in_both_builds()
    {
        int[] levels = [1, 3, 5, 10, 15, 20, 30, 45, 60];
        int bots = 0;
        Dictionary<string, int> carried = new(StringComparer.Ordinal);
        foreach (string v in new[] { "v100", "v212" })
        {
            MagClientVersion version = V(v);
            GameData data = GameData.For(version);
            BotSoldierRules soldiers = new(data, Settings);
            for (int faction = 0; faction < 3; faction++)
            {
                LoadoutRulesSpec rules = BotLoadoutCatalog.BuildRules(data, soldiers.Table, [faction, (faction + 1) % 3]);
                LoadoutCatalog catalog = new(rules);
                foreach (PlayArchetype archetype in Enum.GetValues<PlayArchetype>())
                    foreach (int level in levels)
                    {
                        Persona p = PersonaOf(archetype, (level + faction) % 4);
                        BotCharacterRecord record = soldiers.NewSoldier($"bot-{v}-{faction}-{archetype}-{level}", p.Name, faction, level, 0, "GameType64");
                        MagCharacter soldier = record.Character;
                        LoadoutStateMessage state = soldiers.State(soldier, record, 0);
                        LoadoutUpdateMessage update = LoadoutMind.Plan(rules, state, p, team: 0);
                        BotSoldierRules.Applied applied = soldiers.Apply(soldier, record, update);
                        bots++;
                        Assert.True(applied.LoadoutErrors.Count == 0, $"{v} PMC {faction} {archetype} L{level}: {string.Join(" | ", applied.LoadoutErrors)}");
                        Assert.Equal(update.Loadouts.Count, applied.LoadoutsSaved);
                        Assert.True(update.Loadouts.Count >= 1);
                        // Items the brain asks for are always ones MAG sells it (skills may meet 1.00's tier rule).
                        Assert.True(applied.Refused.All(r => r.StartsWith("skill:", StringComparison.Ordinal)), $"{v} {archetype} L{level}: {string.Join(", ", applied.Refused)}");
                        foreach (MagLoadout l in soldier.Loadouts)
                            Assert.Empty(soldiers.Judge.Validate(l, soldier, soldiers.DefaultKits(faction)));
                        if (v == "v212" && level == 1)
                        {
                            Assert.Equal(0u, soldier.Cash); // nothing to spend, nothing spent
                            Assert.All(soldier.Loadouts.SelectMany(l => l.Items).Where(i => i != MagLoadout.Empty),
                                i => Assert.Equal(0, data.Items.ArmoryOf(faction)!.Equipment.FirstOrDefault(e => e.Item == i)?.Price ?? 0));
                        }
                        if (v == "v212" && level >= 15)
                            foreach (string tag in soldier.Loadouts.SelectMany(l => l.Items).Where(i => i != MagLoadout.Empty).Distinct()
                                         .SelectMany(i => catalog.Find(BotLoadoutCatalog.IdOf(i))?.Tags ?? []))
                                carried[tag] = carried.GetValueOrDefault(tag) + 1;
                    }
            }
        }
        Assert.True(bots >= 300, $"{bots} bots");
        // Veterans buy and carry the gear people did (2.12's depot).
        foreach (string tag in new[] { "optic_short", "optic_mid", "suppressor", "foregrip", "medkit", "launcher", "armor_med" })
            Assert.True(carried.GetValueOrDefault(tag) > 0, $"no level 15+ bot carries {tag}: {string.Join(", ", carried.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"))}");
    }

    [Fact]
    public void A_level_one_bot_grows_over_five_matches_and_comes_back_from_the_store_as_it_left()
    {
        MagClientVersion version = MagClientVersion.Patch212;
        GameData data = GameData.For(version);
        BotSoldierRules soldiers = new(data, Settings);
        const int faction = 2;
        LoadoutRulesSpec rules = BotLoadoutCatalog.BuildRules(data, soldiers.Table, [faction, 0]);
        Persona medic = PersonaOf(PlayArchetype.Medic);
        string path = Path.Combine(Directory.CreateTempSubdirectory("mag-bot-store").FullName, BotCharacterStore.FileName);
        BotCharacterStore store = new(path);
        BotCharacterRecord record = store.GetOrCreate("bot-medic", faction, version.Protocol, () => soldiers.NewSoldier("bot-medic", medic.Name, faction, 1, 0, "GameType64"), out bool created);
        Assert.True(created);
        MagCharacter soldier = record.Character;
        Assert.Equal(1, soldier.Level);
        Assert.Equal(0u, soldier.Cash);
        (byte Head, byte Voice)? face = null;

        uint xpPerMatch = soldiers.Table.ExperienceForLevel(8) / 5 + 1;
        for (int match = 0; match < 5; match++)
        {
            LoadoutUpdateMessage update = LoadoutMind.Plan(rules, soldiers.State(soldier, record, 0), medic, team: 0);
            BotSoldierRules.Applied applied = soldiers.Apply(soldier, record, update);
            Assert.Empty(applied.LoadoutErrors);
            face ??= (soldier.HeadId, soldier.VoiceId);
            Assert.Equal(face, (soldier.HeadId, soldier.VoiceId)); // identity stays
            Assert.True(record.ProfilePicked);
            Dictionary<string, long> stats = new() { ["EnemiesKilled"] = 9, ["Deaths"] = 6, ["Assists"] = 3, ["Resuscitations"] = 4, ["AmountHealedOther"] = 400, ["BattlesCompleted"] = 1, ["WinsAsAttacker"] = 1 };
            IReadOnlyList<int> ribbons = data.Awards.RibbonsWon(stats);
            soldiers.AwardExperience(soldier, record, xpPerMatch);
            soldiers.RecordGame(soldier, record, new MagGameRecord(-1, "GameType64", "MajorVictory", stats, ribbons, data.Awards.CashFor(ribbons)),
                match < 3 ? "mag_baku_final" : "mag_sver_sup_final");
            store.Save();
        }
        // The matches per level reach the brain (Rule 10: the game counts them, for map familiarity), and are saved.
        Assert.Equal(new Dictionary<string, int> { ["mag_baku_final"] = 3, ["mag_sver_sup_final"] = 2 }, soldiers.State(soldier, record, 0).MapMatches);
        Assert.Equal(3, new BotCharacterStore(path).GetOrCreate("bot-medic", faction, version.Protocol, () => throw new InvalidOperationException("not saved"), out _).MapMatches["mag_baku_final"]);
        Assert.True(soldier.Level >= 7, $"level {soldier.Level}");
        Assert.Equal(5, record.Matches);
        Assert.True(soldier.CareerStats["GameType64"]["EnemiesKilled"] >= 45);
        Assert.Contains(record.RecentUnlocks, u => u.StartsWith("level:", StringComparison.Ordinal));

        // The next seat join: the medic buys what it has saved for and carries it.
        LoadoutUpdateMessage next = LoadoutMind.Plan(rules, soldiers.State(soldier, record, 0), medic, team: 0);
        soldiers.Apply(soldier, record, next);
        int medkit = data.Items.FindByName("medkit")!.Id;
        Assert.True(soldier.HasItem(data.Items.FindByName("medkit")!.Bit), $"bought {string.Join(",", next.BuyIds)}; {soldier.Cash} CP left");
        Assert.Contains(soldier.Loadouts, l => l.Items[4] == medkit || l.Items[5] == medkit);
        Assert.Empty(record.RecentUnlocks); // shown to the brain, cleared
        store.Save();

        // Saved and read back: the very same soldier.
        BotCharacterRecord? again = new BotCharacterStore(path).Find("bot-medic", faction, version.Protocol);
        Assert.NotNull(again);
        Assert.Equal(soldier.Level, again!.Character.Level);
        Assert.Equal(soldier.Experience, again.Character.Experience);
        Assert.Equal(soldier.Cash, again.Character.Cash);
        Assert.Equal(soldier.AvailableItems, again.Character.AvailableItems);
        Assert.Equal(soldier.Skills, again.Character.Skills);
        Assert.Equal((soldier.HeadId, soldier.VoiceId), (again.Character.HeadId, again.Character.VoiceId));
        for (int i = 0; i < 5; i++)
            Assert.Equal(soldier.Loadouts[i].Items, again.Character.Loadouts[i].Items);
        Assert.Equal(record.Medals, again.Medals);
    }

    [Fact]
    public void A_veteran_starts_with_the_points_and_CP_its_level_brings_and_spends_them_under_MAG_s_rules()
    {
        MagClientVersion version = MagClientVersion.Patch212;
        GameData data = GameData.For(version);
        BotSoldierRules soldiers = new(data, Settings);
        BotCharacterRecord record = soldiers.NewSoldier("bot-vet", "Vet", 0, 30, 0, "GameType64");
        MagCharacter soldier = record.Character;
        Assert.Equal(30, soldier.Level);
        Assert.True(soldier.Cash > 0);
        int points = soldier.SkillPoints;
        Assert.True(points >= 30);
        LoadoutRulesSpec rules = BotLoadoutCatalog.BuildRules(data, soldiers.Table, [0, 1]);
        LoadoutUpdateMessage update = LoadoutMind.Plan(rules, soldiers.State(soldier, record, 0), PersonaOf(PlayArchetype.Duelist), team: 0);
        BotSoldierRules.Applied applied = soldiers.Apply(soldier, record, update);
        Assert.Empty(applied.LoadoutErrors);
        Assert.True(soldier.SkillPoints < points, "spent no skill points");
        Assert.Contains(applied.Bought, b => !b.StartsWith("skill:", StringComparison.Ordinal)); // and CP in the depot
    }
}
