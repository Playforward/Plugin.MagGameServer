using System.Numerics;
using BotBrain.Protocol;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

internal sealed partial class BotGame
{
    internal struct VehicleSnapshot
    {
        public VehicleRun Vehicle;
        public int Index;
        public uint EntityId;
        public int Kind;
        public int Team;
        public bool Destroyed;
        public bool Returning;
        public bool TurretDestroyed;
        public bool IsStationary;
        public bool IsSpawningVehicle;
        public ushort SpawnPoint;
        public float Health;
        public float MaxHealth;
        public float HitRadius;
        public SpawnPosition MagPosition;
        public Vector3 BrainPosition;
        public Quaternion Rotation;
        public Vector3 BrainVelocity;
        public float BrainYaw;
        public DriveSpec? Drive;
        public bool HasFreeSeat;
        public Vector3[] DismountPositions;
        public (ushort Character, int Seat)[] Occupants;
    }

    private readonly List<VehicleSnapshot> _vehicleSnapshots = [];
    private readonly Dictionary<VehicleRun, int> _vehicleIndex = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ushort, (uint VehicleId, int Index, int Seat)> _aboardSnapshot = [];
    private readonly List<(VehicleRun Vehicle, SpawnPosition At, Quaternion Rotation)> _vehicleMoves = [];

    internal void SnapshotVehicles()
    {
        IReadOnlyList<VehicleRun> vehicles = _host.BotVehicles(_game);
        _vehicleSnapshots.Clear();
        _vehicleIndex.Clear();
        _aboardSnapshot.Clear();
        for (int i = 0; i < vehicles.Count; i++)
        {
            VehicleRun v = vehicles[i];
            int kind = _guns.ClassOf(v.Model);
            DriveSpec? drive = kind >= 0 ? _guns.Vehicles[kind].Drive : null;
            uint id = BotTurret.VehicleIdBase + (uint)i;
            SpawnPosition magPos;
            Quaternion rot;
            Vector3 vel;
            bool destroyed, returning, turretDestroyed, hasFree;
            float health;
            Vector3[] dismounts = [];
            (ushort Character, int Seat)[] occupants;
            lock (v)
            {
                magPos = v.Position;
                rot = v.Rotation;
                vel = v.Velocity;
                destroyed = v.Destroyed;
                returning = v.Returning;
                turretDestroyed = v.TurretDestroyed;
                health = v.Health;
                hasFree = v.LastFreeSeat() is not null;
                if (v.Model.Data.IsSpawningVehicle == true && v.Model.Data.DismountPoints is { Count: > 0 } pts)
                {
                    dismounts = new Vector3[pts.Count];
                    for (int p = 0; p < pts.Count; p++)
                        dismounts[p] = v.DismountPosition((uint)p).ToVector();
                }
                List<(ushort, int)> occ = [];
                foreach (ushort ch in v.Occupants)
                    if (v.SeatOf(ch) is { } s)
                        occ.Add((ch, s));
                occupants = [.. occ];
            }
            Vector3 brainPos = BotMath.ToBrain(magPos.ToVector());
            float brainYaw = BotTurret.BrainYaw(rot);
            foreach ((ushort ch, int s) in occupants)
                _aboardSnapshot[ch] = (id, i, s);
            _vehicleIndex[v] = i;
            _vehicleSnapshots.Add(new VehicleSnapshot
            {
                Vehicle = v,
                Index = i,
                EntityId = id,
                Kind = kind,
                Team = v.Team,
                Destroyed = destroyed,
                Returning = returning,
                TurretDestroyed = turretDestroyed,
                IsStationary = v.Model.Data.IsStationary,
                IsSpawningVehicle = v.Model.Data.IsSpawningVehicle == true,
                SpawnPoint = v.SpawnPoint,
                Health = health,
                MaxHealth = v.Model.Data.MaxHitpoints ?? 0,
                HitRadius = v.HitRadius,
                MagPosition = magPos,
                BrainPosition = brainPos,
                Rotation = rot,
                BrainVelocity = BotMath.ToBrain(vel),
                BrainYaw = brainYaw,
                Drive = drive,
                HasFreeSeat = hasFree,
                DismountPositions = dismounts,
                Occupants = occupants,
            });
        }
    }

    internal void RefreshOccupancyFromSnapshot()
    {
        _aboard.Clear();
        _aboard.UnionWith(_aboardSnapshot.Keys);
        _riding.Clear();
        _atGuns.Clear();
        foreach ((ushort character, (_, int index, int seat)) in _aboardSnapshot)
        {
            if ((uint)index >= (uint)_vehicleSnapshots.Count)
                continue;
            VehicleData data = _vehicleSnapshots[index].Vehicle.Model.Data;
            if (!data.IsStationary || (BotTurret.ModeOf(data, seat) != ControlMode.Turret && !data.Seats[seat].IsDriver))
                _riding.Add(character);
            else if (data.Seats[seat].IsGunner)
                _atGuns.Add(character);
        }
    }

    internal bool IntoVehicle(Vector2 at)
    {
        if (_vehicleSnapshots.Count == 0 && !_gate.IsHeldByCurrentThread)
            SnapshotVehicles();
        foreach (VehicleSnapshot v in _vehicleSnapshots)
        {
            if (v.Kind < 0 || v.Drive is not { } spec || v.Destroyed || v.Returning)
                continue;
            Vector2 d = at - new Vector2(v.BrainPosition.X, v.BrainPosition.Y);
            Vector2 f = new(MathF.Cos(v.BrainYaw), MathF.Sin(v.BrainYaw)), r = new(f.Y, -f.X);
            if (MathF.Abs(Vector2.Dot(d, f)) < spec.LengthM / 2 + BodyRadius && MathF.Abs(Vector2.Dot(d, r)) < spec.WidthM / 2 + BodyRadius)
                return true;
        }
        return false;
    }

    private void Mounted(Bot bot, VehicleRun vehicle, int seat)
    {
        bot.Vehicle = vehicle;
        bot.VehicleSeat = seat;
        bot.Mode = BotTurret.ModeOf(vehicle.Model.Data, seat);
        bot.Turret = vehicle.TurretAt(seat);
        bot.TurretData = BotTurret.TurretOf(vehicle.Model.Data, seat);
        bot.Heat = bot.LockedFor = 0;
        bot.SinceGunShot = 100f;
        bot.GunSpreadNow = 0;
        bot.GunRounds = 250;
        bot.SentGunRounds = -1;
        bot.SentGunYaw = bot.SentGunPitch = float.NaN;
        bot.Velocity = default;
        bot.FallSpeed = 0;
        bot.Parachuting = false;
        bot.Held = 0;
        bot.GunYaw = bot.Yaw;
        bot.GunPitch = Math.Clamp(bot.Pitch, GunPitchLo(bot), GunPitchHi(bot));
        PlaceSeated(bot);
        KeepInArc(bot);
        bot.Motion = bot.Mode == ControlMode.Drive ? TakeWheel(vehicle) : null;
        string? weapon = bot.TurretData?.Weapon1;
        bot.GunSpread = _spreads?.Find(weapon) ?? WeaponSpread.Rifle;
        PlaceSeated(bot);
    }

    private static float GunPitchLo(Bot bot) => bot.TurretData is { } t ? BotTurret.PitchDeg(t)[0] * MathF.PI / 180f : -1.3f;
    private static float GunPitchHi(Bot bot) => bot.TurretData is { } t ? BotTurret.PitchDeg(t)[1] * MathF.PI / 180f : 1.3f;

    private void PlaceSeated(Bot bot)
    {
        VehicleRun vehicle = bot.Vehicle!;
        if (!_vehicleIndex.TryGetValue(vehicle, out int idx))
            return;
        VehicleSnapshot snap = _vehicleSnapshots[idx];
        SpawnPosition at = snap.MagPosition;
        Vector3 velocity = snap.BrainVelocity;
        Quaternion rotation = snap.Rotation;
        Vector3 offset = (uint)bot.VehicleSeat < (uint)vehicle.Model.Data.Seats.Count && BotTurret.SeatOffset(vehicle.Model.Data.Seats[bot.VehicleSeat]) is { } o
            ? Vector3.Transform(o, rotation) : default;
        Vector3 p = BotMath.ToBrain(at.ToVector() + offset);
        bot.Position = new Vector2(p.X, p.Y);
        bot.Velocity = new Vector2(velocity.X, velocity.Y);
        float eye = offset != default ? BotTurret.GunportEye : vehicle.Model.Data.IsStationary ? BotTurret.EmplacementEye : BotTurret.GroundEye;
        bot.Height = p.Z + eye - EyeHeight;
    }

    private static float SeatFacing(Bot bot) =>
        bot.Vehicle is { } v && (uint)bot.VehicleSeat < (uint)v.Model.Data.Seats.Count ? v.Model.Data.Seats[bot.VehicleSeat].SeatYawOffset ?? 0 : 0;

    private void KeepInArc(Bot bot)
    {
        if (bot.TurretData is not { } turret || bot.Vehicle is not { } vehicle || (uint)bot.VehicleSeat >= (uint)vehicle.Model.Data.Seats.Count
            || BotTurret.YawArcDeg(turret, vehicle.Model.Data.Seats[bot.VehicleSeat]) is not [float lo, float hi]
            || !_vehicleIndex.TryGetValue(vehicle, out int idx))
            return;
        float facing = _vehicleSnapshots[idx].BrainYaw;
        float rel = BotMath.Wrap(bot.GunYaw - facing);
        bot.GunYaw = BotMath.Wrap(facing + Math.Clamp(rel, lo * MathF.PI / 180f, hi * MathF.PI / 180f));
    }

    private void Seated(Bot bot)
    {
        MagReservation seat = bot.Seat;
        if (bot.Mode == ControlMode.Drive)
            Drive(bot);
        PlaceSeated(bot);
        if (bot.Mode == ControlMode.Turret)
        {
            LookSpec look = BotTurret.Look;
            bot.GunYaw = BotMath.Wrap(bot.GunYaw - BotMath.StickCurve(bot.LookX, look.Deadzone, look.CurveExponent) * look.MaxTurnDegS * MathF.PI / 180f * Dt);
            bot.GunPitch = Math.Clamp(bot.GunPitch + BotMath.StickCurve(bot.LookY, look.Deadzone, look.CurveExponent) * look.MaxPitchDegS * MathF.PI / 180f * Dt,
                GunPitchLo(bot), GunPitchHi(bot));
            KeepInArc(bot);
            bot.Yaw = bot.GunYaw;
            bot.Pitch = bot.GunPitch;
            GunWeapon(bot);
        }
        else
            Turn(bot);
        seat.Position = BotMath.ToMag(bot.Position, bot.Height);
        seat.Yaw = BotMath.MagYaw(bot.Yaw);
        seat.Pitch = BotMath.MagPitch(bot.Pitch);
    }

    private void GunWeapon(Bot bot)
    {
        bot.FireCooldown -= Dt;
        bot.SinceGunShot += Dt;
        bot.GunSpreadNow = bot.GunSpread.Settle(bot.GunSpreadNow, 0, Dt);
        if (bot.TurretData is not { } turret || bot.Turret is not { } run)
            return;
        if (!BotTurret.CanFire(ref bot.Heat, ref bot.LockedFor, bot.SinceGunShot, bot.GunSpread.RefireTime, turret, Dt))
            return;
        if ((bot.Held & BitFire) == 0 || bot.FireCooldown > 0)
            return;
        bot.FireCooldown = bot.GunSpread.RefireTime;
        bot.SinceGunShot = 0;
        if (BotTurret.Fired(ref bot.Heat, ref bot.LockedFor, turret))
            Log.Debug("[mag/bots] game {Game}: {Bot}'s gun overheated", _game.Id, bot.Seat.AccountName);
        bot.GunRounds = bot.GunRounds <= 1 ? 250 : bot.GunRounds - 1;
        Vector2 off = bot.GunSpread.Scatter(bot.GunSpreadNow, (float)_random.NextDouble(), (float)_random.NextDouble());
        bot.GunSpreadNow = bot.GunSpread.Fired(bot.GunSpreadNow);
        Shoot(bot, bot.GunYaw + off.X, bot.GunPitch + off.Y, BotTurret.Range, run.Items.Count > 0 ? run.Items[0] : null);
    }

    private void DoSeats()
    {
        (Bot Bot, CommandRecord Command)[] asks;
        lock (_gate)
        {
            if (_seatAsks.Count == 0)
                return;
            asks = [.. _seatAsks];
            _seatAsks.Clear();
        }
        IReadOnlyList<VehicleRun> vehicles = _host.BotVehicles(_game);
        foreach ((Bot bot, CommandRecord command) in asks)
        {
            MagReservation seat = bot.Seat;
            if (!seat.Alive || seat.Incapacitated)
                continue;
            if (command.TargetEntity == 0)
            {
                if (_host.BotDismount(seat) is not { } at)
                    continue;
                lock (_gate)
                    OnFoot(bot, at);
                continue;
            }
            int index = (int)(command.TargetEntity - BotTurret.VehicleIdBase);
            if (index < 0 || index >= vehicles.Count)
                continue;
            VehicleRun vehicle = vehicles[index];
            int place;
            lock (vehicle)
                place = float.IsNaN(command.X) ? FreeSeat(vehicle, command.Y == SeatCommand.AnyGunner) : (int)command.X;
            if (place < 0)
                continue;
            if (bot.Vehicle is null)
            {
                Vector3 at;
                lock (vehicle)
                    at = BotMath.ToBrain(vehicle.Position.ToVector());
                float reach = vehicle.Model.Data.IsStationary ? BotTurret.EmplacementReach : BotTurret.GroundReach;
                float up = vehicle.Model.Data.IsStationary ? EmplacementRepairHeight : 4f;
                if (Vector2.Distance(bot.Position, new Vector2(at.X, at.Y)) > reach + 0.5f || MathF.Abs(bot.Height - at.Z) > up)
                    continue;
            }
            else if (bot.Vehicle != vehicle)
                continue;
            if (!_host.BotMount(seat, vehicle, place))
                continue;
            SpawnPosition magPos;
            Vector3 vel;
            Quaternion rot;
            lock (vehicle)
            {
                magPos = vehicle.Position;
                vel = vehicle.Velocity;
                rot = vehicle.Rotation;
            }
            lock (_gate)
            {
                if (_vehicleIndex.TryGetValue(vehicle, out int idx))
                {
                    VehicleSnapshot snap = _vehicleSnapshots[idx];
                    snap.MagPosition = magPos;
                    snap.BrainPosition = BotMath.ToBrain(magPos.ToVector());
                    snap.Rotation = rot;
                    snap.BrainYaw = BotTurret.BrainYaw(rot);
                    snap.BrainVelocity = BotMath.ToBrain(vel);
                    _vehicleSnapshots[idx] = snap;
                }
                Mounted(bot, vehicle, place);
            }
        }
    }

    private static int FreeSeat(VehicleRun vehicle, bool gunner)
    {
        for (int seat = 0; seat < vehicle.Model.Data.Seats.Count; seat++)
        {
            VehicleSeatData data = vehicle.Model.Data.Seats[seat];
            bool fits = gunner ? BotTurret.ModeOf(vehicle.Model.Data, seat) == ControlMode.Turret && !vehicle.TurretDestroyed && vehicle.TurretAt(seat) is not null
                : !data.IsDriver && !data.IsGunner;
            if (fits && !vehicle.Occupants.Any(o => vehicle.SeatOf(o) == seat))
                return seat;
        }
        return -1;
    }

    private void OnFoot(Bot bot, SpawnPosition at)
    {
        bot.Motion = null;
        bot.Vehicle = null;
        bot.VehicleSeat = -1;
        bot.Turret = null;
        bot.TurretData = null;
        bot.Mode = ControlMode.FootShooter;
        Vector3 p = BotMath.ToBrain(at.ToVector());
        Vector2 ground = new(p.X, p.Y);
        bot.Polygon = 0;
        if (_map.Nav is { } nav && nav.Snap(p, 4f, out Vector3 floor))
        {
            ground = new Vector2(floor.X, floor.Y);
            p.Z = floor.Z;
        }
        else if (!_map.OnMesh)
            p.Z = _map.GroundAt(ground);
        bot.Position = ground;
        bot.Height = p.Z;
        bot.Velocity = default;
        bot.FallSpeed = 0;
        bot.Yaw = bot.GunYaw;
        bot.Pitch = 0;
        bot.SentState = _host.BotStateBasic;
        bot.SentPosition = at;
    }

    internal void DoVehicleMoves()
    {
        (VehicleRun Vehicle, SpawnPosition At, Quaternion Rotation)[] moves;
        lock (_gate)
        {
            if (_vehicleMoves.Count == 0)
                return;
            moves = [.. _vehicleMoves];
            _vehicleMoves.Clear();
        }
        foreach ((VehicleRun vehicle, SpawnPosition at, Quaternion rotation) in moves)
            _host.BotMoveVehicle(vehicle, at, rotation);
    }
}
