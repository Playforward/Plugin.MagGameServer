using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Maps;
using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

internal sealed partial class BotGame
{
    public const float RunSpeed = 4.5f, SprintSpeed = 6.0f, SideRunSpeed = 4.0f, SideSprintSpeed = 5.5f;
    /// <summary>
    /// Under a parachute (the owner's own drops, live Baku 2026-12-15, four from the drop zone at 80 m):
    /// down at about 6.6 m/s (80.3 to 32 m in 7.3 s) and forward 7-8 m/s all the way, 45-55 m before
    /// landing, steering as they went [measured]. Bots used to come straight down onto one spot.
    /// </summary>
    public const float ParachuteSpeed = 6.5f, ParachuteGlide = 7.5f;
    private const float BusyWalk = 0.35f;
    internal const double RushToChargeShare = 0.6;

    /// <summary>
    /// The look stick. Measured from the owner's stick test (recording mag-mag_baku_final-20261210-233238, 46-75 s,
    /// standing still): full right 171.8 deg/s, so fRotationRate 3 is rad/s [measured]; looking up and down at most
    /// about 72 deg/s (77 up, 67-70 down), half of fPitchRate 2.5 read as rad/s; the view stops at +67.1 and -70.6
    /// degrees [measured]. Half and quarter stick gave 38.7 and 21.3 deg/s; how far the stick was really pushed is
    /// not known, so the dead zone and curve are still [guess].
    /// </summary>
    private static readonly LookSpec Look = new() { MaxTurnDegS = 171.9f, MaxPitchDegS = 72f, Deadzone = 0.1f, CurveExponent = 1.2f };
    /// <summary>How far up and down the view goes, radians [measured: +67.1 and -70.6 degrees].</summary>
    internal const float PitchUp = 1.171f, PitchDown = -1.232f;
    private static readonly FootBodyMotor Motor = new(new FootMotorConfig
    {
        WalkSpeed = RunSpeed,
        SprintSpeed = SprintSpeed,
        SideWalkSpeed = SideRunSpeed,
        SideSprintSpeed = SideSprintSpeed,
        Look = Look,
        PitchMin = PitchDown,
        PitchMax = PitchUp,
    });

    private static readonly IReadOnlySet<ushort> EmptyPoints = new HashSet<ushort>();
    private Task<IReadOnlySet<ushort>> _trapped = Task.FromResult(EmptyPoints);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<IReadOnlySet<ushort>>> TrappedByMap = new();

    internal bool OutOfBounds(int team, Vector2 at) =>
        Boundaries.Of(_game.Level, team) is { } poly && !Boundaries.Inside(poly, BrainToBounds(at));

    private static Vector2 BrainToBounds(Vector2 at)
    {
        Vector3 mag = BotMath.ToMag(at, 0);
        return new Vector2(mag.X, mag.Z);
    }

    private System.Numerics.Vector3? BunkerExit(ushort point)
    {
        foreach (VehicleSnapshot v in _vehicleSnapshots)
            if (v.SpawnPoint == point && !v.Destroyed && v.IsSpawningVehicle && v.DismountPositions.Length > 0)
                return v.DismountPositions[_random.Next(v.DismountPositions.Length)];
        return null;
    }

    private Dictionary<ushort, Vector3> SpawnExits()
    {
        Dictionary<ushort, Vector3> exits = [];
        foreach (VehicleRun v in _host.BotVehicles(_game))
            lock (v)
                if (v.Model.Data.IsSpawningVehicle == true && v.Model.Data.DismountPoints is { Count: > 0 })
                    exits[v.SpawnPoint] = v.DismountPosition(0).ToVector();
        return exits;
    }

    internal static Task<IReadOnlySet<ushort>> TrappedPoints(string level, GridMap map, IReadOnlyDictionary<ushort, Vector3>? exits = null) => map.Nav is not { } nav
        ? Task.FromResult(EmptyPoints)
        : TrappedByMap.GetOrAdd(map.Id + "/" + map.Hash() + "/" + string.Join(",", (exits?.Keys ?? []).Order()), _ => Task.Run(() =>
        {
            List<ushort> indices = [];
            List<Vector3> points = [];
            foreach ((ushort index, SpawnPointInfo info) in SpawnPoints.All(level))
            {
                Vector3 from = exits is not null && exits.TryGetValue(index, out Vector3 exit) ? exit : info.Position.ToVector();
                indices.Add(index);
                points.Add(BotMath.ToBrain(from));
            }
            HashSet<int> trappedIdx = TrappedTracker.FindTrappedIndices(nav, points, 0.5f);
            IReadOnlySet<ushort> trapped = new HashSet<ushort>(trappedIdx.Select(i => indices[i]));
            if (trapped.Count > 0)
                Serilog.Log.Information("[mag/bots] {Level}: bots will not spawn at points {Points}: no way off them on the map", level, string.Join(", ", trapped.Order()));
            return trapped;
        }));

    private void ChooseSpawnPoint(Bot bot)
    {
        HashSet<ushort> own = OwnPoints(bot);
        if (ForwardApcPoint(bot.Seat.Team, own) is { } forward)
        {
            bot.Seat.SpawnPoint = forward;
            return;
        }
        IReadOnlySet<ushort> trapped = _trapped.IsCompletedSuccessfully ? _trapped.Result : EmptyPoints;
        if (_objectives?.ArmedOf(bot.Seat.Team).FirstOrDefault() is { } armed && armed != default && _random.NextDouble() < RushToChargeShare
            && NearestOpenPoint(_game.Level, bot.Seat.Team, _game.SpawnPointsActive, armed, trapped, own) is { } near)
        {
            bot.Seat.SpawnPoint = near;
            return;
        }
        if (PickSpawnPoint(_game.Level, bot.Seat.Team, _game.SpawnPointsActive, _random, _spawnCursor, PartyCentroid(bot), own, trapped) is { } point)
            bot.Seat.SpawnPoint = point;
    }

    private HashSet<ushort> OwnPoints(Bot bot) => [.. _host.SquadSpawnPointsOf(bot.Seat).Select(p => p.Index)];

    internal static ushort? NearestOpenPoint(string level, int team, IReadOnlyDictionary<ushort, bool> active, Vector3 at, IReadOnlySet<ushort>? trapped = null,
        IReadOnlySet<ushort>? own = null)
    {
        ushort? best = null;
        float bestDistance = float.MaxValue;
        bool Open(ushort index, SpawnPointInfo info) => info.Team == team && (active.TryGetValue(index, out bool now) ? now : info.Active != false) && trapped?.Contains(index) != true;
        bool squadOnly = own is { Count: > 0 } && SpawnPoints.All(level).Any(p => own.Contains(p.Index) && Open(p.Index, p.Info));
        foreach ((ushort index, SpawnPointInfo info) in SpawnPoints.All(level))
        {
            if (!Open(index, info) || squadOnly && !own!.Contains(index))
                continue;
            float d = Vector2.DistanceSquared(new Vector2(info.Position.X, info.Position.Z), new Vector2(at.X, at.Z));
            if (d < bestDistance)
            {
                bestDistance = d;
                best = index;
            }
        }
        return best;
    }

    private Vector2? PartyCentroid(Bot bot)
    {
        if (!_partyOf.TryGetValue(bot.Slot, out int party) || party < 0)
            return null;
        Vector2 sum = default;
        int count = 0;
        foreach (Bot other in _bots)
        {
            MagReservation seat = other.Seat;
            if (other == bot || seat.Team != bot.Seat.Team || !seat.CharacterCreated
                || !seat.Alive || seat.Incapacitated || other.Parachuting
                || !_partyOf.TryGetValue(other.Slot, out int mate) || mate != party)
                continue;
            sum += other.Position;
            count++;
        }
        return count > 0 ? sum / count : null;
    }

    internal static ushort? PickSpawnPoint(string level, int team, IReadOnlyDictionary<ushort, bool> active, Random random, Dictionary<int, int> cursor, Vector2? partyAt = null,
        IReadOnlySet<ushort>? own = null, IReadOnlySet<ushort>? trapped = null)
    {
        List<(ushort Index, SpawnPointInfo Info)> open = [.. SpawnPoints.All(level)
            .Where(p => p.Info.Team == team && (active.TryGetValue(p.Index, out bool now) ? now : p.Info.Active != false))];
        if (trapped is { Count: > 0 } && open.Any(p => !trapped.Contains(p.Index)))
            open = [.. open.Where(p => !trapped.Contains(p.Index))];
        if (own is { Count: > 0 } && open.Any(p => own.Contains(p.Index)))
            open = [.. open.Where(p => own.Contains(p.Index))];
        if (open.Count == 0)
            return null;
        List<ushort> forward = [.. open.Where(p => p.Info.Category == ForwardCategory).Select(p => p.Index)];
        List<ushort> usual = [.. open.Where(p => p.Info.Category != ForwardCategory).Select(p => p.Index)];
        bool ahead = forward.Count > 0 && (usual.Count == 0 || random.NextDouble() < ForwardShare);
        List<ushort> points = ahead ? forward : usual;
        int key = team * 2 + (ahead ? 1 : 0);
        int n = cursor.GetValueOrDefault(key);
        cursor[key] = n + 1;
        if (partyAt is { } at)
        {
            ushort pick = points[0];
            float best = float.MaxValue;
            foreach (ushort p in points)
            {
                if (SpawnPoints.Info(level, p) is not { Position: { } position })
                    continue;
                Vector3 at3 = BotMath.ToBrain(position.ToVector());
                float d = Vector2.DistanceSquared(new Vector2(at3.X, at3.Y), at);
                if (d < best)
                {
                    best = d;
                    pick = p;
                }
            }
            return pick;
        }
        return points[n % points.Count];
    }

    private void Spawned(Bot bot)
    {
        MagReservation seat = bot.Seat;
        if (seat.Position is not { } position)
            return;
        Vector3 at = BotMath.ToBrain(position);
        if (!_aboardSnapshot.ContainsKey(seat.CharacterIndex) && BunkerExit(seat.SpawnPoint) is { } exit)
            at = BotMath.ToBrain(exit);
        Vector2 ground = new(at.X, at.Y);
        bot.Polygon = 0;
        bot.Parachuting = false;
        if (SpawnPoints.Info(_game.Level, seat.SpawnPoint) is { IsParachuteDrop: true } && LandingUnder(_map, at, out float land, out long landPolygon) && at.Z > land + 2f)
        {
            bot.Parachuting = true;
            bot.LandHeight = land;
            bot.LandPolygon = landPolygon;
        }
        else if (_map.Nav is { } nav && nav.Snap(at, 4f, out Vector3 floor))
        {
            Vector3 spot = floor;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                Vector3 candidate = floor + new Vector3((float)(_random.NextDouble() * 3 - 1.5), (float)(_random.NextDouble() * 3 - 1.5), 0);
                if (nav.Standable(candidate) && nav.Snap(candidate, 0.3f, out Vector3 on))
                {
                    spot = on;
                    break;
                }
            }
            ground = new Vector2(spot.X, spot.Y);
            at.Z = spot.Z;
        }
        else
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                Vector2 candidate = ground + new Vector2((float)(_random.NextDouble() * 3 - 1.5), (float)(_random.NextDouble() * 3 - 1.5));
                if (!_map.IsBlocked(candidate))
                {
                    ground = candidate;
                    break;
                }
            }
            if (_map.IsBlocked(ground) && _map.NearestFree(ground, out int cx, out int cy))
                ground = _map.CellCenter(cx, cy);
            at.Z = _map.GroundAt(ground);
        }
        bot.Position = ground;
        bot.Height = at.Z;
        bot.Velocity = default;
        bot.FallSpeed = 0;
        bot.Yaw = BotMath.BrainYaw(seat.Yaw ?? 0);
        bot.Pitch = 0;
        bot.ReloadTimer = bot.FireCooldown = 0;
        bot.Spread = 0;
        bot.MoveX = bot.MoveY = bot.LookX = bot.LookY = 0;
        bot.Held = 0;
        bot.SentState = -1;
        bot.SentAmmo = -1;
        bot.SentWeaponSlot = -1;
        bot.SentKit = false;
        bot.LauncherSlot = -1;
        bot.LastFiredAt = null;
        bot.Crouched = bot.Prone = bot.Aiming = false;
        bot.NextJumpAt = bot.NoFireUntil = bot.NextMeleeAt = bot.NextSwapAt = 0;
        bot.SentPosture = -1;
        bot.SlotAmmo.Clear();
        LoadWeapon(bot, BotGear.PrimarySlot);
        Equip(bot);
        bot.Motion = null;
        bot.Vehicle = null;
        bot.VehicleSeat = -1;
        if (_aboardSnapshot.TryGetValue(seat.CharacterIndex, out var inside) && (uint)inside.Index < (uint)_vehicleSnapshots.Count)
            Mounted(bot, _vehicleSnapshots[inside.Index].Vehicle, inside.Seat);
    }

    private void Walk(Bot bot)
    {
        Vector2 forward = new(MathF.Cos(bot.Yaw), MathF.Sin(bot.Yaw));
        Vector2 right = new(forward.Y, -forward.X);
        Vector2 stick = new(bot.MoveX, bot.MoveY);
        float magnitude = MathF.Min(1f, stick.Length());
        Vector2 wanted = default;
        bot.Sprinting = false;
        bool busy = unchecked((int)(_host.Now - bot.BusyUntil)) < 0;
        if (busy)
            magnitude = MathF.Min(magnitude, BusyWalk);
        if (magnitude >= 0.15f)
        {
            bot.Sprinting = !busy && (bot.Held & BitSprint) != 0 && bot.MoveY > 0.7f && magnitude > 0.8f && bot.ReloadTimer <= 0 && (bot.Held & BitFire) == 0
                && !bot.Crouched && !bot.Prone && !bot.Aiming;
            wanted = (right * stick.X + forward * stick.Y) / stick.Length() * magnitude * Speed(stick, bot.Sprinting, StanceOf(bot), bot.Aiming)
                * (1 + bot.Seat.Perk("kCharModMovementSpeed"));
        }
        bot.Velocity = Motor.StepVelocity(bot.Velocity, wanted, Dt);

        Vector2 target = bot.Position + bot.Velocity * Dt;
        if (OutOfBounds(bot.Seat.Team, target) && !OutOfBounds(bot.Seat.Team, bot.Position))
        {
            target = bot.Position;
            bot.Velocity = default;
        }
        if (IntoVehicle(target) && !IntoVehicle(bot.Position))
        {
            Vector2 alongX = new(target.X, bot.Position.Y), alongY = new(bot.Position.X, target.Y);
            target = !IntoVehicle(alongX) ? alongX : !IntoVehicle(alongY) ? alongY : bot.Position;
            if (target == bot.Position)
                bot.Velocity = default;
        }
        if (_map.Nav is { } nav)
        {
            WalkOnMesh(bot, nav, target);
            return;
        }
        Motor.WalkOnGrid(_map, ref bot.Position, ref bot.Velocity, ref bot.Height, ref bot.FallSpeed, target, Dt, dropTolerance: 0.05f);
    }

    internal static void WalkOnMesh(Bot bot, NavMap nav, Vector2 target) =>
        Motor.WalkOnMesh(nav, ref bot.Position, ref bot.Velocity, ref bot.Height, ref bot.FallSpeed, ref bot.Polygon, target, Dt);

    internal static bool LandingUnder(GridMap map, Vector3 at, out float height, out long polygon) => map.LandingUnder(at, out height, out polygon);

    /// <summary>
    /// One tick under the canopy: down at <see cref="ParachuteSpeed"/>, and across as a person flies it, the
    /// way the bot faces at <see cref="ParachuteGlide"/>, or the way the stick says when it is pushed. With a
    /// map, no glide into a wall, a hillside or what <paramref name="blocked"/> refuses (out of bounds, a
    /// vehicle), and the landing is the floor under wherever the bot is now.
    /// </summary>
    internal static void Descend(Bot bot, GridMap? map = null, Func<Vector2, bool>? blocked = null)
    {
        Vector2 forward = new(MathF.Cos(bot.Yaw), MathF.Sin(bot.Yaw));
        Vector2 right = new(forward.Y, -forward.X);
        Vector2 stick = new(bot.MoveX, bot.MoveY);
        float magnitude = MathF.Min(1f, stick.Length());
        Vector2 wanted = magnitude >= 0.15f
            ? (right * stick.X + forward * stick.Y) / stick.Length() * magnitude * ParachuteGlide
            : forward * ParachuteGlide; // nobody hangs still under a chute: on toward where they look
        bot.Velocity = Motor.StepVelocity(bot.Velocity, wanted, Dt);
        Vector2 next = bot.Position + bot.Velocity * Dt;
        if (map is not null && bot.Velocity.LengthSquared() > 1e-4f)
        {
            Vector3 from = new(bot.Position, bot.Height), to = new(next, bot.Height);
            if (blocked?.Invoke(next) == true || !map.LandingUnder(to, out float land, out long polygon) || land > bot.Height - 0.5f
                || (map.Mesh is not null && !map.LineOfSight(from, to)))
            {
                bot.Velocity = default; // into something: straight down from here
                next = bot.Position;
            }
            else
            {
                bot.LandHeight = land;
                bot.LandPolygon = polygon;
            }
        }
        bot.Position = next;
        bot.Height -= ParachuteSpeed * Dt;
        if (bot.Height > bot.LandHeight)
            return;
        bot.Height = bot.LandHeight;
        bot.Polygon = bot.LandPolygon;
        bot.FallSpeed = 0;
        bot.Parachuting = false;
        if (bot.Velocity.Length() > RunSpeed)
            bot.Velocity = Vector2.Normalize(bot.Velocity) * RunSpeed; // on its feet: a run, not the glide
    }
}
