using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// The client's objective states (kObjectiveState, the u8 that starts
/// NetFieldStateActor) by name, per build, from its mage_g.elf by
/// <c>tools/re/objectivestates.py</c> (<c>Data/&lt;build&gt;/mag-objective-states.json</c>;
/// 2.12 adds Neutral).
/// </summary>
public sealed class ObjectiveStates
{
    [JsonPropertyName("states")]
    public Dictionary<string, int> States { get; init; } = [];

    /// <summary>The value of the state <paramref name="name"/> (without the kObjectiveState prefix).</summary>
    public byte IdOf(string name) => States.TryGetValue(name, out int id) && id >= 0
        ? (byte)id : throw new KeyNotFoundException($"no kObjectiveState{name} in this build");

    /// <summary>The state's name, for logs; the number if this build has no such state.</summary>
    public string NameOf(int id) => States.FirstOrDefault(s => s.Value == id).Key ?? id.ToString();

    public byte Inactive => IdOf("Inactive");
    public byte Deactivated => IdOf("Deactivated");
    public byte Activating => IdOf("Activating");
    public byte Activated => IdOf("Activated");
    public byte Deactivating => IdOf("Deactivating");
    public byte Completed => IdOf("Completed");

    /// <summary>
    /// Whether the objective is down: blown, or being repaired from that. A
    /// structure stays wrecked until the repair is finished.
    /// </summary>
    public bool IsDown(byte state) => state == Completed || (States.TryGetValue("Repairing", out int repairing) && state == repairing);

    /// <summary>
    /// Whether an objective's forward spawn is usable in a state, or null if
    /// the state leaves it as it was (Locked keeps how the objective ended).
    /// The level says whose it is: a point that starts usable is the
    /// structure's own, as a bunker's, and is lost with it; one that starts
    /// closed is what bringing it down opens, as the attackers' drop zones
    /// behind an AA battery. All the levels' 200 links are one or the other,
    /// the first on the objective's owner's team and the second on the
    /// other's [data]. The wiki agrees (Forward Spawn Point): a bunker
    /// "remains wrecked until or if it gets repaired", and a repaired AAA
    /// closes the drop zones.
    /// </summary>
    public bool? ForwardSpawnUsable(byte state, bool startsUsable) =>
        States.TryGetValue("Locked", out int locked) && state == locked ? null : IsDown(state) != startsUsable;
}

/// <summary>One objective of a level, as <c>tools/re/objectivetable.py</c> writes it.</summary>
public sealed class ObjectiveInfo
{
    /// <summary>The objective's net object index (its index among the level's objectives).</summary>
    [JsonPropertyName("index")] public ushort Index { get; init; }
    /// <summary>The objective's name hash in the level (what script parameters name it by).</summary>
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("class")] public string? Class { get; init; }
    [JsonPropertyName("ownerTeam")] public int? OwnerTeam { get; init; }
    [JsonPropertyName("active")] public bool? Active { get; init; }
    /// <summary>The kObjectiveState it starts in (Deactivated, Inactive, Completed, Locked).</summary>
    [JsonPropertyName("initialState")] public string? InitialState { get; init; }
    [JsonPropertyName("canDeactivate")] public bool? CanDeactivate { get; init; }

    /// <summary>
    /// OwnOnActivation: it belongs to whoever captures it (Escalation's A, B
    /// and C). It starts with no owner and, once Completed, settles into
    /// Deactivated a second later under its new owner (0x6c1438, 0x6c5904,
    /// 0x6c46c8) [C].
    /// </summary>
    [JsonPropertyName("ownOnActivation")] public bool? OwnOnActivation { get; init; }

    /// <summary>An Arrival's VehicleSpawnPoint: only the vehicle of this point completes it (2.12 0x6b14d8, vehicle +0x13e8) [C].</summary>
    [JsonPropertyName("vehicleSpawnPoint")] public ushort? VehicleSpawnPoint { get; init; }

    /// <summary>An Arrival's reach on the ground, from its trigger volume [guess: the box is taken as a circle].</summary>
    [JsonPropertyName("arrivalRadius")] public float? ArrivalRadius { get; init; }
    /// <summary>CanRepair: whether its owners may repair it once destroyed (DemolitionStructural).</summary>
    [JsonPropertyName("canRepair")] public bool? CanRepair { get; init; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    /// <summary>ObjectiveCategory without its prefix: Primary, PrimarySub, SecondaryStrategic, SecondaryTactical, Tertiary.</summary>
    [JsonPropertyName("categoryName")] public string? Category { get; init; }
    /// <summary>ObjectiveSubType without its prefix: DefensiveEmplacement, Bridge, Fortification, Gate, Mortar, SensorNetwork, AntiAircraft, MotorPool, Generic, ...</summary>
    [JsonPropertyName("subTypeName")] public string? SubType { get; init; }
    /// <summary>Milliseconds per step: activate, complete, deactivate, repair (each class's own timers, see the generator).</summary>
    [JsonPropertyName("timings")] public Dictionary<string, int> Timings { get; init; } = [];
    /// <summary>The level script object (<see cref="LevelScriptTable"/>) to run as it enters each state, by state name (its &lt;State&gt;Script properties).</summary>
    [JsonPropertyName("scripts")] public Dictionary<string, string> Scripts { get; init; } = [];
    /// <summary>
    /// What it's worth to its owners, by step: "activation" (its
    /// ActivationScoreValue, taken from the owning team when it's completed)
    /// and "deactivation" (DeactivationScoreValue, given back when it's
    /// repaired); SimObjective::HandleScoring, 1.00 0x8100b0 [C].
    /// </summary>
    [JsonPropertyName("score")] public Dictionary<string, int> Score { get; init; } = [];

    /// <summary>The client spawn index of its forward spawn point (its ForwardSpawnPoint property), usable while it stands completed.</summary>
    [JsonPropertyName("forwardSpawnPoint")] public ushort? ForwardSpawnPoint { get; init; }

    /// <summary>By state name, the sequence entering it plays (<see cref="ObjectiveFields.Sequence"/>), -2 to leave the current one.</summary>
    [JsonPropertyName("sequences")] public Dictionary<string, int> Sequences { get; init; } = [];

    /// <summary>x, y, z in the level.</summary>
    [JsonPropertyName("position")] public float[]? Position { get; init; }

    /// <summary>The explosion of a demolition target; null for anything else.</summary>
    [JsonPropertyName("blast")] public ObjectiveBlast? Blast { get; init; }

    public uint? TimeTo(string step) => Timings.TryGetValue(step, out int ms) ? (uint)ms : null;

    /// <summary>The points its owners lose when it's completed.</summary>
    public int CompletionCost => Score.GetValueOrDefault("activation");

    /// <summary>The points its owners get back when it's repaired.</summary>
    public int RepairRefund => Score.GetValueOrDefault("deactivation");

    public override string ToString() => $"{DisplayName ?? Name} (objective {Index}, {Class})";
}

/// <summary>Every level's objectives, embedded as <c>Data/mag-objectives.json</c> (from the disc's level files).</summary>
public static class ObjectiveTable
{
    private const string ResourceName = "Plugin.MagGameServer.Data.mag-objectives.json";

    private static readonly Lazy<Dictionary<string, List<ObjectiveInfo>>> Generated = new(() =>
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
        return stream is null ? [] : JsonSerializer.Deserialize<Dictionary<string, List<ObjectiveInfo>>>(stream) ?? [];
    });

    /// <summary>The level's objectives in net index order; empty for a level without any.</summary>
    public static IReadOnlyList<ObjectiveInfo> For(string? level) =>
        level is not null && Generated.Value.TryGetValue(level, out List<ObjectiveInfo>? objectives) ? objectives : [];
}

/// <summary>
/// One objective while a game runs: its replicated state and the step it is
/// timing. The steps follow the game server's SimObjective state machines
/// (1.00), as a table (<see cref="Steps"/>): a player starts one with
/// NetMessageObjectiveMessage's activate or deactivate, the objective's
/// class says which step that leads to from its state
/// (<see cref="StartTarget"/>), a step ends on its timer (the level's
/// activate, complete or deactivate time) in the next state, and letting go
/// ends a player's step in its release state. Undoing a timed hold
/// (defusing an armed uplink, cancelling a retake) pauses the hold's timer,
/// and letting go resumes it. Which team may start what is checked by the
/// caller.
/// </summary>
public sealed class ObjectiveRun(ObjectiveInfo info, byte state, uint since = 0)
{
    /// <summary>A state's "leave the sequence alone" (the setter's caller and the client both skip it, 0x6a408c, 0x3a5b78) [C].</summary>
    public const int KeepSequence = -2;

    /// <summary>No sequence: what the server's reset sets (0x6ac068) [C].</summary>
    public const int NoSequence = -1;

    /// <summary>The sequence playing (<see cref="ObjectiveFields.Sequence"/>).</summary>
    public int Sequence { get; private set; } = NoSequence;

    /// <summary>When it started (server clock, ms).</summary>
    public uint SequenceAt { get; private set; } = since;

    /// <summary>Starts the sequence a state plays, if it names one: on entering the state, and for the initial state as the game starts.</summary>
    public void EnterSequence(string stateName, uint now)
    {
        if (!Info.Sequences.TryGetValue(stateName, out int sequence) || sequence == KeepSequence || sequence == Sequence)
            return;
        Sequence = sequence;
        SequenceAt = now;
    }

    /// <summary>Starts a sequence by its index, as PlayObjectiveSequence does (2.12 0x6a408c) [C].</summary>
    public void PlaySequence(int index, uint now)
    {
        Sequence = index;
        SequenceAt = now;
    }

    public ObjectiveInfo Info { get; } = info;
    public byte State { get; private set; } = state;
    public ushort Actor { get; private set; } = ObjectiveState.NoActor;
    /// <summary>When the state last changed (server clock, ms); the game's start for the initial state.</summary>
    public uint ChangedAt { get; private set; } = since;
    public uint? ActivationTime { get; private set; }
    public uint? DeactivationTime { get; private set; }

    /// <summary>When the step being timed ends (server clock, ms); null when nothing is being timed.</summary>
    public uint? StepEndsAt { get; private set; }

    /// <summary>The time a hold had left when undoing it paused it.</summary>
    private uint? _holdLeft;

    /// <summary>The state a worked step started from: a Neutral one goes back to it on letting go (2.12 0x6c13a0 takes the machine's previous state) [C].</summary>
    private byte? _startedFrom;

    /// <summary>
    /// A step: the level time it takes ("activate", "complete",
    /// "deactivate"), the state it ends in, and, for a step a player works,
    /// the state letting go puts it back in.
    /// </summary>
    public sealed record Step(string Timing, string Next, string? ReleasedTo = null)
    {
        public bool Worked => ReleasedTo is not null;
    }

    /// <summary>
    /// The timed states, by name. Activating, Activated and Deactivating are
    /// every class's; Retaking, Retaken and CancelRetaken are
    /// SecureAndHold's retake (1.00): Retaking takes the modified activate
    /// time (0x83e494 → GetModifiedTimeToActivateMS 0x812004) and becomes
    /// Retaken; Retaken holds for the complete time (0x83ea50, the objective's
    /// +0x13c, as Activated 0x841044 does) and becomes Deactivated;
    /// CancelRetaken takes the modified deactivate time (0x8421bc →
    /// 0x811eb0) and becomes Completed again. Letting go
    /// (SimObjectiveSecureAndHold::OnRelease 0x83a884): Activating →
    /// Deactivated, Deactivating → Activated, Retaking → Completed,
    /// CancelRetaken → Retaken. The states' CanTransitionTo agree
    /// (Completed → Retaking/Locked, Retaking → Retaken/Completed, Retaken →
    /// CancelRetaken/Deactivated, CancelRetaken → Completed/Retaken) [C].
    /// </summary>
    public static readonly IReadOnlyDictionary<string, Step> Steps = new Dictionary<string, Step>
    {
        ["Activating"] = new("activate", "Activated", "Deactivated"),
        ["Activated"] = new("complete", "Completed"),
        ["Deactivating"] = new("deactivate", "Deactivated", "Activated"),
        ["Retaking"] = new("activate", "Retaken", "Completed"),
        ["Retaken"] = new("complete", "Deactivated"),
        ["CancelRetaken"] = new("deactivate", "Completed", "Retaken"),
        // a repair has no fixed time (see AdvanceRepair), but its repairer is told when it
        // ends, as Repairing's OnStateExit (1.00 0x82e574) did [C]
        ["Repairing"] = new("repair", "Repaired", "Completed"),
    };

    /// <summary>
    /// What a player's activate or deactivate starts, by objective class and
    /// the state it is in. Every class: activate a Deactivated one, deactivate
    /// an Activated one. A Neutral objective goes either way (2.12: its state
    /// allows only Activating and Retaking, 0x6c19b8). SecureAndHold's own target states (1.00 vtable +0x6c
    /// 0x10923f4: activate → CancelRetaken when Retaken, else Activating; +0x70
    /// 0x1092420: deactivate → Deactivating when Activated, else Retaking,
    /// which only Completed allows) [C]: its owners can win a held uplink
    /// back, and the other side can stop them.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (string From, string To)[]> ActivateStarts = new Dictionary<string, (string, string)[]>
    {
        [""] = [("Deactivated", "Activating")],
        ["ObjectiveSecureAndHold"] = [("Deactivated", "Activating"), ("Neutral", "Activating"), ("Retaken", "CancelRetaken")],
        // DemolitionStructural: activate always targets Activating (1.00 vtable +0x6c 0x265d00), which
        // Deactivated and Repaired allow (CanTransitionTo 0x82da30, 0x82bc64) [C]
        ["ObjectiveDemolitionStructural"] = [("Deactivated", "Activating"), ("Repaired", "Activating")],
    };

    private static readonly IReadOnlyDictionary<string, (string From, string To)[]> DeactivateStarts = new Dictionary<string, (string, string)[]>
    {
        [""] = [("Activated", "Deactivating")],
        ["ObjectiveSecureAndHold"] = [("Activated", "Deactivating"), ("Completed", "Retaking"), ("Neutral", "Retaking")],
    };

    /// <summary>The state an activate (or a deactivate) would start from the current one; null if it starts nothing.</summary>
    public byte? StartTarget(bool activate, ObjectiveStates states)
    {
        IReadOnlyDictionary<string, (string From, string To)[]> starts = activate ? ActivateStarts : DeactivateStarts;
        (string From, string To)[] table = starts.TryGetValue(Info.Class ?? "", out var own) ? own : starts[""];
        string current = states.NameOf(State);
        foreach ((string from, string to) in table)
            if (from == current && states.States.ContainsKey(to))
                return states.IdOf(to);
        return null;
    }

    /// <summary>How far a repair of the destroyed objective has come, 0..1 (kept if the repairers stop).</summary>
    public float RepairProgress => (float)_repairProgress;

    /// <summary>Who worked on the repair that last finished (the Repaired stats go to each of them).</summary>
    public IReadOnlyList<ushort> RepairedBy { get; private set; } = [];
    private double _repairProgress;

    /// <summary>The repairers: when each last repaired (server ms) and how much they count (1 + their kCharModRepairAmount).</summary>
    private readonly Dictionary<ushort, (uint At, float Weight)> _repairers = [];
    private uint _repairedUntil;

    /// <summary>
    /// How long a repairer counts after their last repair: the repair kit is
    /// used every 0.5 s while held (its cooldownTime) and each use sends a
    /// NetMessageRepair [C: item data; the window is a guess].
    /// </summary>
    public const uint RepairWindowMs = 1000;

    /// <summary>
    /// A repair of a destroyed (Completed) objective by <paramref name="actor"/>,
    /// who counts <paramref name="weight"/> (1, more with Improved Repairing):
    /// the first starts Repairing (Completed allows only Repairing and
    /// Inactive, 1.00 0x82bfa4; SimObjectiveDemolitionStructuralStateCompleted::Update
    /// "repair of objective %d started", 0x82cac8) [C]. True when that changed
    /// the state; false for a repair that only keeps it going, or none.
    /// </summary>
    public bool Repair(ObjectiveStates states, ushort actor, uint now, float weight = 1)
    {
        if (!states.States.TryGetValue("Repairing", out int repairing) || Info.TimeTo("repair") is null)
            return false;
        if (State == states.Completed)
        {
            Set((byte)repairing, actor, now, states);
            Integrity = (byte)(_repairProgress * Intact);
            _repairers.Clear();
            _repairers[actor] = (now, weight);
            _repairedUntil = now;
            return true;
        }
        if (State == repairing)
            _repairers[actor] = (now, weight);
        return false;
    }

    /// <summary>What a repair step did: whether the state or the integrity changed, and the points (of 100) each repairer restored.</summary>
    public readonly record struct RepairStep(bool State, bool Integrity, IReadOnlyDictionary<ushort, float> Points);

    /// <summary>
    /// A repair's progress up to <paramref name="now"/>. The repairers still
    /// at it add up (each 1, more with Improved Repairing): one alone takes the
    /// level's TimeToRepairMs (per objective: roadblocks 30 s, bunkers 40 s, AA
    /// batteries 60 s), two half that ("repairing stacks", wiki Repair Kit),
    /// never under MinTimeToRepairMs [guess on the scale: retail summed each
    /// repairer's repair amount once a second, SimObjective::UpdateRepairInstances
    /// 1.00 0x806d1c]. The points restored (of the integrity's 100) are shared
    /// among the repairers by weight. Done, it is Repaired (6); with nobody
    /// left repairing it is destroyed again (Repairing → Completed, 0x82be00),
    /// its progress kept.
    /// </summary>
    public RepairStep AdvanceRepair(ObjectiveStates states, uint now)
    {
        Dictionary<ushort, float> points = [];
        if (!states.States.TryGetValue("Repairing", out int repairing) || State != repairing)
            return new(false, false, points);
        uint elapsed = now - _repairedUntil;
        _repairedUntil = now;
        List<(ushort Actor, float Weight)> working = [.. _repairers.Where(r => now - r.Value.At <= RepairWindowMs).Select(r => (r.Key, r.Value.Weight))];
        float total = working.Sum(r => r.Weight);
        if (total <= 0)
        {
            Set(states.Completed, ObjectiveState.NoActor, now, states);
            _repairers.Clear();
            return new(true, true, points);
        }
        double alone = Info.TimeTo("repair") ?? 1, fastest = Info.TimeTo("minRepair") ?? 0;
        double rate = Math.Min(total / alone, fastest > 0 ? 1 / fastest : double.MaxValue);
        double before = _repairProgress;
        // a millionth's slack so that equal steps adding up to the whole finish on time
        _repairProgress = Math.Min(1, _repairProgress + rate * elapsed);
        if (_repairProgress > 1 - 1e-6)
            _repairProgress = 1;
        foreach ((ushort actor, float weight) in working)
            points[actor] = (float)((_repairProgress - before) * Intact * weight / total);
        if (_repairProgress >= 1)
        {
            Set((byte)states.IdOf("Repaired"), Actor, now, states);
            _repairProgress = 0;
            RepairedBy = [.. _repairers.Keys];
            _repairers.Clear();
            return new(true, true, points);
        }
        byte integrity = (byte)(_repairProgress * Intact + 1e-6);
        bool changed = integrity / 10 != Integrity / 10;
        Integrity = integrity;
        return new(false, changed, points);
    }

    /// <summary>The step <paramref name="state"/> is, if it is timed.</summary>
    public static Step? StepOf(byte state, ObjectiveStates states) =>
        Steps.TryGetValue(states.NameOf(state), out Step? step) ? step : null;

    /// <summary>Whether play has changed it from the level's initial state.</summary>
    public bool Touched { get; private set; }

    /// <summary>No team: Mission_SetObjectiveOwnerTeam with a negative team, and what the game's server keeps (2.12 0x683e90) [C].</summary>
    public const byte NoTeam = 0xff;

    /// <summary>How long a captured objective stays Completed before it settles under its new owner (2.12 0x6c5904 stores now + 1000) [C].</summary>
    public const uint SettleMs = 1000;

    /// <summary>
    /// The team the objective belongs to: the level's OwnerTeam (the side
    /// that defends it), or the client's default; <see cref="NoTeam"/> while
    /// nobody owns an <see cref="ObjectiveInfo.OwnOnActivation"/> one.
    /// </summary>
    public byte Team { get; set; } = info.OwnOnActivation == true ? NoTeam : (byte)(info.OwnerTeam ?? ObjectiveState.DefaultTeam);

    /// <summary>
    /// The team a level script has reserved it for (+0x42, the other byte of
    /// the net state; 2.12 setter 0x683d64): Escalation's D, for the team
    /// that took two of A, B and C [C].
    /// </summary>
    public byte ControlTeam { get; set; } = NoTeam;

    public ObjectiveState Net => new(State, ChangedAt, Actor, Team, ControlTeam);

    /// <summary>
    /// Whether <paramref name="team"/> may work it (2.12 0x6c0c34, and
    /// 0x3b0754 when no team has control) [C]: anyone on a Neutral one with
    /// no owner; a team that isn't the owner, or if someone is at it for
    /// another team, only that team; with a control team set and no owner,
    /// only the control team.
    /// </summary>
    public bool MayWork(int team, int? workingTeam, ObjectiveStates states)
    {
        if (ControlTeam != NoTeam)
            return Team != NoTeam ? Team != team : ControlTeam == team;
        if (Team == NoTeam && states.States.TryGetValue("Neutral", out int neutral) && State == neutral)
            return true;
        return workingTeam is { } working && working != Team ? working == team : Team != team;
    }

    /// <summary>
    /// The team a capture by <paramref name="actorTeam"/> gives it to (2.12
    /// 0x6c2180) [C]: theirs, unless a control team is set and they aren't
    /// the team it allows, when nobody gets it.
    /// </summary>
    public byte CapturingTeam(int? actorTeam)
    {
        if (actorTeam is not { } team)
            return NoTeam;
        if (ControlTeam == NoTeam)
            return (byte)team;
        int allowed = Team == NoTeam ? ControlTeam : Team;
        return team == allowed ? (byte)allowed : NoTeam;
    }

    /// <summary>The state and actor before the last change: whose step just ended.</summary>
    public (byte State, ushort Actor) Previous { get; private set; } = (state, ObjectiveState.NoActor);

    /// <summary>How intact it is (<see cref="ObjectiveFields.Integrity"/>): 0 once Completed, else 100, as the client's state setters keep it.</summary>
    public byte Integrity { get; private set; } = 100;

    /// <summary>The repaired flag (<see cref="ObjectiveFields.Repaired"/>): set on Repaired, cleared on Completed; unknown until then.</summary>
    public bool? Repaired { get; private set; }

    /// <summary>The integrity value the setters use for an intact objective (1.00 0x43f6dc etc.).</summary>
    public const byte Intact = 100;

    public void Set(byte state, ushort actor, uint now, ObjectiveStates? states = null)
    {
        Previous = (State, Actor);
        if (state != State)
            ChangedAt = now;
        Touched = true;
        State = state;
        Actor = actor;
        if (states is null)
            return;
        EnterSequence(states.NameOf(state), now);
        if (state == states.Completed)
            (Integrity, Repaired) = (0, false);
        else
        {
            Integrity = Intact;
            if (states.States.TryGetValue("Repaired", out int repaired) && state == repaired)
                Repaired = true;
        }
    }

    /// <summary>
    /// A player's activate (<paramref name="activate"/>) or deactivate: starts
    /// the step <see cref="StartTarget"/> names, timed by its level time
    /// (the activation or deactivation time is now). Undoing a timed hold
    /// pauses it. False when it starts nothing from here.
    /// </summary>
    public bool Start(bool activate, ObjectiveStates states, ushort actor, uint now, float timeScale = 1f)
    {
        if (StartTarget(activate, states) is not { } target)
            return false;
        _holdLeft = StepOf(State, states) is { Worked: false }
            ? StepEndsAt is { } end && (int)(end - now) > 0 ? end - now : 0
            : null;
        _startedFrom = State;
        Set(target, actor, now, states);
        Step step = StepOf(target, states)!;
        if (step.Timing == "activate")
            ActivationTime = now;
        else if (step.Timing == "deactivate")
            DeactivationTime = now;
        uint time = Info.TimeTo(step.Timing) ?? 0;
        // A worked step (arming, pulling a charge) goes faster for an actor with Cut the Blue Wire (kCharModDemolitionTime).
        if (step.Timing is "activate" or "deactivate" && timeScale is > 0f and < 1f)
            time = (uint)(time * timeScale);
        StepEndsAt = now + time;
        return true;
    }

    /// <summary>The player working it let go: the step falls back to its release state, a paused hold resuming where it was; false if no one was working it.</summary>
    public bool Abandon(ObjectiveStates states, uint now)
    {
        if (StepOf(State, states) is not { ReleasedTo: { } back })
            return false;
        byte to = states.States.TryGetValue("Neutral", out int neutral) && _startedFrom == neutral ? (byte)neutral : states.IdOf(back);
        Set(to, ObjectiveState.NoActor, now, states);
        StepEndsAt = StepOf(to, states) is { Worked: false } hold ? now + (_holdLeft ?? Info.TimeTo(hold.Timing) ?? 0) : null;
        _holdLeft = null;
        return true;
    }

    /// <summary>Completes it for <paramref name="actor"/>, as an Arrival is when its vehicle comes in (2.12 0x6ad5e0); false if it wasn't waiting.</summary>
    public bool Arrive(ObjectiveStates states, ushort actor, uint now)
    {
        if (State != states.Deactivated)
            return false;
        Set(states.Completed, actor, now, states);
        StepEndsAt = null;
        return true;
    }

    /// <summary>
    /// Puts it straight into <paramref name="state"/> with no actor and nothing
    /// timed, as a level script does (Mission_SetObjectiveState); false when
    /// it was already there.
    /// </summary>
    public bool ForceState(byte state, uint now, ObjectiveStates? states = null)
    {
        if (state == State)
            return false;
        Set(state, ObjectiveState.NoActor, now, states);
        StepEndsAt = null;
        _holdLeft = null;
        return true;
    }

    /// <summary>
    /// Ends the timed step if it is due, in its next state (a hold starts its
    /// own timer); true when the state changed. <paramref name="teamOf"/>
    /// gives a character's team. As SecureAndHold's states do [C, 2.12]:
    /// Deactivating ends in Deactivated only for the owners; anyone else at it
    /// takes the capture over, back in Activated (0x6c22e0).
    /// </summary>
    public bool Advance(ObjectiveStates states, uint now, Func<ushort, int?>? teamOf = null)
    {
        if (StepEndsAt is not { } end || (int)(now - end) < 0)
            return false;
        if (State == states.Completed && Info.OwnOnActivation == true)
        {
            EnterTimed(states.Deactivated, states, now, teamOf);
            return true;
        }
        if (StepOf(State, states) is not { } step)
        {
            StepEndsAt = null;
            return false;
        }
        byte next = states.IdOf(step.Next);
        if (State == states.Deactivating && Info.Class == "ObjectiveSecureAndHold" && teamOf?.Invoke(Actor) is { } team && team != Team)
            next = states.Activated;
        // the one who worked it stays the actor, as the state setters take
        // the actor from their caller (1.00 0x441080) [C]
        EnterTimed(next, states, now, teamOf);
        _holdLeft = null;
        return true;
    }

    /// <summary>
    /// A step's next state, with what entering it does to the owner (2.12): a
    /// captured <see cref="ObjectiveInfo.OwnOnActivation"/> objective goes to
    /// the capturer and settles a moment later (0x6c5904, 0x6c46c8), and one
    /// that reaches Deactivated with no owner goes to whoever got it there
    /// (0x6c2da8) [C].
    /// </summary>
    private void EnterTimed(byte next, ObjectiveStates states, uint now, Func<ushort, int?>? teamOf)
    {
        Set(next, Actor, now, states);
        StepEndsAt = StepOf(next, states) is { Worked: false } hold && Info.TimeTo(hold.Timing) is { } time ? now + time : null;
        if (next == states.Completed && Info.OwnOnActivation == true)
        {
            Team = CapturingTeam(teamOf?.Invoke(Actor));
            StepEndsAt = now + SettleMs;
        }
        else if (next == states.Deactivated && Team == NoTeam && Actor != ObjectiveState.NoActor)
            Team = CapturingTeam(teamOf?.Invoke(Actor));
    }
}

/// <summary>A demolition target's explosion: DamageValue, full at the centre, half at <paramref name="HalfRadius"/>, none at <paramref name="FullRadius"/>.</summary>
public sealed record ObjectiveBlast(
    [property: JsonPropertyName("damage")] float Damage,
    [property: JsonPropertyName("fullRadius")] float FullRadius,
    [property: JsonPropertyName("halfRadius")] float HalfRadius);
