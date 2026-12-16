using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// What MAG does with a bot's soldier, for one client build (WO 2026-12-09
/// MAG custom loadouts, Part C), exactly as it does with a person's
/// (Rule 10): a fresh account's start, the soldier as the brain is told it
/// (<see cref="LoadoutStateMessage"/>), the brain's answer applied only
/// through MAG's own rules (skills with points, Supply Depot items with CP
/// at the depot's level, loadouts through <see cref="MagLoadoutValidator"/>),
/// and the after-match experience, CP, career stats, ribbons and medals.
/// </summary>
internal sealed class BotSoldierRules(GameData data, MagSettings settings)
{
    public MagClientVersion Version => data.Version;
    public MagSkillTable Table { get; } = MagSkillTable.Embedded(data.Version);
    public MagRules Rules => new(settings, Table);
    public MagArmory? Armory { get; } = MagArmory.Embedded(data.Version);
    public bool Economy => Armory is not null;
    public MagLoadoutValidator Judge => new(data, Table);

    public IReadOnlyList<ushort[]> DefaultKits(int faction) => data.CharacterClasses.Find(faction, data.CharacterClasses.Mag)?.DefaultLoadouts ?? [];

    /// <summary>
    /// A new soldier is a fresh account's: the PMC's free skills and default
    /// kits, no CP, nothing bought, a seeded face and voice — and, when the
    /// player starts at a higher level (<paramref name="level"/>), the
    /// experience, skill points and CP that level brings, unspent.
    /// </summary>
    public BotCharacterRecord NewSoldier(string accountId, string name, int faction, int level, int kit, string gameType)
    {
        ulong hash = 1469598103934665603UL;
        foreach (char c in accountId)
            hash = (hash ^ c) * 1099511628211UL;
        MagCharacter soldier = new()
        {
            Name = name,
            Faction = (sbyte)faction,
            Id = 100000 + (uint)(hash % 800000),
            // Seeded stand-ins until the brain picks (BotCharacterRecord.ProfilePicked).
            HeadId = (byte)(hash % BotLoadoutCatalog.HeadCount),
            VoiceId = (byte)((hash >> 16) % BotLoadoutCatalog.VoiceCount),
            FactionHistory = faction switch { 0 => 1, 1 => 2, 2 => 4, _ => 0 },
        };
        MagRules rules = Rules;
        soldier.GrantStartingSkills(rules);
        soldier.SkillPoints = rules.StartingSkillPoints;
        level = Math.Clamp(level, 1, Math.Max(1, rules.MaxLevel));
        if (level > 1)
        {
            soldier.RaiseToLevel(level, rules);
            // A player of this level has earned about this much CP: its experience's worth plus ribbons [guess: ribbons 15% on top].
            if (Economy)
                soldier.AwardCash((uint)(rules.ExperienceForLevel(level) * settings.CashPerExperience * 1.15f));
            // And a career to go with it [guess: about three battles a level, five kills a battle].
            soldier.CareerStats[gameType] = new Dictionary<string, long>
            {
                ["BattlesCompleted"] = 3L * level,
                ["EnemiesKilled"] = 15L * level,
                ["Deaths"] = 14L * level,
                ["Assists"] = 4L * level,
                ["TimePlayedSec"] = 3L * level * 900,
            };
        }
        soldier.LastUsedLoadout = (byte)Math.Clamp(kit, 0, 4);
        // The five: the PMC's three default kits, then a medic's and an engineer's built from them
        // (BotGear.FieldSupport) — each kept only if legal at this level (Repair).
        if (DefaultKits(faction) is { Count: > 0 } kits)
        {
            for (int i = 0; i < kits.Count && i < 3; i++)
                soldier.Loadouts[i] = new MagLoadout { Items = [.. kits[i]] };
            (soldier.Loadouts[3], soldier.Loadouts[4]) = BotGear.FieldSupport(kits, data.Items, level);
            if (kits.Count > 2)
                soldier.Loadouts[2] = BotGear.HeavyWithSensor(kits[2], data.Items, level);
        }
        Repair(soldier);
        BotCharacterRecord record = new() { Character = soldier };
        record.Medals = [.. MagAwardTable.Embedded(data.Version).MedalsWon(CareerTotals(soldier))];
        return record;
    }

    /// <summary>Every loadout legal for the soldier as it is now: an empty or broken one becomes the first legal default kit.</summary>
    public void Repair(MagCharacter soldier)
    {
        IReadOnlyList<ushort[]> kits = DefaultKits(soldier.Faction);
        if (kits.Count == 0)
            return;
        MagLoadoutValidator judge = Judge;
        if (soldier.Loadouts.Length != 5)
            soldier.Loadouts = [.. soldier.Loadouts.Concat(Enumerable.Range(0, 5).Select(_ => new MagLoadout())).Take(5)];
        for (int i = 0; i < soldier.Loadouts.Length; i++)
        {
            List<string> errors = judge.Validate(soldier.Loadouts[i], soldier, kits);
            if (errors.Count == 0)
                continue;
            if (soldier.Loadouts[i].Items.Any(item => item != MagLoadout.Empty))
                Log.Debug("[mag/bots] {Name}: loadout {Index} is not legal ({Errors}); a default kit instead", soldier.Name, i, string.Join("; ", errors));
            soldier.Loadouts[i] = judge.LegalDefault(soldier, kits, i % kits.Count) ?? new MagLoadout { Items = [.. kits[0]] };
        }
        if (soldier.LastUsedLoadout >= soldier.Loadouts.Length)
            soldier.LastUsedLoadout = 0;
    }

    /// <summary>Career stats added up over every game type (as the medals read them).</summary>
    public Dictionary<string, long> CareerTotals(MagCharacter soldier)
    {
        MagStatTable stats = MagStatTable.Embedded(data.Version);
        Dictionary<string, long> totals = new(StringComparer.Ordinal);
        foreach (string name in soldier.CareerStats.Values.SelectMany(c => c.Keys).Distinct())
            totals[name] = soldier.CareerStat(name, stats);
        return totals;
    }

    /// <summary>The soldier as the brain is told it (spec 5.4).</summary>
    public LoadoutStateMessage State(MagCharacter soldier, BotCharacterRecord? record, int slot)
    {
        MagLoadoutValidator judge = Judge;
        IReadOnlyList<ushort[]> kits = DefaultKits(soldier.Faction);
        lock (soldier)
        {
            List<string> owned = [];
            foreach (ItemArmoryEntry entry in data.Items.ArmoryOf(soldier.Faction)?.Equipment ?? [])
                if (data.Items.Find(entry.Item) is { } item && judge.Owns(soldier, item))
                    owned.Add(BotLoadoutCatalog.IdOf(item.Id));
            for (int skill = 0; skill < MagCharacter.SkillCount; skill++)
                if (soldier.HasSkill(skill))
                    owned.Add(BotLoadoutCatalog.SkillIdOf(skill));
            List<string> awards = [.. (record?.Medals ?? []).Select(m => $"medal:{m}"), .. soldier.Ribbons.Keys.Select(r => $"ribbon:{r}")];
            Dictionary<string, long> career = CareerTotals(soldier);
            return new LoadoutStateMessage
            {
                Slot = slot,
                Level = soldier.Level,
                Currency = Economy ? (int)Math.Min(soldier.Cash, int.MaxValue) : 0,
                SkillPoints = soldier.SkillPoints,
                BudgetOverride = judge.BudgetAt(soldier.Level) is > 0 and var budget ? budget : null,
                OwnedIds = owned,
                UnlockedAwards = awards.Count > 0 ? awards : null,
                RecentUnlocks = record?.RecentUnlocks is { Count: > 0 } recent ? [.. recent] : null,
                CareerSummary = career.Count > 0 ? career : null,
                Challenges = BotChallenges.Of(data.Awards, career) is { Count: > 0 } challenges ? challenges : null, // BotChallenges.cs
                MapMatches = record?.MapMatches is { Count: > 0 } maps ? new Dictionary<string, int>(maps) : null, // how well it knows each map
                CurrentProfileSlots = record?.ProfilePicked == true
                    ? new Dictionary<string, List<string>> { [BotLoadoutCatalog.Head] = [$"head:{soldier.HeadId}"], [BotLoadoutCatalog.Voice] = [$"voice:{soldier.VoiceId}"] }
                    : null,
                CurrentLoadouts = [.. soldier.Loadouts.Select((l, i) => MagLoadoutValidator.FromMag(l, i, judge.Validate(l, soldier, kits).Count == 0))],
            };
        }
    }

    /// <summary>What applying an answer did.</summary>
    public sealed record Applied(List<string> Bought, List<string> Refused, int LoadoutsSaved, List<string> LoadoutErrors)
    {
        public override string ToString() => $"bought [{string.Join(", ", Bought)}]{(Refused.Count > 0 ? $", refused [{string.Join(", ", Refused)}]" : "")}, "
            + $"{LoadoutsSaved} loadouts saved{(LoadoutErrors.Count > 0 ? $", refused loadouts: {string.Join(" | ", LoadoutErrors)}" : "")}";
    }

    /// <summary>
    /// The brain's answer, under MAG's rules: skills through
    /// <see cref="MagCharacter.TryPurchaseSkill"/>, Supply Depot items through
    /// <see cref="MagCharacter.TryPurchaseItem"/> at the level the depot shows
    /// them from, face and voice, and each loadout only if
    /// <see cref="MagLoadoutValidator"/> accepts it. What is refused is skipped.
    /// </summary>
    public Applied Apply(MagCharacter soldier, BotCharacterRecord? record, LoadoutUpdateMessage update)
    {
        MagRules rules = Rules;
        MagLoadoutValidator judge = Judge;
        IReadOnlyList<ushort[]> kits = DefaultKits(soldier.Faction);
        List<string> bought = [], refused = [], loadoutErrors = [];
        int loadouts = 0;
        lock (soldier)
        {
            foreach (string id in update.BuyIds)
            {
                string reason;
                bool ok;
                // Already had (a group parent bought earlier in the list gave it): nothing to do.
                if (BotLoadoutCatalog.NumberAfter(id, "skill") is int had && had < MagCharacter.SkillCount && soldier.HasSkill(had)
                    || BotLoadoutCatalog.ItemOf(id) is int owned && data.Items.Find(owned) is { } ownedItem && soldier.HasItem(ownedItem.Bit))
                    continue;
                if (BotLoadoutCatalog.NumberAfter(id, "skill") is int skill)
                    ok = soldier.TryPurchaseSkill(skill, rules, out reason);
                else if (BotLoadoutCatalog.ItemOf(id) is int item && Armory is not null)
                    ok = BuyItem(soldier, item, Armory, out reason);
                else
                    (ok, reason) = (false, Armory is null ? "no Supply Depot in this build" : "not an item");
                (ok ? bought : refused).Add(ok ? id : $"{id} ({reason})");
            }
            if (update.ProfileSlots is { } profile)
            {
                if (profile.GetValueOrDefault(BotLoadoutCatalog.Head) is [var head, ..] && BotLoadoutCatalog.NumberAfter(head, "head") is int h && h < BotLoadoutCatalog.HeadCount)
                    soldier.HeadId = (byte)h;
                if (profile.GetValueOrDefault(BotLoadoutCatalog.Voice) is [var voice, ..] && BotLoadoutCatalog.NumberAfter(voice, "voice") is int v && v < BotLoadoutCatalog.VoiceCount)
                    soldier.VoiceId = (byte)v;
                if (record is not null)
                    record.ProfilePicked = true;
            }
            foreach (CustomLoadoutSpec spec in update.Loadouts)
            {
                if (spec.Index is < 0 or > 4)
                    continue;
                if (judge.Accept(spec, soldier, kits, out List<string> errors) is { } loadout)
                {
                    soldier.Loadouts[spec.Index] = loadout;
                    loadouts++;
                }
                else
                    loadoutErrors.Add($"{spec.Index}: {string.Join("; ", errors)}");
            }
            Repair(soldier);
            if (update.PreferredSlot is >= 0 and <= 4 && soldier.Loadouts[update.PreferredSlot].Items[0] != MagLoadout.Empty)
                soldier.LastUsedLoadout = (byte)update.PreferredSlot;
            record?.RecentUnlocks.Clear();
        }
        return new Applied(bought, refused, loadouts, loadoutErrors);
    }

    /// <summary>
    /// A Supply Depot purchase: the depot shows an item only from its level;
    /// a group member bought at its group parent's price buys the parent,
    /// which gives the whole group (MagArmory.GroupOf).
    /// </summary>
    private bool BuyItem(MagCharacter soldier, int item, MagArmory armory, out string reason)
    {
        ItemArmoryEntry? entry = data.Items.ArmoryOf(soldier.Faction)?.Equipment.FirstOrDefault(e => e.Item == item);
        if (entry is null)
        {
            reason = "not in the PMC's armory";
            return false;
        }
        if (entry.Level > soldier.Level)
        {
            reason = $"shown from level {entry.Level}";
            return false;
        }
        int handle = item;
        if (entry.GroupParent is { Length: > 0 } group && group != entry.Name && data.Items.FindByName(group) is { } parent
            && data.Items.ArmoryOf(soldier.Faction)?.Equipment.FirstOrDefault(e => e.Item == parent.Id) is { } parentEntry
            && parentEntry.Price == entry.Price && !soldier.HasItem(parent.Bit))
            handle = parent.Id;
        return soldier.TryPurchaseItem((ushort)handle, armory, out reason);
    }

    /// <summary>Battle experience: the person's AddExperience (levels, skill points) and CP; newly reached levels and depot items go to the recent unlocks. Returns the levels gained.</summary>
    public int AwardExperience(MagCharacter soldier, BotCharacterRecord? record, uint experience)
    {
        if (experience == 0)
            return 0;
        uint cash = Economy ? (uint)(experience * settings.CashPerExperience) : 0;
        lock (soldier)
        {
            int before = soldier.Level;
            int levels = soldier.AddExperience(experience, Rules);
            soldier.AwardCash(cash);
            if (record is not null && levels > 0)
            {
                for (int level = before + 1; level <= soldier.Level; level++)
                    record.RecentUnlocks.Add($"level:{level}");
                foreach (ItemArmoryEntry entry in data.Items.ArmoryOf(soldier.Faction)?.Equipment ?? [])
                    if (entry.Level > before && entry.Level <= soldier.Level)
                        record.RecentUnlocks.Add(BotLoadoutCatalog.IdOf(entry.Item));
            }
            if (levels > 0 && settings.Bots.VeteranRespec && soldier.Level >= Rules.MaxLevel && soldier.TryVeteranReSpec(soldier.Faction, Rules, out _))
            {
                record?.RecentUnlocks.Add($"veteran:{soldier.VeteranLevel}");
                Repair(soldier);
            }
            return levels;
        }
    }

    /// <summary>A game to the career, as the lobby's RecordGame does for a person: stats, ribbons and their CP; then medals newly won.</summary>
    public void RecordGame(MagCharacter soldier, BotCharacterRecord? record, MagGameRecord game, string? level = null)
    {
        lock (soldier)
        {
            soldier.RecordGame(game.GameType, game.Stats, MagStatTable.Embedded(data.Version));
            soldier.AddRibbons(game.Ribbons ?? []);
            if (Economy)
                soldier.AwardCash(game.RibbonCash);
            if (record is null)
                return;
            foreach (int ribbon in game.Ribbons ?? [])
                record.RecentUnlocks.Add($"ribbon:{ribbon}");
            foreach (int medal in MagAwardTable.Embedded(data.Version).MedalsWon(CareerTotals(soldier)))
                if (!record.Medals.Contains(medal))
                {
                    record.Medals.Add(medal);
                    record.RecentUnlocks.Add($"medal:{medal}");
                }
            record.Matches++;
            if (!string.IsNullOrEmpty(level))
                record.MapMatches[level] = record.MapMatches.GetValueOrDefault(level) + 1;
            record.LastPlayed = DateTime.UtcNow;
        }
    }
}
