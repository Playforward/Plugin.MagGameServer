using BotBrain.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's ribbons and medals as challenges the brain can play for (2026-12-15, the owner:
/// "make sure all the challenge grinders go for all medals and ribbons, even using the pistol").
/// Each award's stat (<see cref="CharacterAwards"/>, character_awards.zpr) is put in the brain's
/// words (<see cref="ChallengeKinds"/>); awards no way of playing aims at (deaths, suicides, wins,
/// most valuable player, battles, spawns, the mode-only ones) are left out, as are medals won.
/// A ribbon is won within one match, so its progress starts at 0; a medal counts the career.
/// </summary>
internal static class BotChallenges
{
    private static readonly Dictionary<string, (string Kind, string? Tag)> ByStat = new(StringComparer.Ordinal)
    {
        ["EnemiesKilled"] = (ChallengeKinds.Kills, null),
        ["KillStreakMax"] = (ChallengeKinds.Kills, null),
        ["HeadshotKills"] = (ChallengeKinds.Headshots, null),
        ["LongDistanceKills"] = (ChallengeKinds.LongKills, null),
        ["AssaultRifleKills"] = (ChallengeKinds.KillsWith, "assault"),
        ["MachineGunKills"] = (ChallengeKinds.KillsWith, "lmg"),
        ["SniperRifleKills"] = (ChallengeKinds.KillsWith, "sniper"),
        ["SubMachineGunKills"] = (ChallengeKinds.KillsWith, "smg"),
        ["ShotgunKills"] = (ChallengeKinds.KillsWith, "shotgun"),
        ["SideArmKills"] = (ChallengeKinds.KillsWith, "sidearm"),
        ["KnifeKills"] = (ChallengeKinds.KillsWith, "melee"),
        ["GrenadeKills"] = (ChallengeKinds.KillsWith, "frag"),
        ["RocketLauncherKills"] = (ChallengeKinds.KillsWith, "launcher"),
        ["EnemyVehiclesDestroyed"] = (ChallengeKinds.KillsWith, "launcher"),
        ["AmountHealedOther"] = (ChallengeKinds.Heals, null),
        ["Resuscitations"] = (ChallengeKinds.Revives, null),
        ["RepairUnits"] = (ChallengeKinds.Repairs, null),
        ["VehiclesRepaired"] = (ChallengeKinds.Repairs, null),
        ["DefensiveEmplacementsRepaired"] = (ChallengeKinds.Repairs, null),
        ["BridgesRepaired"] = (ChallengeKinds.Repairs, null),
        ["FortificationsRepaired"] = (ChallengeKinds.Repairs, null),
        ["GatesRepaired"] = (ChallengeKinds.Repairs, null),
        ["MortarsRepaired"] = (ChallengeKinds.Repairs, null),
        ["SensorNetworksRepaired"] = (ChallengeKinds.Repairs, null),
        ["AntiAircraftRepaired"] = (ChallengeKinds.Repairs, null),
        ["MotorPoolsRepaired"] = (ChallengeKinds.Repairs, null),
        ["ChargesPlanted"] = (ChallengeKinds.PlantCharges, null),
        ["ChargesDefused"] = (ChallengeKinds.DefuseCharges, null),
        ["DefensiveEmplacementsDestroyed"] = (ChallengeKinds.DestroyStructures, null),
        ["FortificationsDestroyed"] = (ChallengeKinds.DestroyStructures, null),
        ["GatesDestroyed"] = (ChallengeKinds.DestroyStructures, null),
        ["MortarsDestroyed"] = (ChallengeKinds.DestroyStructures, null),
        ["SensorNetworksDestroyed"] = (ChallengeKinds.DestroyStructures, null),
        ["AntiAircraftDestroyed"] = (ChallengeKinds.DestroyStructures, null),
        ["MotorPoolsDestroyed"] = (ChallengeKinds.DestroyStructures, null),
        ["VehicleKills"] = (ChallengeKinds.VehicleKills, null),
        ["VehicleWeaponKills"] = (ChallengeKinds.VehicleKills, null),
        ["TurretGunKills"] = (ChallengeKinds.TurretKills, null),
        ["TurretRocketKills"] = (ChallengeKinds.TurretKills, null),
        ["MinesDeployed"] = (ChallengeKinds.Mines, null),
        ["Assists"] = (ChallengeKinds.Assists, null),
    };

    /// <summary>The challenges a soldier with these career totals can still work toward.</summary>
    public static List<ChallengeSpec> Of(CharacterAwards awards, IReadOnlyDictionary<string, long> career)
    {
        List<ChallengeSpec> list = [];
        foreach (CharacterAward? ribbon in awards.Ribbons)
            if (ribbon is { Value: > 0 } && ByStat.TryGetValue(ribbon.Stat, out var what))
                list.Add(new ChallengeSpec { Id = ribbon.Name, Kind = what.Kind, Tag = what.Tag, Career = false, Progress = 0, Target = ribbon.Value });
        foreach (CharacterAward? medal in awards.Medals)
        {
            if (medal is not { Value: > 0 } || !ByStat.TryGetValue(medal.Stat, out var what))
                continue;
            long progress = career.GetValueOrDefault(medal.Stat, career.GetValueOrDefault(medal.StatName));
            if (progress >= medal.Value)
                continue; // won
            list.Add(new ChallengeSpec { Id = medal.Name, Kind = what.Kind, Tag = what.Tag, Career = true, Progress = progress, Target = medal.Value });
        }
        return list;
    }
}
