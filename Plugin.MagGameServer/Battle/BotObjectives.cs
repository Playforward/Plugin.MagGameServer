using System.Numerics;
using BotBrain.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// A game's objectives as the brain sees them: BotBrain's <c>interact</c>
/// primitive (its World.Objectives.cs), with an owner and a progress.
/// <para>Sabotage: its uplinks (category PrimarySub) and the data center
/// (Primary, which the level's script opens once the attackers hold both
/// uplinks, so it <c>requires</c> them). Interdiction (2026-11-29): its three
/// command posts (Primary, ObjectiveSecureAndHold, starting Neutral), which
/// either team takes and the other can take back; owner 255 while neutral.
/// Its two mortar batteries are among the <see cref="Repairs"/> (2026-12-01):
/// the other side sets a charge with interact, the owners pull it or repair
/// the battery. Since 2026-12-02 the other three modes too, every chain
/// read from the level's own script calls (<see cref="LevelScriptTable"/>):
/// Domination's burn-off towers, cooling towers and lettered stations
/// (gametype_256_subprimary.lua: each tower pair <c>requires</c> the pair
/// before it); Acquisition's transport hacks and their arrivals
/// (gametype_128.lua), an arrival as <c>carry</c> with its transport as the
/// attached entity; Escalation's A, B, C and D for three teams
/// (gametype_96_escalation.lua), owners from the objective's own team.</para>
/// <para>Owner and progress, from the objective's state and its owners (the
/// level's OwnerTeam, the defenders):</para>
/// <list type="bullet">
/// <item>Deactivated, Activating (someone arming or hacking), Inactive, Repaired: the defenders', settled (1).</item>
/// <item>Activated (hacked or armed, the hold running), Deactivating (defenders undoing it): the attackers', progress = how far the hold has run.</item>
/// <item>Completed (captured, or blown), Retaking (defenders taking it back): the attackers', settled.</item>
/// <item>Retaken (the defenders' hold running), CancelRetaken (attackers undoing that): the defenders', progress = how far.</item>
/// <item>Locked: whoever had it when it was locked, settled, and flagged locked (<see cref="ObjectiveFlags.Locked"/>).
/// Sabotage's script locks A and B for good the moment the attackers hold both, and opens C
/// (run/mag/ps3/scripts/objective_control/gametype_64.lua, ObjectiveControl).</item>
/// </list>
/// </summary>
internal sealed class BotObjectives
{
    /// <summary>How close a bot must stand to work an objective, metres. [guess] The client decides a person's reach and the server does not check it.</summary>
    public const float Reach = 2.5f;
    /// <summary>How far above or below the objective a bot may stand to work it.</summary>
    public const float ReachUp = 3f;

    internal sealed class Entry(ObjectiveRun run, int index)
    {
        public readonly ObjectiveRun Run = run;
        /// <summary>The objective's id for the brain: its net index.</summary>
        public readonly int Index = index;
        public int Owner;
        public float Progress;
        public bool Locked;
        /// <summary>What the brain was last told.</summary>
        public int SentOwner = -1;
        public float SentProgress = -1;
        public bool SentLocked;
        /// <summary>A structure its owners repair: the brain gets it with Tool "repair" and Progress = integrity.</summary>
        public bool Repairable;
        /// <summary>Starts Neutral, nobody's (Interdiction's command posts): owner 255 until a team's claim begins.</summary>
        public bool Neutral;
        /// <summary>Who held it, settled, before the step now running (a hack in progress still leaves it theirs).</summary>
        public int SettledOwner = 255;
        /// <summary>The objectives (net indexes) a team must hold, settled, to work it, read from the level's scripts; null for the mode's own rule.</summary>
        public int[]? Requires;
        /// <summary>An Acquisition arrival: its transport's place in the game's vehicles (the brain's entity <see cref="BotTurret.VehicleIdBase"/> + it), -1 for none.</summary>
        public int Carry = -1;
        /// <summary>Escalation: the owner is the objective's own team, a running claim the claimer's (three teams).</summary>
        public bool ThreeWay;
        /// <summary>Escalation: the team whose claim runs now (Activated, Retaken; kept while it is undone).</summary>
        public int ClaimTeam = 255;
        /// <summary>The net squads whose area it is (the level's squad objective lists; a structure: the nearest listed objective's), null for none.</summary>
        public int[]? Squads;
    }

    private readonly ObjectiveStates _states;
    internal ObjectiveStates States => _states;
    public readonly List<Entry> Entries = [];
    /// <summary>
    /// Structures the owners can repair, in any mode (WO-v2-equipment item
    /// 3): the level's objectives with CanRepair [data] (bunkers, gates,
    /// roadblocks, AA, mortars, sensor arrays, motor pools, bridges: 27–61
    /// on the Acquisition and Domination levels, 2 on Interdiction's, none
    /// in Sabotage or Suppression). Only their repair is described; the
    /// rest of those modes is not yet (M10).
    /// </summary>
    public readonly List<Entry> Repairs = [];

    /// <summary>
    /// What a structure is worth to its side, for the brain (ObjectiveInfo.Value),
    /// by what it does [data: objective_control/*.lua, the wiki]: the AA battery
    /// keeps the attackers' air strikes and forward spawns off, a bunker is the
    /// defenders' forward spawn, the mortar battery their strikes, the motor pool
    /// their truck spawn, a bridge the attackers' vehicle route, gates and
    /// roadblocks hold back vehicles, the sensor array their sweep. The order is
    /// the owner's (2026-12-03: "yes" to AA, bunker, mortar, motor pool, bridge,
    /// gate, sensor, roadblock); the numbers are a [guess].
    /// </summary>
    internal static float StructureValue(string? subType) => subType switch
    {
        "AntiAircraft" => 1f,
        "DefensiveEmplacement" => 0.9f,
        "Mortar" => 0.8f,
        "MotorPool" => 0.6f,
        "Bridge" => 0.6f,
        "Gate" => 0.55f,
        "SensorNetwork" => 0.5f,
        "Fortification" => 0.4f,
        _ => 0.3f,
    };

    /// <summary>
    /// How close a bot must stand to a structure's centre to arm, defuse or
    /// repair it, metres [guess]. Large solid structures place their objective
    /// point inside the hull (bunkers' dismount points sit 5–7 m out, matching
    /// <see cref="BotTurret.EmplacementReach"/>; Baku's bunkers need up to ~8.1 m,
    /// motor pools up to ~6.8 m, sensor arrays and mortars up to ~5.6 m).
    /// </summary>
    internal static float StructureReach(string? subType) => subType switch
    {
        "DefensiveEmplacement" => 9f,
        "MotorPool" => 7.5f,
        "Bridge" => 7.5f,
        "SensorNetwork" => 6f,
        "Mortar" => 6f,
        "AntiAircraft" => 6f,
        "Gate" => 6f,
        "Fortification" => 6f,
        _ => Reach,
    };

    private readonly Func<ushort, int?> _teamOf;

    public BotObjectives(string gameType, IReadOnlyList<ObjectiveRun> runs, ObjectiveStates states,
        string? level = null, IReadOnlyList<VehicleRun>? vehicles = null, Func<ushort, int?>? teamOf = null,
        IReadOnlyDictionary<int, int[]>? lanes = null)
    {
        _states = states;
        _teamOf = teamOf ?? (_ => null);
        foreach (ObjectiveRun run in runs)
        {
            if (run.Info is { CanRepair: true, Position.Length: >= 3 })
                Repairs.Add(new Entry(run, run.Info.Index) { Repairable = true });
        }
        foreach (Entry e in Repairs)
            Read(e, 0);
        if (gameType == Plugin.Medius.Extensions.Mag.MagGameTypes.Interdiction)
        {
            foreach (ObjectiveRun run in runs)
            {
                if (run.Info is { Category: "Primary", Class: "ObjectiveSecureAndHold", InitialState: "Neutral", Position.Length: >= 3 })
                    Entries.Add(new Entry(run, run.Info.Index) { Neutral = true });
            }
        }
        else if (gameType == Plugin.Medius.Extensions.Mag.MagGameTypes.Sabotage)
        {
            foreach (ObjectiveRun run in runs)
            {
                if (run.Info is { Category: "PrimarySub" or "Primary", DisplayName: not null, Position.Length: >= 3 })
                    Entries.Add(new Entry(run, run.Info.Index));
            }
        }
        else if (gameType is Plugin.Medius.Extensions.Mag.MagGameTypes.Domination or Plugin.Medius.Extensions.Mag.MagGameTypes.Acquisition
                 or Plugin.Medius.Extensions.Mag.MagGameTypes.Escalation)
            Chains(gameType, runs, level, vehicles ?? []);
        foreach (Entry e in Entries)
            Read(e, 0);
        if (lanes is { Count: > 0 })
            SetLanes(runs, lanes);
    }

    /// <summary>
    /// Each objective's squads (net squad numbers, as the unit events give them
    /// to the brain): the squads whose objective list in the level names it
    /// [data: squadObjectiveLists, <see cref="SquadSpawns.ObjectivesOf"/>]. Empty
    /// for a level without lists (Suppression, Sabotage).
    /// </summary>
    internal static Dictionary<int, int[]> Lanes(string? level, int teams, Protocol.NetObjectTypes types)
    {
        Dictionary<int, List<int>> lanes = [];
        for (int squad = 0; squad < teams * types.SquadsPerCompany; squad++)
            foreach (ushort objective in SquadSpawns.ObjectivesOf(level, squad, types).Distinct())
                (lanes.TryGetValue(objective, out List<int>? list) ? list : lanes[objective] = []).Add(squad);
        return lanes.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
    }

    /// <summary>
    /// Whose area each objective is, for the brain (ObjectiveInfo.Squads,
    /// agreed with the owner 2026-12-04): the squads whose squad objective list
    /// names it [data: the level's squadObjectiveLists, <see cref="SquadSpawns.ObjectivesOf"/>].
    /// A structure is on no list; it goes with the listed objective nearest to it
    /// [guess: the level places each squad's bunker, gates and AA by its lane].
    /// </summary>
    private void SetLanes(IReadOnlyList<ObjectiveRun> runs, IReadOnlyDictionary<int, int[]> lanes)
    {
        List<(Vector3 At, int[] Squads)> listed = [];
        foreach (ObjectiveRun run in runs)
            if (lanes.TryGetValue(run.Info.Index, out int[]? squads) && run.Info.Position is { Length: >= 3 })
                listed.Add((Position(run), squads));
        foreach (Entry e in Entries)
            if (lanes.TryGetValue(e.Index, out int[]? squads))
                e.Squads = squads;
        if (listed.Count == 0)
            return;
        foreach (Entry e in Repairs)
        {
            Vector3 at = Position(e.Run);
            e.Squads = listed.MinBy(l => Vector2.DistanceSquared(new Vector2(l.At.X, l.At.Z), new Vector2(at.X, at.Z))).Squads;
        }
    }

    /// <summary>The calls a level's scripts make to <paramref name="script"/>'s ObjectiveControl, each as its parameters' objectives (null where one names no objective).</summary>
    private static List<ObjectiveRun?[]> ControlCalls(string? level, IReadOnlyList<ObjectiveRun> runs, string script)
    {
        Dictionary<string, ObjectiveRun> byName = [];
        foreach (ObjectiveRun run in runs)
            if (run.Info.Name is { } name)
                byName.TryAdd(name, run);
        HashSet<string> seen = [];
        List<ObjectiveRun?[]> calls = [];
        foreach (LevelScriptObject obj in LevelScriptTable.For(level).Values)
            foreach (LevelScriptCall call in obj.Calls())
            {
                if (call.Script != "objective_control/" + script || call.Function != "ObjectiveControl")
                    continue;
                ObjectiveRun?[] args = [.. call.Params.Select(p => p.Object is { } o ? byName.GetValueOrDefault(o) : null)];
                if (seen.Add(string.Join(",", args.Select(a => a?.Info.Index.ToString() ?? "-"))))
                    calls.Add(args);
            }
        return calls;
    }

    /// <summary>Acquisition's, Domination's and Escalation's objectives, their chains from the level's script calls [data].</summary>
    private void Chains(string gameType, IReadOnlyList<ObjectiveRun> runs, string? level, IReadOnlyList<VehicleRun> vehicles)
    {
        Entry Add(ObjectiveRun run, params ObjectiveRun?[] requires)
        {
            Entry e = new(run, run.Info.Index) { Requires = [.. requires.Where(r => r is not null).Select(r => (int)r!.Info.Index)] };
            Entries.Add(e);
            return e;
        }
        bool Placed(ObjectiveRun? run) => run?.Info.Position is { Length: >= 3 };
        switch (gameType)
        {
            case Plugin.Medius.Extensions.Mag.MagGameTypes.Domination:
                // ObjectiveControl(a1, a2, a3, b1, b2, b3, demo1, demo2): the towers a1, b1 open the cooling towers a2, b2,
                // which open the stations a3, b3; each step locks the one before (gametype_256_subprimary.lua) [data].
                foreach (ObjectiveRun?[] c in ControlCalls(level, runs, "gametype_256_subprimary.lua"))
                {
                    if (c.Length < 6 || c.Take(6).Any(r => !Placed(r)))
                        continue;
                    foreach ((ObjectiveRun one, ObjectiveRun two, ObjectiveRun three, ObjectiveRun other1, ObjectiveRun other2) in
                        new[] { (c[0]!, c[1]!, c[2]!, c[3]!, c[4]!), (c[3]!, c[4]!, c[5]!, c[0]!, c[1]!) })
                    {
                        Add(one);
                        Add(two, one, other1);
                        Add(three, two, other2);
                    }
                }
                break;
            case Plugin.Medius.Extensions.Mag.MagGameTypes.Acquisition:
                // ObjectiveControl(1a_spawn, 1a_arrival, 1b_spawn, 1b_arrival, 2a_spawn, ...): each transport's hack opens its
                // arrival; a route's b transport opens once its a has arrived (gametype_128.lua) [data].
                foreach (ObjectiveRun?[] c in ControlCalls(level, runs, "gametype_128.lua"))
                {
                    for (int route = 0; route + 3 < Math.Min(c.Length, 8); route += 4)
                    {
                        ObjectiveRun? before = null;
                        for (int leg = route; leg <= route + 2; leg += 2)
                        {
                            if (!Placed(c[leg]) || !Placed(c[leg + 1]))
                                continue;
                            Add(c[leg]!, before);
                            Entry arrival = Add(c[leg + 1]!, c[leg]);
                            int vehicle = -1;
                            for (int i = 0; i < vehicles.Count; i++)
                                if (vehicles[i].SpawnPoint == c[leg + 1]!.Info.VehicleSpawnPoint)
                                    vehicle = i;
                            arrival.Carry = vehicle;
                            before = c[leg + 1];
                        }
                    }
                }
                break;
            case Plugin.Medius.Extensions.Mag.MagGameTypes.Escalation:
                // ObjectiveControl(a, b, c, d, hold): A, B, C anyone's to take; D opens for a team holding two, and is
                // shut (Locked) otherwise (gametype_96_escalation.lua) [data]. D's opening is the server's, so the
                // brain is told no requires for it, only its lock and owner.
                foreach (ObjectiveRun?[] c in ControlCalls(level, runs, "gametype_96_escalation.lua"))
                {
                    if (c.Length < 4 || c.Take(4).Any(r => !Placed(r)))
                        continue;
                    for (int i = 0; i < 4; i++)
                        Add(c[i]!).ThreeWay = true;
                }
                break;
        }
    }

    /// <summary>Whether there is anything for the brain to play (objectives to work, or structures to repair).</summary>
    public bool Any => Entries.Count > 0 || Repairs.Count > 0;

    public ObjectivesMessage Message()
    {
        ObjectivesMessage message = new();
        List<int> uplinks = [.. Entries.Where(e => e.Run.Info.Category == "PrimarySub").Select(e => e.Index)];
        foreach (Entry e in Entries)
        {
            Vector3 at = BotMath.ToBrain(Position(e.Run));
            message.Objectives.Add(new BotBrain.Protocol.ObjectiveInfo
            {
                Id = e.Index,
                // An Acquisition arrival: bring the transport here (2026-12-02); its reach is the trigger's [guess: the box as a circle, as the server's].
                Primitive = e.Carry >= 0 ? "carry" : "interact",
                AttachedEntity = e.Carry >= 0 ? BotTurret.VehicleIdBase + (uint)e.Carry : 0,
                X = at.X,
                Y = at.Y,
                Z = at.Z,
                Radius = e.Carry >= 0 && e.Run.Info.ArrivalRadius is { } arrival ? arrival : Reach,
                OwnerTeam = e.Owner,
                Progress = e.Progress,
                Locked = e.Locked,
                Requires = e.Requires is { } requires ? [.. requires] : e.Run.Info.Category == "Primary" ? uplinks : [],
                Squads = e.Squads is { } squads ? [.. squads] : null,
            });
            e.SentOwner = e.Owner;
            e.SentProgress = e.Progress;
            e.SentLocked = e.Locked;
        }
        foreach (Entry e in Repairs)
        {
            Vector3 at = BotMath.ToBrain(Position(e.Run));
            message.Objectives.Add(new BotBrain.Protocol.ObjectiveInfo
            {
                Id = e.Index, Primitive = "interact", Tool = "repair", X = at.X, Y = at.Y, Z = at.Z, Radius = StructureReach(e.Run.Info.SubType),
                OwnerTeam = e.Owner, Progress = e.Progress, Value = StructureValue(e.Run.Info.SubType),
                Squads = e.Squads is { } squads ? [.. squads] : null,
            });
            e.SentOwner = e.Owner;
            e.SentProgress = e.Progress;
        }
        return message;
    }

    /// <summary>
    /// Where a side's structures stand with the other side's charge running on
    /// them (MAG space), as last read (<see cref="Read"/>: an armed structure is
    /// reported as the other side's, whole).
    /// </summary>
    public IEnumerable<Vector3> ArmedOf(int team)
    {
        foreach (Entry e in Repairs)
            if (e.Run.Team == team && e.Owner != team && e.Owner != 255 && e.Progress >= 1f)
                yield return Position(e.Run);
    }

    internal static Vector3 Position(ObjectiveRun run) => new(run.Info.Position![0], run.Info.Position[1], run.Info.Position[2]);

    /// <summary>Reads every objective's state; an event for each whose owner changed, or whose progress moved by a twentieth or settled.</summary>
    public void Poll(uint now, List<EventRecord> events)
    {
        foreach (Entry e in Entries.Concat(Repairs))
        {
            Read(e, now);
            bool settledChange = (e.Progress >= 1f) != (e.SentProgress >= 1f);
            if (e.Owner == e.SentOwner && !settledChange && e.Locked == e.SentLocked && MathF.Abs(e.Progress - e.SentProgress) < 0.05f)
                continue;
            e.SentOwner = e.Owner;
            e.SentProgress = e.Progress;
            e.SentLocked = e.Locked;
            events.Add(new EventRecord
            {
                Kind = EventKind.Objective,
                A = (uint)e.Index,
                B = (uint)e.Owner,
                C = (uint)(e.Locked ? ObjectiveFlags.Locked : ObjectiveFlags.None),
                Value = e.Progress,
            });
        }
    }

    private void Read(Entry e, uint now)
    {
        ObjectiveRun run = e.Run;
        byte state;
        uint since;
        lock (run)
            (state, since) = (run.State, run.ChangedAt);
        if (e.Repairable)
        {
            // A structure: its team's; whole unless destroyed (Completed) or being repaired, then the repair's progress.
            // While another side's charge runs on it (Activated, and Deactivating while its own side pulls it) it is
            // that side's, whole (2026-12-01, ATTACH-PROTOCOL 6.3): the brain's saboteurs see their charge set and
            // its owners see it armed. Two teams only (Interdiction, Acquisition, Domination).
            string state0 = _states.NameOf(state);
            float progress;
            lock (run)
                progress = run.RepairProgress;
            e.Owner = run.Team == ObjectiveRun.NoTeam ? 255 : run.Team;
            e.Progress = state0 is "Completed" or "Repairing" ? Math.Clamp(progress, 0f, 0.999f) : 1f;
            if (state0 is "Activated" or "Deactivating" && run.Team is 0 or 1)
                e.Owner = 1 - run.Team;
            return;
        }
        int defenders = run.Info.OwnerTeam ?? 1;
        int attackers = 1 - defenders; // Sabotage and Interdiction are two PMCs
        string name = _states.NameOf(state);
        if (e.ThreeWay)
        {
            ReadThreeWay(e, run, name, now, since);
            return;
        }
        if (e.Neutral)
        {
            // Interdiction (gametype_128_int.lua): Completed is team 0's, Deactivated team 1's [data].
            // Team 0 takes a post by activating (Activating, Activated, Completed), team 1 by
            // deactivating (Retaking, Retaken, Deactivated) [C, HANDOFF-GAME-MODES]. A hack in
            // progress (Activating, Retaking) leaves it with whoever held it, nobody at the start.
            switch (name)
            {
                case "Neutral":
                    (e.Owner, e.Progress) = (255, 1f);
                    break;
                case "Activating":
                case "Retaking":
                    (e.Owner, e.Progress) = (e.SettledOwner, 1f);
                    return;
                case "Activated":
                case "Deactivating":
                    (e.Owner, e.Progress) = (attackers, HoldShare(run, now, since));
                    return;
                case "Retaken":
                case "CancelRetaken":
                    (e.Owner, e.Progress) = (defenders, HoldShare(run, now, since));
                    return;
                case "Completed":
                    (e.Owner, e.Progress) = (attackers, 1f);
                    break;
                default:
                    (e.Owner, e.Progress) = (defenders, 1f);
                    break;
            }
            e.SettledOwner = e.Owner;
            return;
        }
        e.Locked = name == "Locked";
        float hold = run.Info.TimeTo("complete") is { } ms && ms > 0 ? Math.Clamp(unchecked((int)(now - since)) / (float)ms, 0f, 0.99f) : 0.5f;
        switch (name)
        {
            case "Activated":
            case "Deactivating":
                (e.Owner, e.Progress) = (attackers, hold);
                break;
            case "Completed":
            case "Retaking":
                (e.Owner, e.Progress) = (attackers, 1f);
                break;
            case "Retaken":
            case "CancelRetaken":
                (e.Owner, e.Progress) = (defenders, hold);
                break;
            case "Locked":
                // Keeps whoever had it.
                if (e.SentOwner < 0)
                    e.Owner = defenders;
                e.Progress = 1f;
                break;
            default:
                (e.Owner, e.Progress) = (defenders, 1f);
                break;
        }
    }

    /// <summary>
    /// Escalation (three teams): the owner is the objective's own team (255
    /// for nobody's, as the server keeps it), settled, except while a claim's
    /// hold runs (Activated, Retaken: the claimer's, with the hold's share;
    /// Deactivating, CancelRetaken keep that claimer while it is undone). A
    /// step being worked leaves it with whoever held it. Locked: whoever holds
    /// it, flagged (A, B, C once D opens; D while it is shut).
    /// </summary>
    private void ReadThreeWay(Entry e, ObjectiveRun run, string name, uint now, uint since)
    {
        byte team;
        ushort actor;
        lock (run)
            (team, actor) = (run.Team, run.Actor);
        int owner = team == ObjectiveRun.NoTeam ? 255 : team;
        e.Locked = name == "Locked";
        switch (name)
        {
            case "Activated":
            case "Retaken":
                e.ClaimTeam = _teamOf(actor) ?? e.ClaimTeam;
                (e.Owner, e.Progress) = (e.ClaimTeam, HoldShare(run, now, since));
                return;
            case "Deactivating":
            case "CancelRetaken":
                (e.Owner, e.Progress) = (e.ClaimTeam, HoldShare(run, now, since));
                return;
            case "Activating":
            case "Retaking":
                (e.Owner, e.Progress) = (e.SettledOwner, 1f);
                return;
            default:
                (e.Owner, e.Progress) = (name == "Neutral" ? 255 : owner, 1f);
                e.SettledOwner = e.Owner;
                return;
        }
    }

    /// <summary>How far a claim's hold has run, 0 to 0.99 (0.5 when the level gives no time).</summary>
    private static float HoldShare(ObjectiveRun run, uint now, uint since) =>
        run.Info.TimeTo("complete") is { } ms && ms > 0 ? Math.Clamp(unchecked((int)(now - since)) / (float)ms, 0f, 0.99f) : 0.5f;

    /// <summary>The objective a bot standing at <paramref name="feet"/> (MAG space) could work, nearest first; with <paramref name="repairs"/>, the structure it could repair.</summary>
    public Entry? Near(Vector3 feet, bool repairs = false)
    {
        Entry? best = null;
        float bestDistance = float.PositiveInfinity;
        foreach (Entry e in repairs ? Repairs : Entries)
        {
            if (e.Carry >= 0)
                continue; // an arrival is won by driving into it, not worked
            Vector3 at = Position(e.Run);
            float reach = repairs ? StructureReach(e.Run.Info.SubType) : Reach;
            float flat = MathF.Sqrt((at.X - feet.X) * (at.X - feet.X) + (at.Z - feet.Z) * (at.Z - feet.Z));
            if (flat <= reach && flat < bestDistance && MathF.Abs(at.Y - feet.Y) <= ReachUp)
            {
                bestDistance = flat;
                best = e;
            }
        }
        return best;
    }
}
