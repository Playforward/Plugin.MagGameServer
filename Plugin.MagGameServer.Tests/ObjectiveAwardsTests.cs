using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>What objectives earn, after the in-client server's dispatcher (2.12 0x766f40, docs/PROTOCOL.md).</summary>
public sealed class ObjectiveAwardsTests
{
    private static GameData Data212 => GameData.For(MagClientVersion.Patch212);

    private static ObjectiveInfo Uplink => new() { Class = "ObjectiveSecureAndHold", Category = "Primary", SubType = "Generic" };
    private static ObjectiveInfo Bunker => new() { Class = "ObjectiveDemolitionStructural", Category = "Tertiary", SubType = "DefensiveEmplacement" };
    private static ObjectiveInfo AntiAircraft => new() { Class = "ObjectiveDemolitionStructural", Category = "SecondaryTactical", SubType = "AntiAircraft" };

    private static float Worth(IEnumerable<string> stats) =>
        stats.Sum(s => ObjectiveAwards.AwardOf(s) is { } award ? Data212.BattleRules.Award(award) : 0);

    [Fact]
    public void Taking_an_uplink_pays_activated_then_secured()
    {
        Assert.Equal(["PrimaryObjectivesActivated"], ObjectiveAwards.ForChange(Uplink, "Activating", "Activated", false));
        Assert.Equal(["PrimaryObjectivesSecured"], ObjectiveAwards.ForChange(Uplink, "Activated", "Completed", false));
        Assert.Equal(5, Worth(ObjectiveAwards.ForChange(Uplink, "Activating", "Activated", false)));
        Assert.Equal(15, Worth(ObjectiveAwards.ForChange(Uplink, "Activated", "Completed", false)));
    }

    [Fact]
    public void A_defender_undoing_an_uplink_is_paid_the_same_way()
    {
        Assert.Equal(["PrimaryObjectivesActivated"], ObjectiveAwards.ForChange(Uplink, "Deactivating", "Deactivated", false));
        Assert.Equal(["PrimaryObjectivesActivated"], ObjectiveAwards.ForChange(Uplink, "Retaking", "Retaken", false));
        Assert.Equal(["PrimaryObjectivesSecured"], ObjectiveAwards.ForChange(Uplink, "Retaken", "Deactivated", false));
    }

    [Fact]
    public void A_charge_pays_for_planting_and_for_what_it_destroys()
    {
        Assert.Equal(["ChargesPlanted"], ObjectiveAwards.ForChange(Bunker, "Activating", "Activated", false));
        Assert.Equal(["DefensiveEmplacementsDestroyed", "ChargesDetonated"], ObjectiveAwards.ForChange(Bunker, "Activated", "Completed", false));
        Assert.Equal(5, Worth(ObjectiveAwards.ForChange(Bunker, "Activating", "Activated", false)));
        Assert.Equal(20, Worth(ObjectiveAwards.ForChange(Bunker, "Activated", "Completed", false)));   // detonating pays nothing itself
        Assert.Equal(25, Worth(ObjectiveAwards.ForChange(AntiAircraft, "Activated", "Completed", false)));
    }

    [Fact]
    public void Defusing_pays_on_an_intact_or_a_repaired_structure()
    {
        Assert.Equal(["ChargesDefused"], ObjectiveAwards.ForChange(Bunker, "Deactivating", "Deactivated", false));
        Assert.Equal(["ChargesDefused"], ObjectiveAwards.ForChange(Bunker, "Deactivating", "Repaired", false));
        Assert.Empty(ObjectiveAwards.ForChange(Bunker, "Repairing", "Repaired", false));
    }

    [Fact]
    public void A_finished_repair_counts_the_structure_for_each_repairer()
    {
        Assert.Equal("DefensiveEmplacementsRepaired", ObjectiveAwards.ForRepair(Bunker, "Repairing", "Repaired"));
        Assert.Equal("MotorPoolsRepaired", ObjectiveAwards.ForRepair(new ObjectiveInfo { SubType = "MotorPool" }, "Repairing", "Repaired"));
        Assert.Null(ObjectiveAwards.ForRepair(Bunker, "Deactivating", "Repaired"));
        Assert.Null(ObjectiveAwards.ForRepair(new ObjectiveInfo { SubType = "Generic" }, "Repairing", "Repaired"));
    }

    [Fact]
    public void Generic_demolition_and_stopped_steps_earn_nothing()
    {
        ObjectiveInfo generic = new() { Class = "ObjectiveDemolitionStructural", Category = "Tertiary", SubType = "Generic" };
        Assert.Empty(ObjectiveAwards.ForChange(generic, "Activated", "Completed", false));
        Assert.Empty(ObjectiveAwards.ForChange(Uplink, "Activated", "Repairing", false));
    }

    [Fact]
    public void Hacking_a_transport_counts_its_capture()
    {
        ObjectiveInfo hack = new() { Class = "ObjectiveSecureAndHold", Category = "PrimarySub", SubType = "Generic" };
        Assert.Equal(["PrimaryObjectivesSecured", "EscortVehiclesCaptured"], ObjectiveAwards.ForChange(hack, "Activated", "Completed", true));
        Assert.Equal(15, Worth(ObjectiveAwards.ForChange(hack, "Activated", "Completed", true)));      // the capture pays nothing itself
        Assert.Equal(25, Worth(ObjectiveAwards.ForChange(new ObjectiveInfo { Class = "ObjectiveArrival", Category = "Primary", SubType = "Generic" }, "Activated", "Completed", false).Take(1)));
    }

    [Theory]
    [InlineData("Primary", 0, "Completed", "PrimaryObjectivesCompleted")]
    [InlineData("Primary", 0, "Locked", "PrimaryObjectivesCompleted")]
    [InlineData("Primary", 0, "Deactivated", null)]
    [InlineData("Primary", 1, "Deactivated", "PrimaryObjectivesCompleted")]
    [InlineData("Primary", 1, "Inactive", "PrimaryObjectivesCompleted")]
    [InlineData("Primary", 1, "Repaired", "PrimaryObjectivesCompleted")]
    [InlineData("Primary", 1, "Completed", null)]
    [InlineData("SecondaryTactical", 0, "Completed", "SecondaryObjectivesCompleted")]
    [InlineData("SecondaryStrategic", 1, "Deactivated", "SecondaryObjectivesCompleted")]
    [InlineData("PrimarySub", 0, "Completed", null)]
    [InlineData("Tertiary", 0, "Completed", null)]
    public void The_end_of_the_game_counts_the_squads_objectives(string category, int team, string state, string? stat) =>
        Assert.Equal(stat, ObjectiveAwards.AtEndOfGame(new ObjectiveInfo { Category = category }, team, state));

    [Fact]
    public void Every_award_and_stat_named_exists_in_2_12()
    {
        ObjectiveInfo[] all = [.. new[] { "DefensiveEmplacement", "Bridge", "Fortification", "Gate", "Mortar", "SensorNetwork", "AntiAircraft", "MotorPool" }
            .Select(s => new ObjectiveInfo { Class = "ObjectiveDemolitionStructural", Category = "Primary", SubType = s })];
        IEnumerable<string> stats = all.SelectMany(o => ObjectiveAwards.ForChange(o, "Activated", "Completed", true)
            .Concat(ObjectiveAwards.ForChange(o, "Activating", "Activated", false)).Append(ObjectiveAwards.ForRepair(o, "Repairing", "Repaired")!));
        foreach (string stat in stats.Distinct())
        {
            Assert.True(Data212.CharacterStats.Stats.ContainsKey(stat), stat);
            if (ObjectiveAwards.AwardOf(stat) is { } award)
                Assert.True(Data212.BattleRules.ExperienceAwards.ContainsKey(award), award);
        }
    }

    [Fact]
    public void Squads_have_their_levels_objective_lists()
    {
        Protocol.NetObjectTypes types = Data212.ObjectTypes;
        IReadOnlyList<ushort> list = SquadSpawns.ObjectivesOf("mag_voz_final", 0, types);
        Assert.Equal(4, list.Count);
        Assert.Equal([0, 1, 2, 3], list);
        Assert.Empty(SquadSpawns.ObjectivesOf("mag_raven_sup_final", 0, types));
        Assert.Empty(SquadSpawns.ObjectivesOf(null, 0, types));
    }

    [Fact]
    public void The_objective_table_names_categories_and_structures()
    {
        ObjectiveInfo bunker = ObjectiveTable.For("mag_voz_final").First(o => o.SubType == "DefensiveEmplacement");
        Assert.Equal("Tertiary", bunker.Category);
        Assert.Equal("ObjectiveDemolitionStructural", bunker.Class);
    }
}
