using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Bots' soldiers kept by this server like people's (Rule 10; WO 2026-12-09
/// MAG custom loadouts, Part C): a bot's <see cref="MagCharacter"/> is loaded
/// from (or made in) the <see cref="BotCharacterStore"/> when it takes a seat,
/// told to the brain, changed only by MAG's rules when the brain answers,
/// and given the same after-match awards a person's soldier gets
/// (<see cref="BotSoldierRules"/>). Saved after every change.
/// </summary>
public sealed partial class MagGameComponent
{
    private BotCharacterStore? _botCharacters;
    private BotSoldierRules? _botSoldierRules;
    private readonly Dictionary<string, LoadoutRulesSpec> _botRules = new(StringComparer.Ordinal);

    /// <summary>Where bot soldiers are saved: beside the lobby's soldiers, in its data folder.</summary>
    internal BotCharacterStore BotCharacters => _botCharacters ??= new BotCharacterStore(
        string.IsNullOrWhiteSpace(Context.Settings.DataDir) ? null : Path.Combine(Context.Settings.DataDir, BotCharacterStore.FileName));

    internal BotSoldierRules BotSoldiers => _botSoldierRules ??= new BotSoldierRules(data, settings);

    /// <summary>The custom-loadout rules for a game (its teams' PMCs), built once per build and PMC set.</summary>
    internal LoadoutRulesSpec BotLoadoutRules(MagGame game)
    {
        List<int> factions = [.. Enumerable.Range(0, game.TeamCount).Select(game.FactionOf)];
        string key = version.Protocol + ":" + string.Join(",", factions);
        lock (_botRules)
        {
            if (!_botRules.TryGetValue(key, out LoadoutRulesSpec? rules))
                _botRules[key] = rules = BotLoadoutCatalog.BuildRules(data, BotSoldiers.Table, factions);
            return rules;
        }
    }

    /// <summary>The bot's soldier: as saved, or a new one (<see cref="BotSoldierRules.NewSoldier"/>) at the level the seat's hints give.</summary>
    internal BotCharacterRecord BotSoldier(string accountId, string name, int faction, BotProfile? profile, string gameType)
    {
        BotCharacterRecord record = BotCharacters.GetOrCreate(accountId, faction, version.Protocol,
            () => BotSoldiers.NewSoldier(accountId, name, faction, profile?.Level ?? 1, profile?.Kit ?? 0, gameType), out bool created);
        MagCharacter soldier = record.Character;
        lock (soldier)
        {
            soldier.Name = name;
            soldier.GrantStartingSkills(BotSoldiers.Rules);
            BotSoldiers.Repair(soldier);
        }
        Log.Information("[mag/bots] {Name}: {What} soldier, PMC {Faction}, level {Level}, {Cash} CP, {Points} skill points, {Matches} matches",
            name, created ? "new" : "saved", faction, soldier.Level, soldier.Cash, soldier.SkillPoints, record.Matches);
        if (created)
            BotCharacters.SaveSoon();
        return record;
    }

    private BotCharacterRecord? RecordOf(MagReservation seat) =>
        seat.Character is { } soldier ? BotCharacters.Find(seat.AccessKey, soldier.Faction, version.Protocol) : null;

    /// <summary>The bot's soldier as the brain is told it (spec 5.4).</summary>
    internal LoadoutStateMessage? BotLoadoutState(MagReservation seat, int slot) =>
        seat.Character is { } soldier ? BotSoldiers.State(soldier, RecordOf(seat), slot) : null;

    /// <summary>The brain's answer, under MAG's rules (<see cref="BotSoldierRules.Apply"/>); the seat's skill modifiers follow; saved.</summary>
    internal string ApplyBotLoadoutUpdate(MagReservation seat, LoadoutUpdateMessage update)
    {
        if (seat.Character is not { } soldier)
            return "no soldier";
        BotSoldierRules.Applied applied = BotSoldiers.Apply(soldier, RecordOf(seat), update);
        lock (soldier)
            seat.Modifiers = BotSoldiers.Table.Modifiers(soldier.HasSkill, soldier.Faction);
        BotCharacters.SaveSoon();
        if (applied.LoadoutErrors.Count > 0)
            Log.Warning("[mag/bots] {Name}: loadouts from the brain refused: {Errors}", soldier.Name, string.Join(" | ", applied.LoadoutErrors));
        return $"{applied}; level {soldier.Level}, {soldier.Cash} CP, {soldier.SkillPoints} skill points left";
    }

    /// <summary>A bot's battle experience, as a person's soldier gets it in the lobby.</summary>
    private void AwardBotExperience(MagReservation seat, uint experience)
    {
        if (seat.Character is not { } soldier)
            return;
        int levels = BotSoldiers.AwardExperience(soldier, RecordOf(seat), experience);
        Log.Information("[mag/bots] {Name} earned {Experience} battle experience: level {Level}{Gained}, {Cash} CP", soldier.Name, experience, soldier.Level,
            levels > 0 ? $" (+{levels})" : "", soldier.Cash);
        BotCharacters.SaveSoon();
    }

    /// <summary>A bot's game to its career, as the lobby's RecordGame does for a person.</summary>
    private void RecordBotGame(MagReservation seat, MagGameRecord game)
    {
        if (seat.Character is not { } soldier)
            return;
        BotCharacterRecord? record = RecordOf(seat);
        BotSoldiers.RecordGame(soldier, record, game, seat.Game?.Level);
        Log.Information("[mag/bots] {Name}'s {GameType} game ({Result}) added to its career{Ribbons}; {Medals} medals", soldier.Name, game.GameType,
            game.Result ?? "left early", game.Ribbons is { Count: > 0 } r ? $", ribbons {string.Join(",", r)}" : "", record?.Medals.Count ?? 0);
        BotCharacters.SaveSoon();
    }
}
