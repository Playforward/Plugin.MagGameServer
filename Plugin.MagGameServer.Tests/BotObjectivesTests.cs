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
}
