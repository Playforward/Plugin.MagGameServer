using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// What working on objectives earns: the character stats a change of state
/// counts. Each stat is worth its award in experience.zpr
/// (<see cref="AwardOf"/>). The rules are the in-client server's: its
/// dispatcher (2.12 0x766f40, called with the objective's actor, 0x73d658)
/// switches on the new state and adds stats with 0x7615f8, which pays
/// stat value × count as battle experience [C]. Stat names are the build's
/// (<see cref="CharacterStatTypes"/>), so a stat a build lacks is left out of
/// its scoreboard, and an award it lacks pays nothing.
/// </summary>
/// <remarks>
/// Not done: FRAGO bonuses (0x761100), tagged objectives (stat 47, an award of 0
/// in both builds' tables, paid to the squad that tagged it), and the
/// DLC's MVP, EnemyFactionKiller and QuickVictory stats.
/// </remarks>
public static class ObjectiveAwards
{
    /// <summary>The SpawnPointType of Acquisition's transports: an objective whose forward spawn is one captures it.</summary>
    public const string EscortSpawnType = "SpawnPointEscortVehicle";

    /// <summary>ObjectiveSubType → the plural its Destroyed and Repaired stats start with, and the name of its awards (2.12 tables 0x763eb4, 0x766e50) [C].</summary>
    private static readonly Dictionary<string, (string Stat, string Award)> Structures = new()
    {
        ["DefensiveEmplacement"] = ("DefensiveEmplacements", "DefensiveEmplacement"),
        ["Bridge"] = ("Bridges", "Bridge"),
        ["Fortification"] = ("Fortifications", "Fortification"),
        ["Gate"] = ("Gates", "Gate"),
        ["Mortar"] = ("Mortars", "Mortar"),
        ["SensorNetwork"] = ("SensorNetworks", "SensorNetwork"),
        ["AntiAircraft"] = ("AntiAircraft", "AntiAircraft"),
        ["MotorPool"] = ("MotorPools", "MotorPools"),
    };

    /// <summary>
    /// Stat → experience.zpr award, as the experience getter's table pairs them
    /// (2.12 0x728938, by each case's offset into the award block). A stat
    /// outside it, such as ChargesDetonated or EscortVehiclesCaptured, counts
    /// but pays nothing [C].
    /// </summary>
    private static readonly Dictionary<string, string> Awards = BuildAwards();

    private static Dictionary<string, string> BuildAwards()
    {
        Dictionary<string, string> awards = new()
        {
            ["PrimaryObjectivesActivated"] = "PrimaryObjectiveActivated",
            ["PrimaryObjectivesSecured"] = "PrimaryObjectiveSecured",
            ["PrimaryObjectivesCompleted"] = "PrimaryObjective",
            ["SecondaryObjectivesCompleted"] = "SecondaryObjective",
            ["EscortVehiclesDelivered"] = "EscortVehicleDelivered",
            ["ChargesPlanted"] = "ChargePlanted",
            ["ChargesDefused"] = "ChargeDefused",
        };
        foreach ((string stat, string award) in Structures.Values)
        {
            awards[stat + "Destroyed"] = award + "Destroyed";
            awards[stat + "Repaired"] = award + "Repaired";
        }
        return awards;
    }

    /// <summary>The experience.zpr award a stat pays, or null if it pays none.</summary>
    public static string? AwardOf(string stat) => Awards.GetValueOrDefault(stat);

    /// <summary>
    /// The stats the player who acted gets when an objective goes from
    /// <paramref name="from"/> to <paramref name="to"/> (state names).
    /// <paramref name="escortPoint"/> says that its forward spawn is a
    /// transport's (<see cref="EscortSpawnType"/>). <paramref name="gameType"/>
    /// is the game's type: securing counts for Interdiction's and Escalation's
    /// own stats there (2.12 0x763c94, 0x763e14) [C].
    /// </summary>
    public static IReadOnlyList<string> ForChange(ObjectiveInfo info, string from, string to, bool escortPoint, string? gameType = null)
    {
        List<string> stats = [];
        bool demolition = info.Class?.StartsWith("ObjectiveDemolition", StringComparison.Ordinal) == true;  // kObjectiveType 1, 2
        bool primary = info.Category is "Primary" or "PrimarySub";
        switch (to)
        {
            case "Activated":               // 0x767054
                if (demolition)
                    stats.Add("ChargesPlanted");
                if (primary)
                    stats.Add("PrimaryObjectivesActivated");
                break;
            case "Retaken":                 // 0x766fac
                if (primary)
                    stats.Add("PrimaryObjectivesActivated");
                break;
            case "Deactivated":             // 0x763c94
                if (demolition)
                    stats.Add("ChargesDefused");
                if (primary && from == "Deactivating")
                    stats.Add("PrimaryObjectivesActivated");
                else if (primary && from == "Retaken")
                {
                    stats.Add("PrimaryObjectivesSecured");
                    if (gameType == MagGameTypes.Interdiction)
                        stats.Add("InterdictionObjectivesSecured");
                }
                break;
            case "Completed":               // 0x763e14
                if (info.Class == "ObjectiveArrival")
                    stats.Add("EscortVehiclesDelivered");
                if (info.SubType is { } structure && Structures.TryGetValue(structure, out var names))
                {
                    stats.Add(names.Stat + "Destroyed");
                    stats.Add("ChargesDetonated");
                }
                if (primary && from == "CancelRetaken")
                    stats.Add("PrimaryObjectivesActivated");
                else if (primary && from == "Activated")
                {
                    stats.Add("PrimaryObjectivesSecured");
                    if (gameType == MagGameTypes.Interdiction)
                        stats.Add("InterdictionObjectivesSecured");
                }
                if (primary && gameType == MagGameTypes.Escalation)
                {
                    stats.Add("EscalationPrimaryObjectiveSecured");
                    if (info.OwnOnActivation != true)
                        stats.Add("EscalationPrimaryObjectiveDesecured");
                }
                if (escortPoint)
                    stats.Add("EscortVehiclesCaptured");
                break;
            case "Repaired":                // 0x766d78: a charge taken off a repaired structure
                if (demolition && from == "Deactivating")
                    stats.Add("ChargesDefused");
                break;
        }
        return stats;
    }

    /// <summary>
    /// The stat for each player who worked on a repair that has just finished,
    /// by the structure (0x766d78 → 0x766b6c, which pays everyone on the
    /// objective's repair assist list; retail drops those idle for
    /// RepairAssistTimeoutMs, this counts all who worked on this repair) [C].
    /// </summary>
    public static string? ForRepair(ObjectiveInfo info, string from, string to) =>
        from == "Repairing" && to == "Repaired" && info.SubType is { } structure && Structures.TryGetValue(structure, out var names)
            ? names.Stat + "Repaired" : null;

    /// <summary>
    /// The stat a player of <paramref name="team"/> gets at the end of the game
    /// for an objective on their squad's list in state <paramref name="state"/>
    /// (2.12 0x761e90) [C]: a primary objective counts as primary, a secondary
    /// one (not PrimarySub or Tertiary) as secondary, for the attackers once it
    /// is Completed or Locked and for the defenders while it stands (Inactive,
    /// Deactivated or Repaired).
    /// </summary>
    public static string? AtEndOfGame(ObjectiveInfo info, int team, string state)
    {
        string? stat = info.Category switch
        {
            "Primary" => "PrimaryObjectivesCompleted",
            "SecondaryStrategic" or "SecondaryTactical" => "SecondaryObjectivesCompleted",
            _ => null,
        };
        bool earned = team == 0 ? state is "Completed" or "Locked" : state is "Inactive" or "Deactivated" or "Repaired";
        return earned ? stat : null;
    }
}
