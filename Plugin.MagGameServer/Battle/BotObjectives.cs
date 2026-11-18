using System.Numerics;
using BotBrain.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// A game's objectives as the brain sees them: BotBrain's <c>interact</c>
/// primitive (its World.Objectives.cs), with an owner and a progress.
/// <para>Only Sabotage so far: its uplinks (category PrimarySub) and the
/// data center (Primary, which the level's script opens once the attackers
/// hold both uplinks, so it <c>requires</c> them). The other modes'
/// objectives (Acquisition's, Domination's chains, Escalation's three-way
/// ones) are not described to the brain until each is looked at.</para>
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
    }

    private readonly ObjectiveStates _states;
    public readonly List<Entry> Entries = [];

    public BotObjectives(string gameType, IReadOnlyList<ObjectiveRun> runs, ObjectiveStates states)
    {
        _states = states;
        if (gameType != Plugin.Medius.Extensions.Mag.MagGameTypes.Sabotage)
            return;
        foreach (ObjectiveRun run in runs)
        {
            if (run.Info is { Category: "PrimarySub" or "Primary", DisplayName: not null, Position.Length: >= 3 })
                Entries.Add(new Entry(run, run.Info.Index));
        }
        foreach (Entry e in Entries)
            Read(e, 0);
    }

    /// <summary>Whether there is anything for the brain to play.</summary>
    public bool Any => Entries.Count > 0;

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
                Primitive = "interact",
                X = at.X,
                Y = at.Y,
                Z = at.Z,
                Radius = Reach,
                OwnerTeam = e.Owner,
                Progress = e.Progress,
                Locked = e.Locked,
                Requires = e.Run.Info.Category == "Primary" ? uplinks : [],
            });
            e.SentOwner = e.Owner;
            e.SentProgress = e.Progress;
            e.SentLocked = e.Locked;
        }
        return message;
    }

    private static Vector3 Position(ObjectiveRun run) => new(run.Info.Position![0], run.Info.Position[1], run.Info.Position[2]);

    /// <summary>Reads every objective's state; an event for each whose owner changed, or whose progress moved by a twentieth or settled.</summary>
    public void Poll(uint now, List<EventRecord> events)
    {
        foreach (Entry e in Entries)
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
        int defenders = run.Info.OwnerTeam ?? 1;
        int attackers = 1 - defenders; // Sabotage is two PMCs
        string name = _states.NameOf(state);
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

    /// <summary>The objective a bot standing at <paramref name="feet"/> (MAG space) could work, nearest first.</summary>
    public Entry? Near(Vector3 feet)
    {
        Entry? best = null;
        float bestDistance = Reach;
        foreach (Entry e in Entries)
        {
            Vector3 at = Position(e.Run);
            float flat = MathF.Sqrt((at.X - feet.X) * (at.X - feet.X) + (at.Z - feet.Z) * (at.Z - feet.Z));
            if (flat <= bestDistance && MathF.Abs(at.Y - feet.Y) <= ReachUp)
            {
                bestDistance = flat;
                best = e;
            }
        }
        return best;
    }
}
