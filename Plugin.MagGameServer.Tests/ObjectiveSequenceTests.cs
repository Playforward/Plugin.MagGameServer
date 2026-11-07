using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>What blows a structure up: the sequence an objective plays (docs/PROTOCOL.md, NetObjectGameObjective).</summary>
public sealed class ObjectiveSequenceTests
{
    private static GameData Data212 => GameData.For(MagClientVersion.Patch212);
    private static ObjectiveStates States => Data212.ObjectiveStates;
    private const string Canal = "mag_canal_final";

    private static IEnumerable<ObjectiveInfo> Structures(string level) =>
        ObjectiveTable.For(level).Where(o => o.Class == "ObjectiveDemolitionStructural" && o.SubType != "Invalid");

    private static ObjectiveRun Started(ObjectiveInfo info)
    {
        ObjectiveRun run = new(info, States.IdOf(info.InitialState ?? "Deactivated"), 1000);
        run.EnterSequence(States.NameOf(run.State), 1000);
        return run;
    }

    [Fact]
    public void The_sequence_fields_are_found_by_type()
    {
        foreach (MagClientVersion version in new[] { MagClientVersion.Retail, MagClientVersion.Patch212 })
        {
            ObjectiveFields layout = GameData.For(version).NetFields.Objective;
            Assert.Equal(9, layout.Sequence);
            Assert.Equal(10, layout.SequenceTime);
        }
    }

    [Fact]
    public void Every_structure_stands_at_sequence_0_and_goes_to_1_when_completed()
    {
        foreach (ObjectiveInfo info in Structures("mag_voz_final").Concat(Structures("mag_canal_final")))
        {
            ObjectiveRun run = Started(info);
            if (info.InitialState is null or "Deactivated")
                Assert.Equal(0, run.Sequence);
            run.Set(States.Activated, 1, 2000, States);
            run.Set(States.Completed, 1, 3000, States);
            Assert.Equal(1, run.Sequence);
            Assert.Equal(3000u, run.SequenceAt);
        }
    }

    [Fact]
    public void Arming_leaves_the_sequence_alone()
    {
        ObjectiveRun run = Started(Structures("mag_voz_final").First());
        run.Set(States.Activating, 1, 2000, States);
        run.Set(States.Activated, 1, 2500, States);
        Assert.Equal(0, run.Sequence);
        Assert.Equal(1000u, run.SequenceAt);
    }

    [Fact]
    public void A_repair_restores_the_structure()
    {
        ObjectiveInfo bunker = Structures("mag_voz_final").First(o => o.SubType == "DefensiveEmplacement");
        ObjectiveRun run = Started(bunker);
        run.Set(States.Completed, 1, 3000, States);
        run.Set((byte)States.IdOf("Repaired"), 2, 4000, States);
        Assert.Equal(0, run.Sequence);

        // Gates have a sequence of their own for it.
        ObjectiveRun gate = Started(Structures("mag_voz_final").First(o => o.SubType == "Gate"));
        gate.Set(States.Completed, 1, 3000, States);
        gate.Set((byte)States.IdOf("Repaired"), 2, 4000, States);
        Assert.Equal(2, gate.Sequence);
    }

    [Fact]
    public void An_objective_without_sequences_sends_none()
    {
        ObjectiveInfo plain = ObjectiveTable.For("mag_voz_final").First(o => o.Sequences.Values.All(s => s < 0));
        ObjectiveRun run = Started(plain);
        Assert.Equal(ObjectiveRun.NoSequence, run.Sequence);
    }

    [Fact]
    public void The_update_carries_the_sequence_and_when_it_started()
    {
        ObjectiveFields layout = Data212.NetFields.Objective;
        ZipperBitWriter writer = new();
        ObjectiveObject.Write(new FieldWriter(writer), layout, Data212.NetStructs.StateActor, new ObjectiveState(States.Completed, 5000, 1), sequence: 1, sequenceTime: 5000);
        ZipperBitReader r = new(writer.ToArray());
        for (int field = 0; field < layout.StateActor; field++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool());
        r.ReadBits(8 + 32 + 16 + 8 + 8);                 // the state, as 2.12's five members
        for (int field = layout.StateActor + 1; field < layout.Sequence; field++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool()); Assert.Equal(1u, r.ReadU32());
        Assert.True(r.ReadBool()); Assert.Equal(5000u, r.ReadU32());
    }

    [Fact]
    public void A_bunkers_charge_is_just_enough_to_destroy_it()
    {
        ObjectiveInfo info = Structures("mag_voz_final").First(o => o.SubType == "DefensiveEmplacement");
        Assert.Equal(3000, info.Blast!.Damage);
        Assert.Equal(15, info.Blast.FullRadius);
        Assert.Equal(10, info.Blast.HalfRadius);

        VehicleData bunker = Data212.Vehicles.Find("DefensiveEmplacement", 0)!.Data;
        float through = Data212.Vehicles.ArmorOf(bunker)!.Reduce(info.Blast.Damage);
        Assert.Equal(180, through, 0.01f);
        Assert.True(through >= bunker.MaxHitpoints);     // 175
    }

    [Fact]
    public void A_blast_falls_off_by_its_two_radii()
    {
        Assert.Equal(1, Grenades.Falloff(15, 10, 0));
        Assert.Equal(0.5f, Grenades.Falloff(15, 10, 10), 0.01f);
        Assert.Equal(0, Grenades.Falloff(15, 10, 15));
    }

    [Fact]
    public void A_bunker_keeps_its_spawn_until_it_is_blown_and_gets_it_back_when_repaired()
    {
        ObjectiveInfo bunker = ObjectiveTable.For(Canal).First(o => o.ForwardSpawnPoint is { } p && SpawnPoints.Info(Canal, p)?.TypeName == "SpawnPointFieldHospital");
        bool startsUsable = SpawnPoints.Info(Canal, bunker.ForwardSpawnPoint!.Value)?.Active == true;
        Assert.True(startsUsable);

        Assert.True(States.ForwardSpawnUsable(States.Deactivated, startsUsable));
        Assert.True(States.ForwardSpawnUsable(States.Activated, startsUsable));        // armed, still standing
        Assert.False(States.ForwardSpawnUsable(States.Completed, startsUsable));
        Assert.False(States.ForwardSpawnUsable(States.IdOf("Repairing"), startsUsable));
        Assert.True(States.ForwardSpawnUsable(States.IdOf("Repaired"), startsUsable));
    }

    [Fact]
    public void A_drop_zone_opens_when_its_objective_falls_and_closes_when_it_is_repaired()
    {
        bool startsUsable = false;
        Assert.False(States.ForwardSpawnUsable(States.Deactivated, startsUsable));
        Assert.True(States.ForwardSpawnUsable(States.Completed, startsUsable));
        Assert.True(States.ForwardSpawnUsable(States.IdOf("Repairing"), startsUsable));
        Assert.False(States.ForwardSpawnUsable(States.IdOf("Repaired"), startsUsable));
    }

    [Fact]
    public void Locking_an_objective_leaves_its_spawn_as_it_was()
    {
        Assert.Null(States.ForwardSpawnUsable(States.IdOf("Locked"), true));
        Assert.Null(States.ForwardSpawnUsable(States.IdOf("Locked"), false));
    }

    [Fact]
    public void Every_forward_spawn_is_its_objectives_owners_or_the_other_teams()
    {
        foreach (string level in new[] { Canal, "mag_kennicott_final", "mag_unalaska_final" })
            foreach (ObjectiveInfo objective in ObjectiveTable.For(level).Where(o => o.ForwardSpawnPoint is not null && o.OwnerTeam is not null))
            {
                SpawnPointInfo point = SpawnPoints.Info(level, objective.ForwardSpawnPoint!.Value)!;
                Assert.Equal(point.Team == objective.OwnerTeam, point.Active == true);
            }
    }
}

/// <summary>Every DLC level has what a game needs: three teams or two, spawns for each, a squad list, and vehicles it can place.</summary>
public sealed class DlcLevelTests
{
    private static GameData Data212 => GameData.For(MagClientVersion.Patch212);

    public static TheoryData<string, int> Levels => new()
    {
        { "mag_interdiction_raven_final", 2 }, { "mag_interdiction_sver_final", 2 }, { "mag_interdiction_valor_final", 2 },
        { "mag_3fsabotage_raven_final", 3 }, { "mag_3fsabotage_valor_final", 3 }, { "mag_3f_sabotage_sver_final", 3 },
    };

    [Theory]
    [MemberData(nameof(Levels))]
    public void A_dlc_level_has_spawns_for_every_team(string level, int teams)
    {
        for (int team = 0; team < teams; team++)
            Assert.Equal(team, SpawnPoints.Info(level, SpawnPoints.ForTeam(level, team, 0))?.Team);
        Assert.NotEmpty(ObjectiveTable.For(level));
    }

    [Theory]
    [MemberData(nameof(Levels))]
    public void A_dlc_level_places_its_vehicles(string level, int teams)
    {
        List<string> skipped = [];
        IReadOnlyList<VehicleRun> vehicles = Vehicles.ForLevel(level, Data212.Vehicles, team => team % 3, _ => true, skipped.Add, null);
        Assert.True(vehicles.Count > 0, $"{level}: nothing placed; skipped {string.Join("; ", skipped)}");
        Assert.All(vehicles, v => Assert.InRange(v.Team, 0, teams - 1));
    }
}
