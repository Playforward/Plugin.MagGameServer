using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Bots at the wheel (BotDrive; BotBrain's <c>drive</c> mode). A bot in a
/// driver's seat owns the vehicle as a person's client would (the mount makes
/// it the owner), and the server moves the vehicle for it: the brain's wheel
/// (axis 0) and pedals (axis 1) through <see cref="GroundVehicle"/> on the
/// level's navigation mesh, 30 times a second. Its position, rotation and
/// throttle go to every client as a driver's client sends them
/// (<see cref="MagGameComponent.BotReplicateVehicle"/>), and whoever on foot
/// it runs into is hurt by the same rule as a person's run-over
/// (<see cref="MagGameComponent.BotRunOver"/>).
/// </summary>
internal sealed partial class BotGame
{
    /// <summary>Characters in a seat as of the last observation (they cannot be run over).</summary>
    private readonly HashSet<ushort> _aboard = [];

    /// <summary>Run-overs found in a tick, carried out outside the lock: the driver, the vehicle, the person or bot hit, the speed.</summary>
    private readonly List<(MagReservation Driver, VehicleRun Vehicle, MagReservation Victim, float Speed)> _runOvers = [];

    /// <summary>Vehicle places to send this replication, outside the lock.</summary>
    private readonly List<(VehicleRun Vehicle, SpawnPosition At, Quaternion Rotation, float Throttle)> _driven = [];

    /// <summary>The kinematic vehicle a bot drives, from where the vehicle stands now (someone may have driven it since it was made).</summary>
    private GroundVehicle? TakeWheel(VehicleRun vehicle)
    {
        int kind = _guns.ClassOf(vehicle.Model);
        if (kind < 0 || _guns.Vehicles[kind].Drive is not { } spec)
            return null;
        SpawnPosition at;
        Quaternion rotation;
        lock (vehicle)
        {
            at = vehicle.Position;
            rotation = vehicle.Rotation;
        }
        Vector3 p = BotMath.ToBrain(at.ToVector());
        p.Z -= vehicle.Model.Data.PlacementYOffset ?? 0; // its floor
        if (_map.Nav is { } nav && nav.Snap(p, 3f, out Vector3 floor))
            p = floor;
        return new GroundVehicle(BotDrive.HandlingOf(spec), p, BotTurret.BrainYaw(rotation));
    }

    /// <summary>
    /// One tick at the wheel: the vehicle moves by the bot's wheel and pedals,
    /// clear of the other vehicles, and the server keeps where it is. Anyone
    /// on foot inside its hull is pushed clear (a bot; a person's own client
    /// does that) and, fast enough, run over.
    /// </summary>
    private void Drive(Bot bot)
    {
        if (bot.Vehicle is not { } vehicle || bot.Motion is not { } motion)
            return;
        IReadOnlyList<VehicleRun> all = _host.BotVehicles(_game);
        Span<GroundVehicle.Hull> others = stackalloc GroundVehicle.Hull[all.Count];
        int n = 0;
        foreach (VehicleRun other in all)
        {
            if (other == vehicle)
                continue;
            SpawnPosition at;
            Quaternion rotation;
            lock (other)
            {
                if (other.Destroyed || other.Returning)
                    continue;
                at = other.Position;
                rotation = other.Rotation;
            }
            Vector3 p = BotMath.ToBrain(at.ToVector());
            int kind = _guns.ClassOf(other.Model);
            DriveSpec? spec = kind >= 0 ? _guns.Vehicles[kind].Drive : null;
            others[n++] = spec is not null
                ? new GroundVehicle.Hull(new Vector2(p.X, p.Y), BotTurret.BrainYaw(rotation), spec.LengthM / 2, spec.WidthM / 2)
                : new GroundVehicle.Hull(new Vector2(p.X, p.Y), BotTurret.BrainYaw(rotation), other.HitRadius, other.HitRadius);
        }
        Vector3 before = motion.Position;
        motion.Step(_map, bot.MoveX, bot.MoveY, Dt, others[..n]);
        // Not driven out of its side's boundary (MAG destroys a vehicle left out): stopped at it, as at a wall.
        if (OutOfBounds(bot.Seat.Team, new Vector2(motion.Position.X, motion.Position.Y)) && !OutOfBounds(bot.Seat.Team, new Vector2(before.X, before.Y)))
        {
            motion.Position = before;
            motion.Speed = 0;
            motion.Blocked = true;
            motion.BlockedBy = "boundary";
        }
        // On the level's own ground (not the mesh's floor, 0.1–0.4 m above it), as high as a person's client
        // holds one: the owner's Stryker rode a median 1.07 m over the ground (p10–p90 1.03–1.16) against its
        // Placement_Y_Offset of 1.0 (Valor, 2026-11-29) [measured].
        float lift = (vehicle.Model.Data.PlacementYOffset ?? 0) + BotDrive.RideAboveOffset;
        float ground = float.IsNaN(motion.GroundZ) ? motion.Position.Z : motion.GroundZ;
        Vector3 magAt = BotMath.ToMag(new Vector2(motion.Position.X, motion.Position.Y), ground + lift);
        _host.BotMoveVehicle(vehicle, new SpawnPosition(magAt.X, magAt.Y, magAt.Z), BotDrive.RotationOf(motion.Yaw, motion.Pitch, motion.Roll));
        if (MathF.Abs(motion.Speed) > 0.3f)
            Strike(bot, vehicle, motion);
    }

    private void Strike(Bot driver, VehicleRun vehicle, GroundVehicle motion)
    {
        uint now = _host.Now;
        Vector2 at = new(motion.Position.X, motion.Position.Y), f = motion.Forward, r = new(f.Y, -f.X);
        float hl = motion.Spec.HalfLength + BodyRadius, hw = motion.Spec.HalfWidth + BodyRadius;
        float speed = MathF.Abs(motion.Speed);
        foreach (MagReservation seat in _game.Seats)
        {
            if (seat == driver.Seat || !seat.Alive || seat.Incapacitated || seat.Position is not { } position || _aboard.Contains(seat.CharacterIndex))
                continue;
            Vector3 p = BotMath.ToBrain(position);
            if (MathF.Abs(p.Z - motion.Position.Z) > 2.5f)
                continue;
            Vector2 d = new Vector2(p.X, p.Y) - at;
            float along = Vector2.Dot(d, f), side = Vector2.Dot(d, r);
            if (MathF.Abs(along) > hl || MathF.Abs(side) > hw)
                continue;
            if (_bySeat.TryGetValue(seat, out Bot? other) && other.Vehicle is null)
            {
                // Out of the hull, to the nearer side, on the floor [guess: the game's physics pushes a body clear].
                Vector2 clear = at + f * along + r * (side >= 0 ? hw + 0.05f : -hw - 0.05f);
                if (_map.Nav is { } nav)
                    WalkOnMesh(other, nav, clear);
                else
                    other.Position = _map.Move(other.Position, clear);
                other.Velocity = default;
            }
            // Below the threshold it only pushes (the driver's Cow Catcher lowers it by at most 0.6 m/s).
            if (speed < MagGameComponent.CollisionMinSpeed - 1f || now - driver.StruckAt.GetValueOrDefault(seat.CharacterIndex) < BotDrive.StrikeRepeatMs)
                continue;
            driver.StruckAt[seat.CharacterIndex] = now;
            _runOvers.Add((driver.Seat, vehicle, seat, speed));
        }
    }

    /// <summary>Run-overs found this tick, through the person's rule (outside the lock: hurting someone reaches back into the bots).</summary>
    private void DoRunOvers()
    {
        (MagReservation Driver, VehicleRun Vehicle, MagReservation Victim, float Speed)[] hits;
        lock (_gate)
        {
            if (_runOvers.Count == 0)
                return;
            hits = [.. _runOvers];
            _runOvers.Clear();
        }
        foreach ((MagReservation driver, VehicleRun vehicle, MagReservation victim, float speed) in hits)
            _host.BotRunOver(driver, vehicle, victim, speed);
    }

    /// <summary>Where each bot-driven vehicle is, to every client, as a driver's client reports its vehicle: only what changed.</summary>
    private void ReplicateVehicles()
    {
        lock (_gate)
        {
            foreach (Bot bot in _bots)
            {
                if (bot.Motion is not { } motion || bot.Vehicle is not { } vehicle || !bot.Seat.Alive)
                    continue;
                SpawnPosition at;
                Quaternion rotation;
                lock (vehicle)
                {
                    at = vehicle.Position;
                    rotation = vehicle.Rotation;
                }
                float throttle = Math.Clamp(motion.Pedal, -1f, 1f);
                if (Vector3.DistanceSquared(at.ToVector(), bot.SentVehicleAt) < 0.0004f && Quaternion.Dot(rotation, bot.SentVehicleRotation) > 0.99999f
                    && MathF.Abs(throttle - bot.SentThrottle) < 0.01f)
                    continue;
                bot.SentVehicleAt = at.ToVector();
                bot.SentVehicleRotation = rotation;
                bot.SentThrottle = throttle;
                _driven.Add((vehicle, at, rotation, throttle));
            }
        }
        foreach ((VehicleRun vehicle, SpawnPosition at, Quaternion rotation, float throttle) in _driven)
            _host.BotReplicateVehicle(_game, vehicle, at, rotation, throttle);
        _driven.Clear();
    }

    /// <summary>
    /// A spawn point whose APC (a spawn point that moves, SpawnPointAPC) of
    /// this team has been driven forward and has room, by
    /// <see cref="BotDrive.ForwardShare"/> of respawns while there is one:
    /// people chose the spawn nearest the fight [guess]. Null for the usual pick.
    /// </summary>
    private ushort? ForwardApcPoint(int team, IReadOnlySet<ushort>? own = null)
    {
        if (_random.NextDouble() >= BotDrive.ForwardShare)
            return null;
        List<ushort> forward = [];
        foreach (VehicleRun vehicle in _host.BotVehicles(_game))
        {
            if (vehicle.Team != team || SpawnPoints.Info(_game.Level, vehicle.SpawnPoint) is not { TypeName: "SpawnPointAPC", Position: var home } info)
                continue;
            // Only its own squad's APC: the APC's point is one of the squad's (2026-12-05).
            if (own is { Count: > 0 } && !own.Contains(vehicle.SpawnPoint))
                continue;
            if (_game.SpawnPointsActive.TryGetValue(vehicle.SpawnPoint, out bool active) ? !active : info.Active == false)
                continue;
            lock (vehicle)
            {
                if (vehicle.Destroyed || vehicle.Returning || vehicle.LastFreeSeat() is null)
                    continue;
                Vector3 now = BotMath.ToBrain(vehicle.Position.ToVector()), start = BotMath.ToBrain(home.ToVector());
                if (Vector2.Distance(new Vector2(now.X, now.Y), new Vector2(start.X, start.Y)) > BotDrive.ForwardM)
                    forward.Add(vehicle.SpawnPoint);
            }
        }
        return forward.Count == 0 ? null : forward[_random.Next(forward.Count)];
    }
}
