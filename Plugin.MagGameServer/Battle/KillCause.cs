namespace Plugin.MagGameServer.Battle;

/// <summary>
/// What made a kill, for the career stats that sort kills: the weapon's category
/// (<see cref="Items.CategoryOf"/>: kCharStat&lt;Category&gt;Kills, e.g.
/// AssaultRifleKills, ids 113..129 in 2.12), where the hit landed
/// (<see cref="NetHit.Zone"/>, a kHitLoc number: HeadshotKills) and how far the
/// shot went (LongDistanceKills past <see cref="BattleRules.LongDistanceKillRange"/>).
/// </summary>
public sealed record KillCause(string? WeaponCategory, int? HitLocation = null, float? Distance = null)
{
    /// <summary>
    /// kHitLocHead: the 2.12 client registers the kHitLoc names for its scripts
    /// with Hips 0 … Head 9 … RightHand 15 (0xad4a0..; Head at 0xad6f4 with 9.0)
    /// [C]. NetHit.Zone takes 0..15, matching [guess: that the zone is this enum].
    /// </summary>
    public const int HitLocationHead = 9;

    /// <summary>The kill stats this cause adds one to; the caller keeps those its build has.</summary>
    public IEnumerable<string> KillStats(BattleRules rules)
    {
        if (WeaponCategory is { Length: > 0 } category)
            yield return category + "Kills";
        if (HitLocation == HitLocationHead)
            yield return "HeadshotKills";
        if (rules.LongDistanceKillRange > 0 && Distance >= rules.LongDistanceKillRange)
            yield return "LongDistanceKills";
    }
}
