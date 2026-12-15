using BotBrain.Protocol;
using ObjectiveInfo = BotBrain.Protocol.ObjectiveInfo;
using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// Acquisition's, Domination's and Escalation's objectives as the bots' brain
/// is told them (2026-12-02, <see cref="BotObjectives"/>): every chain from
/// the level's own script calls.
/// </summary>
public sealed class BotModesTests
{
    private static GameData Data212 => GameData.For(MagClientVersion.Patch212);

    private static (BotObjectives Objectives, IReadOnlyList<ObjectiveRun> Runs, ObjectiveStates States) For(string gameType, string level,
        IReadOnlyList<VehicleRun>? vehicles = null, Func<ushort, int?>? teamOf = null)
    {
        ObjectiveStates states = Data212.ObjectiveStates;
        IReadOnlyList<ObjectiveRun> runs = [.. ObjectiveTable.For(level).Select(o => new ObjectiveRun(o, states.IdOf(o.InitialState ?? "Deactivated")))];
        return (new BotObjectives(gameType, runs, states, level, vehicles, teamOf), runs, states);
    }

    private static ObjectiveInfo Named(ObjectivesMessage message, IReadOnlyList<ObjectiveRun> runs, string displayName) =>
        message.Objectives.Single(o => o.Tool is null && runs.First(r => r.Info.Index == o.Id).Info.DisplayName == displayName);

    /// <summary>
    /// Baku: eight lettered stations, each behind its burn-off tower and
    /// cooling tower; a platoon's cooling towers need both its burn-off
    /// towers, its stations both its cooling towers (gametype_256_subprimary.lua).
    /// </summary>
    [Fact]
    public void Dominations_stations_need_both_cooling_towers_which_need_both_burn_off_towers()
    {
        (BotObjectives objectives, IReadOnlyList<ObjectiveRun> runs, _) = For(MagGameTypes.Domination, "mag_baku_final");
        ObjectivesMessage message = objectives.Message();
        List<ObjectiveInfo> played = [.. message.Objectives.Where(o => o.Tool is null)];
        Assert.Equal(24, played.Count);
        Assert.All(played, o => Assert.Equal(("interact", 1, 1f), (o.Primitive, o.OwnerTeam, o.Progress)));
        // Baku's first platoon pair, by the table: 0 burn-off A, 1 cooling A, 2 station A; 3, 4, 5 the same for B [data].
        Assert.Empty(played.Single(o => o.Id == 0).Requires);
        Assert.Equal([0, 3], played.Single(o => o.Id == 1).Requires);
        Assert.Equal([1, 4], played.Single(o => o.Id == 2).Requires);
        Assert.Equal([3, 0], played.Single(o => o.Id == 4).Requires);
        Assert.Equal([4, 1], played.Single(o => o.Id == 5).Requires);
        Assert.Equal(8, played.Count(o => runs.First(r => r.Info.Index == o.Id).Info.Category == "Primary"));
    }

    /// <summary>
    /// Elk Bay: four transports and their arrivals; an arrival is "carry"
    /// with its transport (the vehicle of its VehicleSpawnPoint) as the
    /// attached entity, needs its hack, and a route's second transport needs
    /// the first one's arrival (gametype_128.lua). A bot can't work an arrival by hand.
    /// </summary>
    [Fact]
    public void Acquisitions_arrivals_are_carried_in_by_their_own_transport()
    {
        const string level = "mag_alaska_subpen_final";
        int[] factions = [0, 1];
        IReadOnlyList<VehicleRun> vehicles = Vehicles.ForLevel(level, Data212.Vehicles, t => factions[t],
            v => v.NetClass is { } c && Data212.NetFields.Vehicle(c) is { } layout && (layout is { Position: not null, Rotation: not null } || v.IsStationary));
        (BotObjectives objectives, IReadOnlyList<ObjectiveRun> runs, _) = For(MagGameTypes.Acquisition, level, vehicles);
        ObjectivesMessage message = objectives.Message();
        List<ObjectiveInfo> played = [.. message.Objectives.Where(o => o.Tool is null)];
        Assert.Equal(8, played.Count);
        List<ObjectiveInfo> arrivals = [.. played.Where(o => o.Primitive == "carry")];
        Assert.Equal(4, arrivals.Count);
        foreach (ObjectiveInfo arrival in arrivals)
        {
            ObjectiveRun run = runs.First(r => r.Info.Index == arrival.Id);
            int index = (int)(arrival.AttachedEntity - BotTurret.VehicleIdBase);
            Assert.InRange(index, 0, vehicles.Count - 1);
            Assert.Equal(run.Info.VehicleSpawnPoint, vehicles[index].SpawnPoint);
            Assert.Equal(run.Info.ArrivalRadius, arrival.Radius);
            Assert.Single(arrival.Requires);
            Assert.Equal("OBJ_PRI_Transport_Vehicle", runs.First(r => r.Info.Index == arrival.Requires[0]).Info.DisplayName);
            Assert.Equal(1, arrival.OwnerTeam);
        }
        // Elk Bay's chain [data]: 5 hack 1a, 6 arrival 1a, 7 hack 1b (needs 6), 8 arrival 1b; 9..12 the second route.
        Assert.Empty(played.Single(o => o.Id == 5).Requires);
        Assert.Equal([6], played.Single(o => o.Id == 7).Requires);
        Assert.Equal([10], played.Single(o => o.Id == 11).Requires);
        ObjectiveRun arrival1a = runs.First(r => r.Info.Index == 6);
        System.Numerics.Vector3 at = new(arrival1a.Info.Position![0], arrival1a.Info.Position[1], arrival1a.Info.Position[2]);
        Assert.Null(objectives.Near(at));
    }

    /// <summary>
    /// Escalation on Raven, three teams: A, B, C start nobody's, D is shut;
    /// team 2 taking A makes it team 2's (the claim's hold the claimer's
    /// while it runs), as the objective's own team says.
    /// </summary>
    [Fact]
    public void Escalations_letters_are_anyones_and_go_to_whoever_takes_them()
    {
        int TeamOf(ushort actor) => actor == 7 ? 2 : 0;
        (BotObjectives objectives, IReadOnlyList<ObjectiveRun> runs, ObjectiveStates states) =
            For(MagGameTypes.Escalation, "mag_3fsabotage_raven_final", teamOf: actor => TeamOf(actor));
        ObjectivesMessage message = objectives.Message();
        List<ObjectiveInfo> played = [.. message.Objectives.Where(o => o.Tool is null)];
        Assert.Equal(4, played.Count);
        Assert.All(played.Take(3), o => Assert.Equal((255, 1f, false), (o.OwnerTeam, o.Progress, o.Locked)));
        Assert.True(Named(message, runs, "OBJ_PRI_Power_Grid").Locked);
        Assert.All(played, o => Assert.Empty(o.Requires));

        ObjectiveRun a = runs.First(r => r.Info.Index == played[0].Id);
        List<EventRecord> events = [];
        Assert.True(a.Start(true, states, actor: 7, now: 1000));
        objectives.Poll(2000, events);
        Assert.Empty(events);                                          // being worked: still nobody's
        Assert.True(a.Advance(states, 4000, actor => TeamOf(actor)));
        objectives.Poll(4000, events);
        Assert.Equal((2u, 0f), (events[^1].B, events[^1].Value));     // team 2's hold runs
        Assert.True(a.Advance(states, 24000, actor => TeamOf(actor)));
        Assert.True(a.Advance(states, 25000, actor => TeamOf(actor))); // captured, then settled a second later
        objectives.Poll(25000, events);
        Assert.Equal((2u, 1f), (events[^1].B, events[^1].Value));
    }

    /// <summary>
    /// Every structure goes to the brain with what it is worth, in the owner's
    /// order (2026-12-03): AA, bunker, mortar, motor pool, bridge, gate, sensor,
    /// roadblock.
    /// </summary>
    [Fact]
    public void Structures_are_valued_in_the_owners_order()
    {
        string[] order = ["AntiAircraft", "DefensiveEmplacement", "Mortar", "MotorPool", "Bridge", "Gate", "SensorNetwork", "Fortification"];
        float[] values = [.. order.Select(BotObjectives.StructureValue)];
        for (int i = 1; i < values.Length; i++)
            Assert.True(values[i] <= values[i - 1], $"{order[i]} {values[i]} above {order[i - 1]} {values[i - 1]}");
        Assert.All(values, v => Assert.InRange(v, 0f, 1f));
    }

    /// <summary>
    /// A charge on one of the defenders' bunkers: a defender rushing to pull it
    /// respawns at the open point nearest it, which on Unalaska is the bunker's
    /// own (the owner, 2026-12-04: "I remember trying to spawn at the bunker to
    /// quickly go and disarm it").
    /// </summary>
    [Fact]
    public void A_defender_rushing_to_an_armed_bunker_spawns_at_it()
    {
        Plugin.MagGameServer.Battle.ObjectiveInfo bunker = ObjectiveTable.For("mag_unalaska_final").First(o => o.SubType == "DefensiveEmplacement" && o.ForwardSpawnPoint is not null);
        System.Numerics.Vector3 at = new(bunker.Position![0], bunker.Position[1], bunker.Position[2]);
        Assert.Equal(bunker.ForwardSpawnPoint, BotGame.NearestOpenPoint("mag_unalaska_final", 1, new Dictionary<ushort, bool>(), at));
        Assert.Null(BotGame.NearestOpenPoint("mag_unalaska_final", 1, SpawnPoints.All("mag_unalaska_final").ToDictionary(p => p.Index, _ => false), at));
    }

    /// <summary>
    /// Squad lanes (2026-12-04): Canal's objectives carry the squads whose list
    /// in the level names them (each pair of a platoon's squads shares three,
    /// on both sides), and every structure carries the squads of the listed
    /// objective nearest it.
    /// </summary>
    [Fact]
    public void Canals_objectives_and_structures_name_their_squads()
    {
        const string Canal = "mag_canal_final";
        Protocol.NetObjectTypes types = Data212.ObjectTypes;
        Dictionary<int, int[]> lanes = BotObjectives.Lanes(Canal, 2, types);
        ObjectiveStates states = Data212.ObjectiveStates;
        IReadOnlyList<ObjectiveRun> runs = [.. ObjectiveTable.For(Canal).Select(o => new ObjectiveRun(o, states.IdOf(o.InitialState ?? "Deactivated")))];
        ObjectivesMessage message = new BotObjectives(MagGameTypes.Domination, runs, states, Canal, lanes: lanes).Message();

        // Team 0's first platoon: squads 0 and 1 share objectives 0-2, squads 2 and 3 objectives 3-5; team 1's squads the same.
        int company = types.SquadsPerCompany;
        Assert.Equal([0, 1, company, company + 1], lanes[0]);
        Assert.Equal([2, 3, company + 2, company + 3], lanes[4]);
        List<ObjectiveInfo> listed = [.. message.Objectives.Where(o => o.Tool is null && lanes.ContainsKey(o.Id))];
        Assert.NotEmpty(listed);
        Assert.All(listed, o => Assert.Equal(lanes[o.Id], o.Squads));
        List<ObjectiveInfo> structures = [.. message.Objectives.Where(o => o.Tool == "repair")];
        Assert.NotEmpty(structures);
        Assert.All(structures, o => Assert.NotNull(o.Squads));
        // Spread over the lanes, not all given to one.
        Assert.True(structures.Select(o => string.Join(",", o.Squads!)).Distinct().Count() >= 6);

        // A level without lists: nobody's.
        Assert.Empty(BotObjectives.Lanes("mag_raven_sup_final", 2, types));
        Assert.All(new BotObjectives(MagGameTypes.Domination, runs, states, Canal).Message().Objectives, o => Assert.Null(o.Squads));
    }

    [Fact]
    public void Large_structures_expose_outer_interact_reach_for_bunkers_and_sensors()
    {
        Assert.Equal(9f, BotObjectives.StructureReach("DefensiveEmplacement"));
        Assert.Equal(6f, BotObjectives.StructureReach("SensorNetwork"));
        const string Baku = "mag_baku_final";
        ObjectiveStates states = Data212.ObjectiveStates;
        IReadOnlyList<ObjectiveRun> runs = [.. ObjectiveTable.For(Baku).Select(o => new ObjectiveRun(o, states.IdOf(o.InitialState ?? "Deactivated")))];
        BotObjectives objectives = new(MagGameTypes.Domination, runs, states, Baku);
        ObjectivesMessage message = objectives.Message();

        Plugin.MagGameServer.Battle.ObjectiveInfo bunker = ObjectiveTable.For(Baku).First(o => o.SubType == "DefensiveEmplacement" && o.CanRepair == true);
        BotBrain.Protocol.ObjectiveInfo wireBunker = message.Objectives.Single(o => o.Id == bunker.Index);
        Assert.Equal(9f, wireBunker.Radius);

        System.Numerics.Vector3 at = new(bunker.Position![0], bunker.Position[1], bunker.Position[2]);
        BotObjectives.Entry? hit = objectives.Near(at + new System.Numerics.Vector3(6.5f, 0, 0), repairs: true);
        Assert.NotNull(hit);
        Assert.Equal(bunker.Index, hit!.Index);
        Assert.Null(objectives.Near(at + new System.Numerics.Vector3(10f, 0, 0), repairs: true));
    }
}
