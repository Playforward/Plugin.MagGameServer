using System.Text.Json;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// ExperienceGameResult: how a game ended for one character. The game
/// server's MagCharacterStats::GetGameResult (1.00 0x956440) compares the
/// character's team with the winner (SimGameState +0x5c) and the major flag
/// (+0x60): 0 or 2 for a major win or loss, 1 or 3 for a minor one [C]. The
/// names are the battle rules' table keys (VictoryModifier,
/// LeadershipPoints_*), in the same order.
/// </summary>
public enum GameResult
{
    MajorVictory = 0,
    MinorVictory = 1,
    MajorDefeat = 2,
    MinorDefeat = 3,
}

/// <summary>A player's experience at the end of a game: what they earned in play, and the bonuses on top.</summary>
/// <param name="Raw">BattleExperienceRaw: the experience earned in play, before any bonus.</param>
/// <param name="Bonuses">Each bonus stat (VictoryBonus, ShadowWarBonus, ...) and the experience it adds.</param>
public sealed record GameExperience(int Raw, IReadOnlyDictionary<string, int> Bonuses)
{
    /// <summary>BattleExperience: the raw experience and every bonus.</summary>
    public int Total => Raw + Bonuses.Values.Sum();
}

/// <summary>The end-of-game results: each player's result and experience.</summary>
/// <remarks>
/// MagCharacterStats::AwardExperience (1.00 0x958f0c, 2.12 0x762fa0) [C]:
/// <list type="bullet">
/// <item>The raw experience is kept (2.12: BattleExperienceRaw), and the base
/// for the bonuses is it less the ribbons' share (RibbonCount × RibbonEarned).</item>
/// <item>Each bonus is the base times a rate, added to BattleExperience: the
/// VictoryBonus by the result (the rules' VictoryModifier); then the player's
/// own rates, DirectiveBonus, AutoMatchBonus (2.12), ShadowWarBonus,
/// VeteranLevelBonus (veterans only) and HappyHourBonus (2.12).</item>
/// <item>TotalExperience gains BattleExperience, and squad, platoon and OIC
/// leaders get the result's LeadershipPoints.</item>
/// </list>
/// </remarks>
public static class GameResults
{
    /// <summary>The result for a player on <paramref name="team"/> when the game ended as <paramref name="end"/>.</summary>
    public static GameResult Of(int team, GameEnd end) => team == end.Winner
        ? end.MajorVictory ? GameResult.MajorVictory : GameResult.MinorVictory
        : end.MajorVictory ? GameResult.MajorDefeat : GameResult.MinorDefeat;

    /// <summary>A per-result value from the rules' table <paramref name="table"/> (VictoryModifier, LeadershipPoints_Squad, ...); 0 if missing.</summary>
    public static float ByResult(this BattleRules rules, string table, GameResult result) =>
        rules.ExperienceAwards.TryGetValue(table, out JsonElement values) && values.ValueKind == JsonValueKind.Object
        && values.TryGetProperty(result.ToString(), out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetSingle() : 0;

    /// <summary>
    /// The experience of a player who earned <paramref name="raw"/> in play
    /// with <paramref name="ribbons"/> ribbons, given their own bonus rates
    /// (stat name → rate, e.g. ShadowWarBonus 0.05) and, for a finished game,
    /// the <paramref name="result"/>. Bonuses round toward zero, as the
    /// client's (int) casts do; a bonus that comes to nothing is left out.
    /// </summary>
    public static GameExperience Experience(BattleRules rules, int raw, int ribbons, GameResult? result, IReadOnlyDictionary<string, float> rates)
    {
        double basis = raw - ribbons * rules.Award("RibbonEarned");
        Dictionary<string, int> bonuses = [];
        void Add(string stat, double rate)
        {
            int bonus = (int)(basis * rate);
            if (bonus > 0)
                bonuses[stat] = bonus;
        }
        if (result is { } r)
            Add("VictoryBonus", rules.ByResult("VictoryModifier", r));
        foreach ((string stat, float rate) in rates)
            Add(stat, rate);
        return new GameExperience(raw, bonuses);
    }
}
