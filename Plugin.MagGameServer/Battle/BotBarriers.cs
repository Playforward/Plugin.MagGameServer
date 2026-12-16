using System.Numerics;
using BotBrain.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Tracks MAG's destructible barriers (<c>Gate</c>, <c>Fortification</c> roadblocks,
/// <c>Bridge</c>) and wrecked moving vehicles as runtime <see cref="NavBarriersMessage"/>
/// updates for BotBrain (WO-2026-12-14 Part A).
/// </summary>
internal sealed class BotBarriers
{
    private sealed class TrackedBarrier(BotObjectives.Entry entry, BarrierSpec spec, bool invertDown, bool initiallyBlocked)
    {
        public readonly BotObjectives.Entry Entry = entry;
        public readonly BarrierSpec Spec = spec;
        public readonly bool InvertDown = invertDown;
        public bool LastSentBlocked = initiallyBlocked;
    }

    private readonly ObjectiveStates _states;
    private readonly List<TrackedBarrier> _barriers = [];
    private List<DynamicObstacleSpec> _lastObstacles = [];

    public BotBarriers(BotObjectives objectives, ObjectiveStates states)
    {
        _states = states;
        foreach (BotObjectives.Entry e in objectives.Repairs)
        {
            string? subType = e.Run.Info.SubType;
            if (subType is not ("Gate" or "Fortification" or "Bridge"))
                continue;
            bool isBridge = subType == "Bridge";
            byte state;
            lock (e.Run)
                state = e.Run.State;
            bool blocked = isBridge ? _states.IsDown(state) : !_states.IsDown(state);
            Vector3 at = BotMath.ToBrain(BotObjectives.Position(e.Run));
            // [guess] Half-extents cover a MAG gate/roadblock/bridge lane width and deck height.
            float hx = isBridge ? 5.5f : 4.0f;
            float hy = isBridge ? 5.5f : 4.0f;
            float hz = 2.5f;
            BarrierSpec spec = new()
            {
                Id = e.Index,
                X = at.X,
                Y = at.Y,
                Z = at.Z,
                HalfX = hx,
                HalfY = hy,
                HalfZ = hz,
                Yaw = 0f,
                InitiallyBlocked = blocked,
                ObjectiveId = e.Index,
            };
            _barriers.Add(new TrackedBarrier(e, spec, isBridge, blocked));
        }
    }

    public int Count => _barriers.Count;

    public List<BarrierSpec>? BuildManifestBarriers() =>
        _barriers.Count > 0 ? [.. _barriers.Select(b => b.Spec)] : null;

    /// <summary>
    /// Polls objective barrier states and wrecked moving vehicles; returns a message only when
    /// something changed (or when <paramref name="forceFull"/> is set on relink).
    /// </summary>
    public NavBarriersMessage? PollChanges(IReadOnlyList<BotGame.VehicleSnapshot> vehicles, bool forceFull = false)
    {
        Dictionary<int, bool>? changedStates = null;
        foreach (TrackedBarrier b in _barriers)
        {
            byte state;
            lock (b.Entry.Run)
                state = b.Entry.Run.State;
            bool blocked = b.InvertDown ? _states.IsDown(state) : !_states.IsDown(state);
            if (forceFull || blocked != b.LastSentBlocked)
            {
                changedStates ??= [];
                changedStates[b.Spec.Id] = blocked;
                b.LastSentBlocked = blocked;
            }
        }

        List<DynamicObstacleSpec> nextObstacles = [];
        foreach (BotGame.VehicleSnapshot v in vehicles)
        {
            if (!v.Destroyed || v.IsStationary || v.Drive is not { } d)
                continue;
            nextObstacles.Add(new DynamicObstacleSpec
            {
                Id = v.EntityId,
                X = v.BrainPosition.X,
                Y = v.BrainPosition.Y,
                Z = v.BrainPosition.Z,
                RadiusM = MathF.Max(d.LengthM, d.WidthM) * 0.5f,
                HeightM = 3.0f, // [guess]
            });
        }

        bool obstaclesChanged = ObstaclesDiffer(_lastObstacles, nextObstacles);
        if (obstaclesChanged)
            _lastObstacles = nextObstacles;

        if (changedStates is null && !obstaclesChanged && (!forceFull || (_barriers.Count == 0 && nextObstacles.Count == 0)))
            return null;

        return new NavBarriersMessage
        {
            States = changedStates,
            Obstacles = obstaclesChanged || (forceFull && nextObstacles.Count > 0) ? nextObstacles : null,
        };
    }

    private static bool ObstaclesDiffer(List<DynamicObstacleSpec> prev, List<DynamicObstacleSpec> next)
    {
        if (prev.Count != next.Count)
            return true;
        for (int i = 0; i < prev.Count; i++)
        {
            DynamicObstacleSpec a = prev[i], b = next[i];
            if (a.Id != b.Id
                || MathF.Abs(a.X - b.X) > 0.5f
                || MathF.Abs(a.Y - b.Y) > 0.5f
                || MathF.Abs(a.Z - b.Z) > 0.5f
                || MathF.Abs(a.RadiusM - b.RadiusM) > 0.1f)
                return true;
        }
        return false;
    }
}
