using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// The level scripts run on the game's own Lua: these load the scripts from
/// a local extract of the disc (MAG_SCRIPTS, else the RE-Work extract next to
/// the repo) and skip without one, since the scripts aren't shipped.
/// </summary>
public sealed class ObjectiveScriptingTests
{
    private static readonly ObjectiveStates States = GameData.For(MagClientVersion.Patch212).ObjectiveStates;

    private static string ScriptsDir()
    {
        string? dir = Environment.GetEnvironmentVariable("MAG_SCRIPTS");
        dir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Documents/projects/RE-Work/mag/v212/gamedata/merged/run/mag/ps3/scripts");
        if (!File.Exists(Path.Combine(dir, "objective_control", "gametype_64.lua")))
            Assert.Skip($"no extract of the game's scripts at {dir} (set MAG_SCRIPTS)");
        return dir;
    }

    /// <summary>Applies the states scripts set, then runs the hook of each, as the game component does; keeps the bleed and flags in a score.</summary>
    private sealed class Host : IObjectiveScriptHost
    {
        public ObjectiveScripting? Scripting;
        public uint Now { get; set; }
        public int TeamCount { get; set; } = 2;
        public GameScore Score = new([1200, 1000], 50, 2000);

        public void ChangeTeamScore(int team, int amount) => Score.Change(team, amount, ScoreChangeReasons.PrimaryObjective);

        public void ObjectiveChanged(ObjectiveRun run) { }

        public void SetObjectiveState(ObjectiveRun run, byte state, string by)
        {
            if (run.ForceState(state, Now))
                Scripting!.Entered(run, Now);
        }

        public void SetScoreBleed(int team, uint interval, int amount) => Score.SetBleed(team, interval, amount, Now);

        public void SetGlobalFlag(int flag, bool value) => Score.SetFlag(flag, value);
    }

    private static (ObjectiveScripting Scripting, List<ObjectiveRun> Runs, Host Host) Level(string level)
    {
        List<ObjectiveRun> runs = [.. ObjectiveTable.For(level).Select(o => new ObjectiveRun(o, States.IdOf(o.InitialState ?? "Deactivated")))];
        Host host = new();
        host.Scripting = new ObjectiveScripting(level, ScriptsDir(), States, runs, host);
        return (host.Scripting, runs, host);
    }

    private static void Complete(ObjectiveScripting scripting, Host host, ObjectiveRun run, uint now)
    {
        host.Now = now;
        run.ForceState(States.Completed, now);
        scripting.Entered(run, now);
    }

    private static ObjectiveRun Primary(List<ObjectiveRun> runs, string name, int nth = 0) =>
        runs.Where(r => r.Info.DisplayName == name).ElementAt(nth);

    /// <summary>A player of <paramref name="team"/> (character 100 + team) works an objective through to the end of its hold, hooks and all.</summary>
    private static void Capture(ObjectiveScripting scripting, Host host, ObjectiveRun run, int team, ref uint now)
    {
        Func<ushort, int?> teamOf = character => character - 100;
        Assert.True(run.MayWork(team, null, States));
        Assert.True(run.Start(activate: true, States, (ushort)(100 + team), now));
        scripting.Entered(run, now);
        byte locked = States.IdOf("Locked");
        for (int i = 0; i < 120 && run.State != States.Completed && run.State != locked; i++)
        {
            host.Now = now += 1000;
            if (run.Advance(States, now, teamOf))
                scripting.Entered(run, now);
        }
        Assert.Contains(run.State, new[] { States.Completed, locked });     // a script may lock it at once
    }

    /// <summary>Interdiction's three Command Posts start Neutral; Completed is team 0's, Deactivated team 1's, and each post held bleeds the other team more.</summary>
    [Theory]
    [InlineData("mag_interdiction_raven_final")]
    [InlineData("mag_interdiction_sver_final")]
    [InlineData("mag_interdiction_valor_final")]
    public void Interdiction_bleeds_each_team_by_the_posts_the_other_holds(string level)
    {
        (ObjectiveScripting scripting, List<ObjectiveRun> runs, Host host) = Level(level);
        host.Score = new([1000, 1000], 50, 2000, clockEndsAt: 1200000);
        scripting.StartMission(runs, 0);
        List<ObjectiveRun> posts = [.. runs.Where(r => r.Info.DisplayName == "OBJ_PRI_Command_Post")];
        Assert.Equal(3, posts.Count);
        Assert.All(posts, p => Assert.Equal("Neutral", States.NameOf(p.State)));
        Assert.Equal((0u, 0), host.Score.BleedOf(0));

        uint now = 1000;
        Capture(scripting, host, posts[0], 0, ref now);
        Assert.Equal(14, host.Score.BleedOf(1).Amount);
        Capture(scripting, host, posts[1], 0, ref now);
        Assert.Equal(19, host.Score.BleedOf(1).Amount);
        Capture(scripting, host, posts[2], 0, ref now);
        Assert.Equal(24, host.Score.BleedOf(1).Amount);

        // team 1 takes one back: a retake ends in Deactivated, which is theirs
        host.Now = now;
        Func<ushort, int?> teamOf = character => character - 100;
        Assert.True(posts[0].Start(activate: false, States, 101, now));
        for (int i = 0; i < 40 && posts[0].State != States.Deactivated; i++)
            if (posts[0].Advance(States, host.Now = now += 1000, teamOf))
                scripting.Entered(posts[0], now);
        Assert.Equal(19, host.Score.BleedOf(1).Amount);
        Assert.Equal(14, host.Score.BleedOf(0).Amount);
        Assert.Equal(1, posts[0].Team);                                 // the owner never changes here
    }

    /// <summary>Letting go of a Neutral objective puts it back to Neutral, whichever way it was being taken.</summary>
    [Fact]
    public void Letting_go_of_a_neutral_objective_leaves_it_neutral()
    {
        ObjectiveRun post = new(ObjectiveTable.For("mag_interdiction_raven_final")[0], States.IdOf("Neutral"), 0);
        Assert.True(post.Start(activate: true, States, 1, 0));
        Assert.True(post.Abandon(States, 100));
        Assert.Equal("Neutral", States.NameOf(post.State));
        Assert.True(post.Start(activate: false, States, 2, 200));
        Assert.Equal("Retaking", States.NameOf(post.State));
        Assert.True(post.Abandon(States, 300));
        Assert.Equal("Neutral", States.NameOf(post.State));
    }

    /// <summary>
    /// Escalation, on the real script: A, B and C go to whoever captures them
    /// and settle; two for one team locks them and, 5 s later, opens D for
    /// that team alone, which bleeds; taking D resets the map to neutral.
    /// </summary>
    [Theory]
    [InlineData("mag_3fsabotage_raven_final")]
    [InlineData("mag_3fsabotage_valor_final")]
    [InlineData("mag_3f_sabotage_sver_final")]
    public void Escalation_runs_from_substations_to_the_grid_and_back(string level)
    {
        (ObjectiveScripting scripting, List<ObjectiveRun> runs, Host host) = Level(level);
        host.TeamCount = 3;
        host.Score = new([800, 800, 800], 50, 2000, clockEndsAt: 1200000, lowestWins: true);
        scripting.StartMission(runs, 0);
        List<ObjectiveRun> subs = [.. runs.Where(r => r.Info.OwnOnActivation == true)];
        Assert.Equal(3, subs.Count);
        Assert.All(subs, s => Assert.Equal(ObjectiveRun.NoTeam, s.Team));
        Assert.All(subs, s => Assert.Equal("Neutral", States.NameOf(s.State)));
        ObjectiveRun grid = runs.First(r => r.Info.Category == "Primary" && r.Info.OwnOnActivation != true && r.Info.Class == "ObjectiveSecureAndHold");
        Assert.Equal("Locked", States.NameOf(grid.State));

        Func<ushort, int?> teamOf = character => character - 100;
        uint now = 1000;
        Capture(scripting, host, subs[0], 2, ref now);
        Assert.Equal(2, subs[0].Team);
        Assert.Equal(15, host.Score.BleedOf(2).Amount);
        Assert.True(subs[0].Advance(States, now + ObjectiveRun.SettleMs, teamOf));         // settles a second later
        Assert.Equal("Deactivated", States.NameOf(subs[0].State));
        Assert.Equal(2, subs[0].Team);
        Assert.False(subs[0].MayWork(2, null, States));
        Assert.True(subs[0].MayWork(0, null, States));

        Capture(scripting, host, subs[1], 2, ref now);
        Assert.All(subs, s => Assert.Equal("Locked", States.NameOf(s.State)));
        Assert.Equal(2, grid.ControlTeam);
        for (int i = 0; i < 6; i++)
            scripting.RunDue(host.Now = now += 1000);
        Assert.Equal("Deactivated", States.NameOf(grid.State));
        Assert.Equal(2, grid.Team);
        Assert.Equal((15000u, 30), host.Score.BleedOf(2));
        Assert.Equal(0, host.Score.BleedOf(0).Amount);
        Assert.False(grid.MayWork(2, null, States));

        ushort before = host.Score.Points[2];
        Capture(scripting, host, grid, 0, ref now);
        Assert.Equal(before - 30, host.Score.Points[2]);                 // the holder's one-time points
        Assert.All(subs, s => Assert.Equal("Neutral", States.NameOf(s.State)));
        Assert.All(subs, s => Assert.Equal(ObjectiveRun.NoTeam, s.Team));
        Assert.Equal("Locked", States.NameOf(grid.State));
        Assert.Equal(0, host.Score.BleedOf(2).Amount);
    }

    /// <summary>A third team undoing another's capture takes it over instead of ending it; the owner's undo ends it.</summary>
    [Fact]
    public void A_third_team_undoing_a_capture_takes_it_over()
    {
        ObjectiveInfo info = ObjectiveTable.For("mag_3fsabotage_raven_final")[0];
        Func<ushort, int?> teamOf = character => character - 100;
        ObjectiveRun run = new(info, States.IdOf("Neutral"), 0);
        run.Team = 1;
        Assert.True(run.Start(activate: true, States, 100, 0));
        Assert.True(run.Advance(States, info.TimeTo("activate")!.Value, teamOf));
        Assert.Equal(States.Activated, run.State);
        uint now = 10000;
        Assert.True(run.Start(activate: false, States, 102, now));
        Assert.True(run.Advance(States, now + info.TimeTo("deactivate")!.Value, teamOf));
        Assert.Equal(States.Activated, run.State);                       // team 2 has it now
        Assert.Equal(102, run.Actor);
        Assert.True(run.Start(activate: false, States, 101, now + 5000));
        Assert.True(run.Advance(States, now + 5000 + info.TimeTo("deactivate")!.Value, teamOf));
        Assert.Equal(States.Deactivated, run.State);
    }

    /// <summary>An Arrival completes for its vehicle only from Deactivated: Acquisition's script keeps it Inactive until the transport is hacked.</summary>
    [Fact]
    public void Acquisitions_arrival_waits_for_the_hack_and_costs_the_defenders()
    {
        (ObjectiveScripting scripting, List<ObjectiveRun> runs, Host host) = Level("mag_voz_final");
        ObjectiveRun arrival = runs.First(r => r.Info.Class == "ObjectiveArrival");
        Assert.Equal(arrival.Info.Index, arrival.Info.VehicleSpawnPoint);    // on this level, by chance of its numbering
        Assert.True(arrival.Info.ArrivalRadius > 0);
        Assert.True(arrival.Info.CompletionCost >= 500);
        scripting.StartMission(runs, 0);
        Assert.Equal("Inactive", States.NameOf(arrival.State));
        Assert.False(arrival.Arrive(States, 1, 1000));

        ObjectiveRun transport = runs.First(r => r.Info.ForwardSpawnPoint == arrival.Info.VehicleSpawnPoint);
        Complete(scripting, host, transport, 2000);
        Assert.Equal("Deactivated", States.NameOf(arrival.State));
        Assert.True(arrival.Arrive(States, 1, 3000));
        Assert.Equal(States.Completed, arrival.State);
    }

    /// <summary>
    /// Acquisition's real script: hacking a transport opens its arrival and
    /// switches its volume off; a transport back in Deactivated closes the
    /// arrival and switches the volume on. Its calls reach the server instead
    /// of the stand-in (the volume is recorded, not applied).
    /// </summary>
    [Fact]
    public void Acquisitions_script_switches_its_volumes_with_the_transports()
    {
        (ObjectiveScripting scripting, List<ObjectiveRun> runs, Host host) = Level("mag_voz_final");
        ObjectiveRun transport = runs.First(r => r.Info.DisplayName?.Contains("Transport") == true && r.Info.Scripts.Count > 0);

        host.Now = 1000;
        transport.ForceState(States.Deactivated, 1000);
        transport.ForceState(States.Activated, 1000);
        Complete(scripting, host, transport, 2000);
        int on = scripting.DamageVolumesOn.Count;

        host.Now = 3000;
        transport.ForceState(States.Deactivated, 3000);
        scripting.Entered(transport, 3000);

        Assert.True(scripting.DamageVolumesOn.Count > on);
    }

    /// <summary>
    /// Domination's scripts switch abilities per platoon object, and the
    /// server finds a squad's platoon by name: Baku's attackers (team 0) have
    /// their air strikes off until their AA objective falls, its defenders
    /// (team 1) the mortar barrage on (bots called the switched-off cluster
    /// bombs, 2026-12-03).
    /// </summary>
    [Fact]
    public void Dominations_scripts_switch_abilities_for_the_platoons_the_server_finds_by_name()
    {
        (ObjectiveScripting scripting, List<ObjectiveRun> runs, Host _) = Level("mag_baku_final");
        scripting.StartMission(runs, 0);
        Protocol.NetObjectTypes types = GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).ObjectTypes;
        for (int platoon = 0; platoon < 4; platoon++)
        {
            string? attackers = SquadSpawns.PlatoonNameOf("mag_baku_final", platoon * types.SquadsPerPlatoon, types);
            string? defenders = SquadSpawns.PlatoonNameOf("mag_baku_final", types.SquadsPerCompany + platoon * types.SquadsPerPlatoon, types);
            Assert.NotNull(attackers);
            Assert.NotNull(defenders);
            Assert.False(scripting.AbilityEnabled(attackers, "ClusterBomb"));
            Assert.False(scripting.AbilityEnabled(attackers, "StrafingRun"));
            Assert.True(scripting.AbilityEnabled(defenders, "MortarBarrage"));
        }
    }

    /// <summary>
    /// Domination: each platoon's section opens on its own. Both Burnoff Towers
    /// of a section lock and open its Cooling Towers after the script's delay,
    /// and both of those open its station. The other sections stay where they were.
    /// </summary>
    [Theory]
    [InlineData("mag_canal_final", 0, 3)]
    [InlineData("mag_unalaska_final", 16, 19)]
    public void Domination_opens_each_sections_links_when_its_pair_falls(string level, int burnoffA, int burnoffB)
    {
        (ObjectiveScripting scripting, List<ObjectiveRun> runs, Host host) = Level(level);
        scripting.StartMission(runs, 0);
        ObjectiveRun Run(int index) => runs.First(r => r.Info.Index == index);
        string StateOf(int index) => States.NameOf(Run(index).State);
        void Settle(ref uint now)
        {
            for (int i = 0; i < 120; i++)
                scripting.RunDue(now += 1000);
        }

        Assert.Equal("Deactivated", StateOf(burnoffA));
        Assert.Equal("Inactive", StateOf(burnoffA + 1));

        uint now = 1000;
        Complete(scripting, host, Run(burnoffA), now);
        Settle(ref now);
        Assert.Equal("Inactive", StateOf(burnoffA + 1));    // one tower of the pair opens nothing

        Complete(scripting, host, Run(burnoffB), now);
        Settle(ref now);
        Assert.Equal("Locked", StateOf(burnoffA));
        Assert.Equal("Locked", StateOf(burnoffB));
        Assert.Equal("Deactivated", StateOf(burnoffA + 1));
        Assert.Equal("Deactivated", StateOf(burnoffB + 1));
        Assert.Equal("Inactive", StateOf(burnoffA + 2));
        Assert.Equal(1, runs.Count(r => r.Info.DisplayName == "OBJ_PRI_Cooling_Tower" && r.Info.Index == burnoffA + 1 && r.State == States.Deactivated));
        Assert.Equal(2, runs.Count(r => r.Info.DisplayName == "OBJ_PRI_Cooling_Tower" && r.State == States.Deactivated));

        Complete(scripting, host, Run(burnoffA + 1), now);
        Complete(scripting, host, Run(burnoffB + 1), now);
        Settle(ref now);
        Assert.Equal("Deactivated", StateOf(burnoffA + 2));
        Assert.Equal("Deactivated", StateOf(burnoffB + 2));
    }

    [Fact]
    public void Sabotage_on_cosmodrome_locks_the_uplinks_and_opens_c_when_both_fall()
    {
        (ObjectiveScripting scripting, List<ObjectiveRun> runs, Host host) = Level("mag_cosmodrome_final");
        byte locked = States.IdOf("Locked");

        Complete(scripting, host, runs[1], 1000);                     // B falls: A still stands, C stays off
        Assert.Equal(States.Inactive, runs[2].State);
        Assert.NotEqual(locked, runs[1].State);

        Complete(scripting, host, runs[0], 2000);                     // A falls too
        Assert.Equal((locked, locked), (runs[0].State, runs[1].State));
        Assert.Equal((locked, locked), (runs[4].State, runs[5].State));          // the dishes
        Assert.All(runs.Skip(6), spawn => Assert.Equal(States.Completed, spawn.State));   // forward spawns
        Assert.Equal(States.Completed, runs[3].State);         // dummy C: points off the defenders
        Assert.Equal((1000u, 1), host.Score.BleedOf(0));        // the attackers' clock runs, a point a second
        Assert.Equal((0u, 0), host.Score.BleedOf(1));

        Assert.Equal(States.Inactive, runs[2].State);          // C opens 5 s after the dummy completes
        scripting.RunDue(2000 + 4999);
        Assert.Equal(States.Inactive, runs[2].State);
        scripting.RunDue(2000 + 5000);
        Assert.Equal(States.Deactivated, runs[2].State);
    }

    [Theory]
    [InlineData("mag_cosmodrome_final")]
    [InlineData("mag_kennicott_final")]
    public void The_mission_start_runs_the_initial_states_hooks_and_starts_the_clock(string level)
    {
        (ObjectiveScripting scripting, List<ObjectiveRun> runs, Host host) = Level(level);
        Assert.Equal((0u, 0), host.Score.BleedOf(0));
        Assert.True(scripting.StartMission(runs, 0));
        Assert.Equal((1000u, 1), host.Score.BleedOf(0));
        Assert.Equal(States.Inactive, runs[2].State);           // C stays off
        Assert.False(scripting.StartMission(runs, 0));          // once
    }

    [Fact]
    public void Arming_c_holds_the_clock_and_defusing_restarts_it()
    {
        (ObjectiveScripting scripting, List<ObjectiveRun> runs, Host host) = Level("mag_cosmodrome_final");
        ObjectiveRun c = runs[2];
        c.ForceState(States.Activated, 0);
        scripting.Entered(c, 0);
        Assert.Equal((0u, 0), host.Score.BleedOf(0));          // held
        Assert.Equal(1, host.Score.GlobalFlags);                // kGF_PulseClock, bit 0
        c.ForceState(States.Deactivated, 0);
        scripting.Entered(c, 0);
        Assert.Equal((1000u, 1), host.Score.BleedOf(0));
        Assert.Equal(0, host.Score.GlobalFlags);
    }
}
