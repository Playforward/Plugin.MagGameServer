using System.Numerics;
using BotBrain.Protocol;
using ObjectiveInfo = BotBrain.Protocol.ObjectiveInfo;
using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>Sabotage's objectives as the bots' brain is told them (<see cref="BotObjectives"/>).</summary>
public sealed class BotObjectivesTests
{
    private const string Kennicott = "mag_kennicott_final";

    private static (BotObjectives Objectives, IReadOnlyList<ObjectiveRun> Runs, ObjectiveStates States) Sabotage(string gameType = MagGameTypes.Sabotage)
    {
        ObjectiveStates states = GameData.For(MagClientVersion.Patch212).ObjectiveStates;
        IReadOnlyList<ObjectiveRun> runs = [.. ObjectiveTable.For(Kennicott).Select(o => new ObjectiveRun(o, states.IdOf(o.InitialState ?? "Deactivated")))];
        return (new BotObjectives(gameType, runs, states), runs, states);
    }

    [Fact]
    public void Sabotage_is_two_uplinks_then_a_data_center_that_needs_both()
    {
        (BotObjectives objectives, _, _) = Sabotage();
        ObjectivesMessage message = objectives.Message();
        Assert.Equal(3, message.Objectives.Count);
        Assert.All(message.Objectives, o => Assert.Equal(("interact", 1, 1f), (o.Primitive, o.OwnerTeam, o.Progress)));
        ObjectiveInfo a = message.Objectives[0], b = message.Objectives[1], c = message.Objectives[2];
        Assert.Empty(a.Requires);
        Assert.Empty(b.Requires);
        Assert.Equal([a.Id, b.Id], c.Requires);
        // MAG's x and z are the brain's ground plane; y is up.
        Assert.Equal((239.97f, 193.68f, 61.72f), (a.X, a.Y, a.Z));

        Assert.False(Sabotage(MagGameTypes.Acquisition).Objectives.Any);
    }

    [Fact]
    public void An_uplink_changes_hands_when_its_hold_starts_and_settles_when_it_ends()
    {
        (BotObjectives objectives, IReadOnlyList<ObjectiveRun> runs, ObjectiveStates states) = Sabotage();
        objectives.Message();
        BotObjectives.Entry uplink = objectives.Entries[0];
        ObjectiveRun run = uplink.Run;
        List<EventRecord> events = [];

        run.Start(true, states, actor: 5, now: 1000);         // an attacker hacking: still the defenders'
        objectives.Poll(2000, events);
        Assert.Empty(events);

        Assert.True(run.Advance(states, 4000));                 // hacked: the attackers' hold runs 20 s
        objectives.Poll(4000, events);
        Assert.Equal((EventKind.Objective, (uint)uplink.Index, 0u, 0f), (events[^1].Kind, events[^1].A, events[^1].B, events[^1].Value));
        objectives.Poll(14000, events);
        Assert.Equal(0.5f, events[^1].Value, 2);

        Assert.True(run.Advance(states, 24000));                // captured
        objectives.Poll(24000, events);
        Assert.Equal((0u, 1f), (events[^1].B, events[^1].Value));

        run.Start(false, states, actor: 9, now: 30000);         // a defender retaking it: still the attackers'
        int count = events.Count;
        objectives.Poll(31000, events);
        Assert.Equal(count, events.Count);
        Assert.True(run.Advance(states, 33000));                // retaken: the defenders' hold runs
        objectives.Poll(33000, events);
        Assert.Equal((1u, 0f), (events[^1].B, events[^1].Value));
        Assert.True(run.Advance(states, 53000));
        objectives.Poll(53000, events);
        Assert.Equal((1u, 1f), (events[^1].B, events[^1].Value));
    }

    [Fact]
    public void A_locked_uplink_is_flagged_and_keeps_its_holder()
    {
        (BotObjectives objectives, _, ObjectiveStates states) = Sabotage();
        objectives.Message();
        BotObjectives.Entry uplink = objectives.Entries[0];
        uplink.Run.ForceState(states.Completed, 1000, states);   // captured by the attackers
        List<EventRecord> events = [];
        objectives.Poll(1000, events);
        Assert.Equal((0u, 0u), (events[^1].B, events[^1].C));
        uplink.Run.ForceState(states.IdOf("Locked"), 2000, states); // the script locks it
        objectives.Poll(2000, events);
        Assert.Equal((0u, (uint)ObjectiveFlags.Locked, 1f), (events[^1].B, events[^1].C, events[^1].Value));
        Assert.True(objectives.Message().Objectives[0].Locked);
    }

    /// <summary>
    /// Interdiction (2026-11-29): three neutral command posts, nobody's (255)
    /// until a claim's hold begins; team 0 takes one by activating, team 1 by
    /// deactivating, and a hack in progress leaves it with whoever held it.
    /// </summary>
    [Fact]
    public void Interdictions_posts_start_nobodys_and_change_hands_both_ways()
    {
        ObjectiveStates states = GameData.For(MagClientVersion.Patch212).ObjectiveStates;
        IReadOnlyList<ObjectiveRun> runs = [.. ObjectiveTable.For("mag_interdiction_raven_final").Select(o => new ObjectiveRun(o, states.IdOf(o.InitialState ?? "Deactivated")))];
        BotObjectives objectives = new(MagGameTypes.Interdiction, runs, states);
        ObjectivesMessage message = objectives.Message();
        Assert.Equal(3, message.Objectives.Count(o => o.Tool is null));
        Assert.All(message.Objectives.Where(o => o.Tool is null), o => Assert.Equal((255, 1f), (o.OwnerTeam, o.Progress)));
        Assert.All(message.Objectives.Where(o => o.Tool is null), o => Assert.Empty(o.Requires));

        BotObjectives.Entry post = objectives.Entries[0];
        ObjectiveRun run = post.Run;
        List<EventRecord> events = [];
        Assert.True(run.Start(true, states, actor: 5, now: 1000));   // team 0 hacking: still nobody's
        objectives.Poll(2000, events);
        Assert.Empty(events);
        Assert.True(run.Advance(states, 4000));                       // hacked: team 0's hold runs
        objectives.Poll(4000, events);
        Assert.Equal((0u, 0f), (events[^1].B, events[^1].Value));
        Assert.True(run.Advance(states, 24000));                      // held: team 0's
        objectives.Poll(24000, events);
        Assert.Equal((0u, 1f), (events[^1].B, events[^1].Value));

        Assert.True(run.Start(false, states, actor: 9, now: 30000));  // team 1 hacking it: still team 0's
        int count = events.Count;
        objectives.Poll(31000, events);
        Assert.Equal(count, events.Count);
        Assert.True(run.Advance(states, 33000));                      // team 1's hold runs
        objectives.Poll(33000, events);
        Assert.Equal((1u, 0f), (events[^1].B, events[^1].Value));
        Assert.True(run.Advance(states, 53000));
        objectives.Poll(53000, events);
        Assert.Equal((1u, 1f), (events[^1].B, events[^1].Value));
    }

    [Fact]
    public void A_bot_can_work_only_what_it_stands_at()
    {
        (BotObjectives objectives, _, _) = Sabotage();
        BotObjectives.Entry a = objectives.Entries[0];
        Vector3 at = new(239.97f, 61.72f, 193.68f);
        Assert.Same(a, objectives.Near(at + new Vector3(1.5f, 0, 1f)));
        Assert.Null(objectives.Near(at + new Vector3(3f, 0, 0)));
        Assert.Null(objectives.Near(at + new Vector3(0, 6f, 0)));    // the floor above
    }

    /// <summary>
    /// WO-v2-equipment item 3: in any mode, the level's repairable
    /// structures reach the brain as Tool "repair" objectives, whole until
    /// destroyed, then their repair's progress, and whole again when done.
    /// </summary>
    [Fact]
    public void Repairable_structures_reach_the_brain_with_their_integrity()
    {
        ObjectiveStates states = GameData.For(MagClientVersion.Patch212).ObjectiveStates;
        List<ObjectiveRun> runs = [.. ObjectiveTable.For("mag_voz_final").Select(o => new ObjectiveRun(o, states.IdOf(o.InitialState ?? "Deactivated")))];
        runs[33] = new ObjectiveRun(runs[33].Info, states.Completed);   // Voz's roadblock 33, blown
        BotObjectives objectives = new(MagGameTypes.Acquisition, runs, states);
        Assert.Empty(objectives.Entries);                 // Acquisition's own play is not described yet (M10)
        Assert.Equal(runs.Count(r => r.Info.CanRepair == true && r.Info.Position is { Length: >= 3 }), objectives.Repairs.Count);
        Assert.True(objectives.Any);
        ObjectivesMessage message = objectives.Message();
        Assert.All(message.Objectives, o => Assert.Equal(("interact", "repair"), (o.Primitive, o.Tool)));
        BotObjectives.Entry entry = objectives.Repairs.Single(e => e.Run == runs[33]);
        Assert.Equal(0f, message.Objectives.Single(o => o.Id == entry.Index).Progress);
        Assert.All(message.Objectives.Where(o => o.Id != entry.Index), o => Assert.Equal(1f, o.Progress));

        // A repair kit on it every 0.5 s for 15 s of its 30: half whole, told to the brain as it goes.
        List<EventRecord> events = [];
        for (uint t = 0; t <= 15000; t += 500)
        {
            runs[33].Repair(states, 3, t);
            runs[33].AdvanceRepair(states, t);
            objectives.Poll(t, events);
        }
        Assert.Equal(0.5f, events[^1].Value, 1);
        Assert.Equal((uint)entry.Index, events[^1].A);
    }
}
