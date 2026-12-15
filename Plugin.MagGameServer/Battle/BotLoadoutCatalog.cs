using System.Globalization;
using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's custom loadouts as the brain is told about them (<see cref="LoadoutRulesSpec"/>,
/// WO 2026-12-09 MAG custom loadouts, Part A). Every number comes from the
/// build's data: the armory lists (mag-items.json <c>armory</c>: level, price,
/// loadout cost, group), the items (slots, attachments, required sights,
/// armour ↔ uniform ↔ apparel), the skill table (mag-character-tables.json:
/// skill costs, parents, level prerequisites, the items 1.00's skills
/// unlock) and the level table (the loadout budget, 34 in 2.12 and 3400 in
/// 1.00). Only the tags (what an item is for, how it looks) are this file's
/// reading of names and enums, marked [guess] where they are a guess.
/// Catalog ids: an item's id in decimal; <c>skill:N</c>; <c>head:N</c>; <c>voice:N</c>.
/// </summary>
internal static class BotLoadoutCatalog
{
    public const string Primary = "primary", Secondary = "secondary", Heavy = "heavy", Gear = "gear", Armor = "armor",
        Uniform = "uniform", Headgear = "headgear", Facewear = "facewear",
        PrimarySight = "primary_sight", PrimaryMag = "primary_mag", PrimaryMuzzle = "primary_muzzle", PrimaryUnderbarrel = "primary_underbarrel",
        SecondarySight = "secondary_sight", SecondaryMag = "secondary_mag", SecondaryMuzzle = "secondary_muzzle", HeavySight = "heavy_sight",
        Head = "head", Voice = "voice", Skill = "skill";

    /// <summary>ItemSlot (mag-items.json ITEM_SLOT) of each loadout category; gear fills Gear1 then Gear2.</summary>
    public static readonly IReadOnlyDictionary<string, int[]> SlotsOf = new Dictionary<string, int[]>(StringComparer.Ordinal)
    {
        [Primary] = [0], [Secondary] = [1], [Heavy] = [3], [Gear] = [4, 5], [Armor] = [12], [Uniform] = [13],
        [Headgear] = [10], [Facewear] = [11],
        [PrimarySight] = [14], [PrimaryMag] = [15], [PrimaryMuzzle] = [16], [PrimaryUnderbarrel] = [17],
        [SecondarySight] = [18], [SecondaryMag] = [19], [SecondaryMuzzle] = [20], [HeavySight] = [21],
    };

    /// <summary>The fixed default-kit slots the body fills (Swipe/knife, PDA, C4, Satchel, Parachute): no budget, not the brain's.</summary>
    public static readonly int[] FixedSlots = [2, 6, 7, 8, 9];

    /// <summary>Armory slots (mag-items.json armorySlots) whose items only change the look.</summary>
    public const int ArmoryApparelHead = 4, ArmoryApparelFace = 5, ArmoryUniform = 6;

    /// <summary>
    /// The heads a bot may wear: character_heads.zpr lists 15 (mag-character-appearance.json),
    /// [guess: headID indexes that list, GAME-DATA open question 3].
    /// </summary>
    public const int HeadCount = 15;

    /// <summary>The voices a bot may use [guess: the disc has no voice table (GAME-DATA open question 3); three to the owner's live check].</summary>
    public const int VoiceCount = 3;

    public static string IdOf(int item) => item.ToString(CultureInfo.InvariantCulture);
    public static string SkillIdOf(int skill) => "skill:" + skill.ToString(CultureInfo.InvariantCulture);

    public static int? ItemOf(string id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int item) ? item : null;

    public static int? NumberAfter(string id, string prefix) =>
        id.StartsWith(prefix + ":", StringComparison.Ordinal) && int.TryParse(id.AsSpan(prefix.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : null;

    /// <summary>The rules for a match whose teams are the PMCs <paramref name="teamFactions"/> (team index → faction).</summary>
    public static LoadoutRulesSpec BuildRules(GameData data, MagSkillTable table, IReadOnlyList<int> teamFactions)
    {
        bool economy = data.Items.Armory.Any(a => a.Equipment.Any(e => e.Price is not null));
        int budget = table.Levels.Count > 1 ? table.Levels[1].LoadoutBudget : 0;
        LoadoutRulesSpec rules = new()
        {
            SlotCount = 5,
            Budget = budget > 0 ? budget : null,
            AllowMidMatchEdit = false, // the Supply Depot and the loadout editor are the lobby's, between matches
            CurrencyName = economy ? "CP" : null,
            Categories =
            [
                Cat(Primary, LoadoutRoles.Primary, 1, 1),
                Cat(Secondary, LoadoutRoles.Secondary, 1, 1),
                Cat(Heavy, LoadoutRoles.Heavy, 0, 1),
                Cat(Gear, LoadoutRoles.Equipment, 0, 2),
                Cat(Armor, LoadoutRoles.Armor, 1, 1),
                Cat(PrimarySight, LoadoutRoles.Attachment, 0, 1, Primary, "sight"),
                Cat(PrimaryMag, LoadoutRoles.Attachment, 0, 1, Primary, "magazine"),
                Cat(PrimaryMuzzle, LoadoutRoles.Attachment, 0, 1, Primary, "muzzle"),
                Cat(PrimaryUnderbarrel, LoadoutRoles.Attachment, 0, 1, Primary, "underbarrel"),
                Cat(SecondarySight, LoadoutRoles.Attachment, 0, 1, Secondary, "sight"),
                Cat(SecondaryMag, LoadoutRoles.Attachment, 0, 1, Secondary, "magazine"),
                Cat(SecondaryMuzzle, LoadoutRoles.Attachment, 0, 1, Secondary, "muzzle"),
                Cat(HeavySight, LoadoutRoles.Attachment, 0, 1, Heavy, "sight"),
                Cat(Uniform, LoadoutRoles.Outfit, 1, 1, Armor, "other"),
                Cat(Headgear, LoadoutRoles.Headgear, 0, 1, Armor, "other"),
                Cat(Facewear, LoadoutRoles.Facewear, 0, 1, Armor, "other"),
                new LoadoutCategorySpec { Id = Head, Role = LoadoutRoles.Head, Min = 1, Max = 1, IsProfileSlot = true },
                new LoadoutCategorySpec { Id = Voice, Role = LoadoutRoles.Voice, Min = 1, Max = 1, IsProfileSlot = true },
                new LoadoutCategorySpec { Id = Skill, Role = LoadoutRoles.Skill, Min = 0, Max = MagCharacter.SkillCount, Unique = true },
            ],
        };

        Items items = data.Items;
        // Teams by PMC: an item is for the teams whose PMC's armory lists it.
        Dictionary<int, List<int>> teamsOfFaction = [];
        for (int team = 0; team < teamFactions.Count; team++)
        {
            if (!teamsOfFaction.TryGetValue(teamFactions[team], out List<int>? teams))
                teamsOfFaction[teamFactions[team]] = teams = [];
            teams.Add(team);
        }
        HashSet<int> preorder = [.. items.EntitledGear.Values.SelectMany(p => p).SelectMany(e => e.Items)];
        Dictionary<int, (ItemArmoryEntry Entry, List<int> Teams)> armory = [];
        foreach ((int faction, List<int> teams) in teamsOfFaction)
            foreach (ItemArmoryEntry entry in items.ArmoryOf(faction)?.Equipment ?? [])
            {
                if (!armory.TryGetValue(entry.Item, out var known))
                    armory[entry.Item] = known = (entry, []);
                known.Teams.AddRange(teams);
            }

        // 1.00: which skill (of each PMC) unlocks which item; the cheapest is its prerequisite.
        Dictionary<int, Dictionary<int, MagSkill>> unlockedBy = [];
        bool skillGated = !economy;
        if (skillGated)
            foreach ((int faction, _) in teamsOfFaction)
            {
                Dictionary<int, MagSkill> byBit = unlockedBy[faction] = [];
                foreach (MagSkill skill in table.Skills.Where(s => MagSkillTable.IsAvailable(s, (sbyte)faction)).OrderBy(s => s.Cost))
                    foreach (MagSkillItem unlocked in MagSkillTable.Items(skill, (sbyte)faction))
                        byBit.TryAdd(unlocked.Bit, skill);
            }

        // Weapons by attachment name, for each attachment's compatible parents.
        Dictionary<string, List<int>> parentsOf = new(StringComparer.OrdinalIgnoreCase);
        foreach (int id in armory.Keys)
            if (items.Find(id)?.Details?.Attachments is { } attachments)
                foreach (string name in attachments)
                {
                    if (!parentsOf.TryGetValue(name, out List<int>? parents))
                        parentsOf[name] = parents = [];
                    parents.Add(id);
                }
        Dictionary<string, List<int>> armourByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (int id in armory.Keys)
            if (items.Find(id) is { ItemType: 5 } armour)
            {
                if (!armourByName.TryGetValue(armour.Name, out List<int>? list))
                    armourByName[armour.Name] = list = [];
                list.Add(id);
            }

        int maxLevel = Math.Max(1, armory.Values.Max(a => (int?)a.Entry.Level) ?? 1);
        foreach ((int id, (ItemArmoryEntry entry, List<int> teams)) in armory.OrderBy(kv => kv.Key))
        {
            if (items.Find(id) is not { } item || CategoriesOf(item) is not { Count: > 0 } categories)
                continue;
            int faction = item.Faction ?? teamFactions[teams[0]];
            CatalogItemSpec spec = new()
            {
                Id = IdOf(id),
                Label = item.Name,
                Categories = categories,
                Teams = teams.Distinct().Count() == teamFactions.Count ? null : [.. teams.Distinct().Order()],
                ManifestItemId = BotGear.ManifestId(item, items),
                BudgetCost = entry.BudgetCost,
                UnlockLevel = economy ? entry.Level : 0,
                Price = economy ? entry.Price ?? 0 : 0,
            };
            bool cosmetic = item.ArmorySlot is ArmoryApparelHead or ArmoryApparelFace or ArmoryUniform;
            // A purchase group whose members all cost the parent's price: buying any one buys the parent, which gives them all (MagArmory.GroupOf).
            if (economy && entry.GroupParent is { Length: > 0 } group && SameGroupPrice(items, faction, group))
                spec.PurchaseGroup = group;
            float tier = economy ? Math.Clamp(entry.Level / (float)maxLevel, 0f, 1f) : 0f;
            if (skillGated && !cosmetic && unlockedBy.GetValueOrDefault(faction)?.GetValueOrDefault(item.Bit) is { } skill)
            {
                spec.PrereqIds = [SkillIdOf(skill.Id)];
                tier = Math.Clamp((skill.Tier ?? 0) / 5f, 0f, 1f);
            }
            else if (skillGated && !cosmetic)
                continue; // no skill of this PMC unlocks it: no 1.00 soldier can carry it
            if (item.Details?.ArmorType is int armorType)
                tier = MathF.Max(tier, armorType % 2 == 0 ? 0.6f : 0.2f); // the improved armours
            spec.PowerTier = tier;
            ItemDetails? d = item.Details;
            if (d?.RequiredSight is { } sight && items.FindByName(sight) is { } sightItem && armory.ContainsKey(sightItem.Id))
                spec.RequiredChildren = new Dictionary<string, string> { [SightCategoryOf(categories)] = IdOf(sightItem.Id) };
            if (d?.RequiredUnderbarrel is { } under && items.FindByName(under) is { } underItem && armory.ContainsKey(underItem.Id))
                (spec.RequiredChildren ??= [])[PrimaryUnderbarrel] = IdOf(underItem.Id);
            if (item.ItemType == 2 || (item.ItemType == 0 && categories.Any(c => c.Contains('_'))))
                spec.CompatibleParents = parentsOf.TryGetValue(item.Name, out List<int>? parents) ? [.. parents.Distinct().Select(IdOf)] : [];
            if (d?.ArmorDependency is { } wornOver)
                spec.CompatibleParents = armourByName.TryGetValue(wornOver, out List<int>? over) ? [.. over.Select(IdOf)] : [];
            if (item.ArmorySlot is ArmoryApparelHead or ArmoryApparelFace && d?.ValidArmor is { Count: > 0 } valid)
                spec.CompatibleParents = [.. valid.SelectMany(n => armourByName.GetValueOrDefault(n) ?? []).Select(IdOf)];
            spec.Tags = TagsOf(item, items, entry, economy, preorder.Contains(id), spec);
            rules.Catalog.Add(spec);
        }

        // Skills: bought with skill points, owned, never carried.
        foreach (MagSkill skill in table.Skills)
        {
            List<int> teams = [.. teamsOfFaction.Where(kv => MagSkillTable.IsAvailable(skill, (sbyte)kv.Key)).SelectMany(kv => kv.Value).Order()];
            if (teams.Count == 0 || skill.Id >= MagCharacter.SkillCount)
                continue;
            List<string> prereqs = [];
            if (skill.Parent is { } parent)
                prereqs.Add(SkillIdOf(parent));
            if (skill.Prerequisite is { } prerequisite)
                prereqs.Add(SkillIdOf(prerequisite));
            // 1.00's tier rule (MagCharacter.PreviousTierPoints: the points spent in the tier below of the
            // same category) has no exact form in the catalog; the cheapest tier-below skills that reach
            // the points are a sufficient one, so the brain only asks for what MAG will sell [stricter than
            // the rule: a player could reach the points with other skills].
            if (skill.Tier is int tier and >= 2)
                foreach ((int faction, _) in teamsOfFaction)
                {
                    if (!MagSkillTable.IsAvailable(skill, (sbyte)faction))
                        continue;
                    int needed = table.TierPrereqPoints(skill.Category, (sbyte)faction, tier), sum = 0;
                    foreach (MagSkill below in table.Skills.Where(s => s.Category == skill.Category && s.Tier == tier - 1
                                 && s.Id < MagCharacter.SkillCount && MagSkillTable.IsAvailable(s, (sbyte)faction)).OrderBy(s => s.Cost).ThenBy(s => s.Id))
                    {
                        if (sum >= needed)
                            break;
                        prereqs.Add(SkillIdOf(below.Id));
                        sum += below.Cost;
                    }
                }
            prereqs = [.. prereqs.Distinct()];
            MagSkillFaction? block = skill.Factions.FirstOrDefault(f => f.Available);
            rules.Catalog.Add(new CatalogItemSpec
            {
                Id = SkillIdOf(skill.Id),
                Label = block?.Name ?? skill.SkillId ?? $"skill {skill.Id}",
                Categories = [Skill],
                Teams = teams.Count == teamFactions.Count ? null : teams,
                SkillPointCost = skill.Cost,
                UnlockLevel = skill.LevelPrerequisite is >= 2 and var level ? level : 0,
                PrereqIds = prereqs.Count > 0 ? prereqs : null,
                PowerTier = skill.SkillLevel is int rank ? Math.Clamp(rank / 3f, 0f, 1f) : Math.Clamp((skill.Tier ?? 0) / 5f, 0f, 1f),
                Tags = SkillTags(block?.Modifiers),
            });
        }

        for (int head = 0; head < HeadCount; head++)
            rules.Catalog.Add(new CatalogItemSpec { Id = $"head:{head}", Categories = [Head], Label = $"head {head}" });
        for (int voice = 0; voice < VoiceCount; voice++)
            rules.Catalog.Add(new CatalogItemSpec { Id = $"voice:{voice}", Categories = [Voice], Label = $"voice {voice}" });
        return rules;
    }

    private static LoadoutCategorySpec Cat(string id, string role, int min, int max, string? parent = null, string? attach = null) =>
        new() { Id = id, Role = role, Min = min, Max = max, ParentCategory = parent, AttachSlot = attach };

    /// <summary>The loadout categories an item may go in, from its ItemSlots.</summary>
    public static List<string> CategoriesOf(ItemData item)
    {
        List<string> categories = [];
        foreach ((string category, int[] slots) in SlotsOf)
            if (slots.Any(item.ItemSlots.Contains))
                categories.Add(category);
        return categories;
    }

    private static string SightCategoryOf(List<string> categories) =>
        categories.Contains(Primary) ? PrimarySight : categories.Contains(Secondary) ? SecondarySight : HeavySight;

    private static bool SameGroupPrice(Items items, int faction, string group)
    {
        List<ItemArmoryEntry> members = [.. (items.ArmoryOf(faction)?.Equipment ?? []).Where(e => e.GroupParent == group)];
        ItemArmoryEntry? parent = members.FirstOrDefault(e => e.Name == group);
        return parent is not null && members.All(e => e.Price == parent.Price && e.Level == parent.Level);
    }

    /// <summary>What an item is for and how it looks, in the brain's tag vocabulary.</summary>
    private static List<string> TagsOf(ItemData item, Items items, ItemArmoryEntry entry, bool economy, bool preorder, CatalogItemSpec spec)
    {
        List<string> tags = [];
        string name = item.Name.ToLowerInvariant();
        ItemDetails? d = item.Details;
        bool starter = spec.Price == 0 && spec.UnlockLevel == 0 && (economy || spec.PrereqIds is null || spec.PowerTier == 0);
        switch (item.ItemType)
        {
            case 0 when items.CategoryOf(item.Id) is { } category:
                switch (category)
                {
                    case "AssaultRifle": tags.Add("assault"); break;
                    case "SubMachineGun": tags.Add("smg"); break;
                    case "Shotgun": tags.Add("shotgun"); break;
                    case "SniperRifle": tags.Add("sniper"); break;
                    case "MachineGun": tags.Add("lmg"); break;
                    case "SideArm": tags.Add("sidearm"); break;
                    case "RocketLauncher": tags.Add("launcher"); break;
                    case "GrenadeLauncher": tags.Add("underbarrel_gl"); break;
                    case "ClaymoreMine": tags.Add("mine_ap"); break;
                    case "AntiTankMine": tags.Add("mine_at"); break;
                    case "Grenade":
                        tags.Add(name.Contains("smoke") ? "smoke" : name.Contains("flash") ? "flash" : name.Contains("gas") ? "gas" : "frag");
                        break;
                }
                break;
            case 2:
                switch (d?.AttachType)
                {
                    case 1: tags.Add("underbarrel_gl"); break;
                    case 2:
                        if (name.Contains("reddot") || name.Contains("holo"))
                            tags.Add("optic_short");
                        else if (name.Contains("acog") || name.Contains("aug_scope") || name.Contains("f2000_default"))
                            tags.Add("optic_mid");
                        else if (name.Contains("lowfixed") || name.Contains("highfixed") || name.Contains("highvariable"))
                            tags.Add("optic_long");
                        break; // iron and rocket sights: no optic
                    case 3: tags.Add("suppressor"); break;
                    case 5: tags.Add("bipod"); break;
                    case 6: tags.Add("foregrip"); break;
                    case 7: tags.Add("ext_mag"); break;
                }
                break;
            case 3:
                switch (d?.ActiveItemType)
                {
                    case 0: tags.Add("medkit"); tags.Add("revive"); break;
                    case 1: tags.Add("repair"); break;
                    case 2: tags.Add("heal_self"); break;
                    case 3: tags.Add("jammer"); break;
                    case 4: tags.Add("perk_ammo"); break;
                }
                break;
            case 4:
                tags.Add(d?.PassiveItemType switch { 2 => "jammer", 4 => "perk_ammo", _ => "sensor" });
                break;
            case 5:
                tags.Add(d?.ArmorType switch { 1 or 2 => "armor_light", 3 or 4 => "armor_med", _ => "armor_heavy" });
                break;
        }

        // How it looks [guess throughout: read from names, display names and price tiers].
        if (item.ArmorySlot is ArmoryUniform)
        {
            string look = (item.Name + " " + item.DisplayName).ToLowerInvariant();
            if (look.Contains("skull")) tags.Add("edgy");
            if (look.Contains("midnight") || look.Contains("shadow") || look.Contains("_dark") || look.Contains("black") || look.Contains("smoke")) tags.Add("camo_dark");
            if (look.Contains("sky") || look.Contains("white") || look.Contains("_red") || look.Contains("blue") || look.Contains("_light")) tags.Add("camo_bright");
            if (look.Contains("matrix") || look.Contains("digital") || look.Contains("blur")) tags.Add("flashy");
            if (look.Contains("forest") || look.Contains("urban") || look.Contains("desert") || look.Contains("camouflage") || look.Contains("trooper") || look.Contains("solid")) tags.Add("tactical");
            if (spec.Price >= 2000) tags.Add("rare");
        }
        else if (item.ArmorySlot is ArmoryApparelHead or ArmoryApparelFace)
        {
            if (name.Contains("hockeymask") || name.Contains("skull")) tags.Add("edgy");
            else if (name.Contains("sunglasses") || name.Contains("glasses")) tags.Add("flashy");
            else if (name.Contains("bandana") || name.Contains("beanie") || name.Contains("beret") || name.Contains("cap")) tags.Add("goofy");
            else tags.Add("tactical"); // helmets, goggles, headsets, face wraps
            if (spec.Price >= 2000) tags.Add("rare");
        }
        if (preorder || name.Contains("preorder") || name.Contains("pod01"))
        {
            tags.Add("rare");
            tags.Add("prestige");
        }
        if (starter && !tags.Contains("rare"))
            tags.Add("default_starter");
        return [.. tags.Distinct()];
    }

    /// <summary>A skill's modifiers as perk tags [guess at each grouping].</summary>
    private static List<string> SkillTags(IReadOnlyDictionary<string, double>? modifiers)
    {
        HashSet<string> tags = [];
        foreach (string mod in modifiers?.Keys ?? [])
        {
            string m = mod.StartsWith("kCharMod", StringComparison.Ordinal) ? mod[8..] : mod;
            if (m.StartsWith("Resuscitate") || m.StartsWith("Heal") || m == "IncapacitatedTime") tags.Add("perk_revive");
            else if (m.StartsWith("Repair") || m.StartsWith("Turret") || m.StartsWith("Vehicle")) tags.Add("perk_repair");
            else if (m.EndsWith("ReloadTime") || m.EndsWith("SwapTime") || m == "ResupplyRate") tags.Add(m == "ResupplyRate" ? "perk_ammo" : "perk_reload");
            else if (m is "MovementSpeed" or "SprintSpeed" or "SprintTime" or "StaminaRecovery" or "ParachuteControl" or "SecureAndHoldTime") tags.Add("perk_speed");
            else if (m.EndsWith("Knock") || m.EndsWith("BarrelWander") || m.EndsWith("RefireTime") || m.EndsWith("Magnification") || m == "Health"
                     || m.EndsWith("DamageTaken") || m == "BlindedTime") tags.Add("perk_stability");
            else if (m is "SuppressorSoundSignature" or "BypassMinesWhileProne" or "FiringTrackingDuration" or "MotionTrackingDuration" || m.StartsWith("Knife")) tags.Add("perk_stealth");
            else if (m.StartsWith("Rocket") || m.StartsWith("GrenadeLauncher") || m is "DemolitionTime" or "MineDeploySpeed") tags.Add("perk_explosive");
            else if (m.Contains("Tracker") || m.Contains("Locator") || m.Contains("Detector") || m.Contains("Jammer")) tags.Add("sensor");
        }
        return [.. tags.Order(StringComparer.Ordinal)];
    }
}
