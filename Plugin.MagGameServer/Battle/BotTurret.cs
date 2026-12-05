using System.Numerics;
using BotBrain.Protocol;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's mounted guns as the brain is told about them (its manifest's
/// <c>vehicles</c> and the <c>turret</c> and <c>ride</c> control modes,
/// BotBrain docs/ATTACH-PROTOCOL.md 6.4), and the numbers a bot's gun works
/// by. Every class, seat and gun comes from the build's vehicle data
/// (<see cref="VehicleTable"/>); only the guesses below are not MAG's.
/// </summary>
internal static class BotTurret
{
    /// <summary>The gun weapons' manifest ids count up from here (the gear's are 1–20).</summary>
    public const int ItemBase = 200;

    /// <summary>A vehicle's entity id for the brain: this plus its place in the game's vehicle list (characters are their index plus one).</summary>
    public const uint VehicleIdBase = 0x60000000;

    /// <summary>
    /// A gun's look curve [guess throughout]: the turret curves
    /// (normal_x_veh, normal_y_veh) have the on-foot curve's top-speed term for
    /// yaw (1) and a little more for pitch (0.6 against 0.5), and a much smaller
    /// fine-aim term (0.01 against 0.3) [data]; their units aren't decoded. So:
    /// the on-foot top turn, pitch × 1.2, and a steeper curve for the slow
    /// small-stick aim.
    /// </summary>
    public static readonly LookSpec Look = new() { MaxTurnDegS = 220, MaxPitchDegS = 168, Deadzone = 0.1f, CurveExponent = 3 };

    /// <summary>How close a body must stand to a bunker's centre (its dismount points are 5–7 m out [data]) or a ground vehicle's to get in, metres [guess].</summary>
    public const float EmplacementReach = 8f, GroundReach = 4.5f;

    /// <summary>The gun's eye above the vehicle's position, metres [guess: the turret's place is in the model, which isn't read].</summary>
    public const float EmplacementEye = 2.5f, GroundEye = 2.6f;

    /// <summary>
    /// The longest a gun is worth firing at, metres: weapons.lua gives every
    /// turret weapon max_range 300 [data].
    /// </summary>
    public const float Range = 300f;

    /// <summary>The game's vehicle classes, guns and gun weapons, built once per game from its vehicles.</summary>
    public sealed class Catalog
    {
        public readonly List<VehicleSpec> Vehicles = [];
        public readonly List<ItemSpec> Items = [];
        private readonly Dictionary<(string Type, int Faction), int> _classOf = [];
        private readonly Dictionary<string, int> _itemOf = [];
        private readonly Dictionary<int, string> _weaponOf = [];

        /// <summary>
        /// The catalog of a game's vehicles. With <paramref name="data"/>, a gun
        /// weapon whose bullet's vehicle damage passes the lightest armour's
        /// rating lists "vehicle" in its targets (the APC main guns, 108–120
        /// [data]), so the brain lays it on enemy vehicles (2026-12-01).
        /// </summary>
        public static Catalog For(IEnumerable<VehicleRun> vehicles, Func<string, WeaponSpread?> spread, GameData? data = null)
        {
            Catalog c = new() { _data = data };
            foreach (VehicleRun v in vehicles)
                c.Add(v.Model, spread);
            return c;
        }

        /// <summary>The class id of a vehicle's model (its <c>appearance</c> for the brain).</summary>
        public int ClassOf(VehicleModel model) => _classOf.GetValueOrDefault((model.TypeName, model.Faction), -1);

        /// <summary>The manifest id of a gun weapon by its weapons.lua name.</summary>
        public int ItemOf(string weapon) => _itemOf.GetValueOrDefault(weapon, -1);

        private void Add(VehicleModel model, Func<string, WeaponSpread?> spread)
        {
            if (_classOf.ContainsKey((model.TypeName, model.Faction)))
                return;
            VehicleData data = model.Data;
            int id = Vehicles.Count;
            _classOf[(model.TypeName, model.Faction)] = id;
            VehicleSpec spec = new()
            {
                Id = id,
                Class = data.IsStationary ? "emplacement" : "wheeled",
                Moves = !data.IsStationary,
                Health = data.MaxHitpoints ?? 0,
                ReachM = data.IsStationary ? EmplacementReach : GroundReach,
                // Its handling, for a bot at the wheel (BotDrive).
                Drive = data.IsStationary || !data.Seats.Any(s => s.IsDriver) ? null : BotDrive.SpecOf(model),
            };
            Dictionary<(int Turret, float Facing), int> gunOf = [];
            for (int seat = 0; seat < data.Seats.Count; seat++)
            {
                VehicleSeatData s = data.Seats[seat];
                SeatSpec entry;
                if (s.IsDriver)
                    entry = new SeatSpec { Role = "driver", Mode = "drive" };
                else if (s.IsGunner)
                {
                    int? gun = null;
                    if (TurretOf(data, seat) is { } turret && Aimable(data, seat))
                    {
                        // A side gunport is its own gun: its arc is about its own facing (SeatYawOffset).
                        (int, float) key = (s.TurretIndex!.Value, s.SeatYawOffset ?? 0);
                        if (!gunOf.TryGetValue(key, out int g))
                        {
                            g = spec.Guns.Count;
                            gunOf[key] = g;
                            spec.Guns.Add(Gun(turret, spread, s));
                        }
                        gun = g;
                    }
                    entry = new SeatSpec { Role = "gunner", Mode = "turret", Gun = gun };
                }
                else
                    entry = new SeatSpec { Role = "passenger", Mode = "ride" };
                // A ground vehicle's driver and gunner are inside its armour: only the vehicle can be
                // hurt [owner, 2026-11-30]. A bunker's gunner shows through the slit.
                entry.Shielded = !data.IsStationary && (s.IsDriver || s.IsGunner);
                // Runs of alike seats in one entry, as the protocol allows.
                if (spec.Seats.Count > 0 && spec.Seats[^1] is { } last && last.Role == entry.Role && last.Mode == entry.Mode && last.Gun == entry.Gun && entry.Role == "passenger")
                    last.Count++;
                else
                    spec.Seats.Add(entry);
            }
            Vehicles.Add(spec);
        }

        private GameData? _data;

        /// <summary>Whether a gun weapon's bullet gets through the lightest vehicle armour (its vehicle damage above the rating) [data].</summary>
        private bool HurtsVehicles(string weapon)
        {
            if (_data is null || _data.Vehicles.ArmorTypes.Count == 0
                || _data.Items.FindByName(weapon)?.Details?.Ammo is not { } ammo || _data.Ammo.FindHitscan(ammo)?.Damage is not { } damage)
                return false;
            return damage.Vehicle > _data.Vehicles.ArmorTypes.Min(a => a.Rating);
        }

        private GunSpec Gun(VehicleTurretData turret, Func<string, WeaponSpread?> spread, VehicleSeatData seat)
        {
            // Weapon1 only: the bunker's rocket (Weapon2) waits until vehicles are targets.
            string weapon = turret.Weapon1 ?? "";
            if (!_itemOf.TryGetValue(weapon, out int item))
            {
                item = ItemBase + _itemOf.Count;
                _itemOf[weapon] = item;
                _weaponOf[item] = weapon;
                float refire = spread(weapon)?.RefireTime ?? 0.1f;
                Items.Add(new ItemSpec { Id = item, Class = "lmg", Fire = "auto", Mag = 250, RoundsPerS = 1f / MathF.Max(0.01f, refire), RangeM = [0, Range],
                    Targets = HurtsVehicles(weapon) ? ["person", "vehicle"] : null });
            }
            return new GunSpec
            {
                Items = [item],
                YawDeg = YawArcDeg(turret, seat),
                PitchDeg = PitchDeg(turret),
                ShotsToOverheat = turret.ShotsToOverheat ?? 0,
                CoolS = turret.TimeToCool ?? 0,
                OverheatS = turret.OverheatTime ?? 0,
            };
        }
    }

    /// <summary>The turret of a seat, or null.</summary>
    public static VehicleTurretData? TurretOf(VehicleData data, int seat) =>
        seat >= 0 && seat < data.Seats.Count && data.Seats[seat].TurretIndex is { } t && data.Turrets is { } turrets && t < turrets.Count ? turrets[t] : null;

    /// <summary>"lo hi" as two numbers, or null.</summary>
    public static (float Lo, float Hi)? Limits(string? text) =>
        text?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [string a, string b]
            && float.TryParse(a, System.Globalization.CultureInfo.InvariantCulture, out float lo)
            && float.TryParse(b, System.Globalization.CultureInfo.InvariantCulture, out float hi) ? (lo, hi) : null;

    /// <summary>
    /// Whether a gun seat has numbers a bot can aim by: a gun that turns all
    /// the way round, or a gunport whose facing the seat data gives
    /// (SeatYawOffset, with the turret's yaw limits about it).
    /// </summary>
    public static bool Aimable(VehicleData data, int seat) =>
        TurretOf(data, seat) is { } turret && (AllRound(turret) || data.Seats[seat].SeatYawOffset is not null);

    /// <summary>
    /// A gunport's yaw arc in the brain's degrees about the vehicle's facing
    /// (counter-clockwise positive): MAG's facing and limits grow toward the
    /// model's +X, which is clockwise for the brain, so both change sign.
    /// Null for a gun that turns all the way round.
    /// </summary>
    public static float[]? YawArcDeg(VehicleTurretData turret, VehicleSeatData seat)
    {
        if (AllRound(turret) || seat.SeatYawOffset is not { } facing || Limits(turret.YawLimits) is not { } yaw)
            return null;
        float centre = -BotMath.Wrap(facing * MathF.PI / 180f) * 180f / MathF.PI;
        return [centre - yaw.Hi * 180f / MathF.PI, centre - yaw.Lo * 180f / MathF.PI];
    }

    /// <summary>A gunport's place in the vehicle's frame (MAG axes), or null.</summary>
    public static Vector3? SeatOffset(VehicleSeatData seat) =>
        seat.SeatPosOffset?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [string x, string y, string z]
            && float.TryParse(x, System.Globalization.CultureInfo.InvariantCulture, out float fx)
            && float.TryParse(y, System.Globalization.CultureInfo.InvariantCulture, out float fy)
            && float.TryParse(z, System.Globalization.CultureInfo.InvariantCulture, out float fz) ? new Vector3(fx, fy, fz) : null;

    /// <summary>A gunner's eye above its seat's place, metres [guess].</summary>
    public const float GunportEye = 0.7f;

    /// <summary>A turret whose yaw limits are "0 0": read as turning all the way round [guess].</summary>
    public static bool AllRound(VehicleTurretData turret) => Limits(turret.YawLimits) is not { } yaw || (yaw.Lo == 0 && yaw.Hi == 0);

    /// <summary>
    /// The gun's pitch arc in the brain's degrees (up positive). MAG's limits
    /// are radians with negative read as up [guess: an APC main gun's "-1 0.2"
    /// as 57° down and 11° up is implausible, the other way round is not; it
    /// is the same open question as the character's pitch, M4].
    /// </summary>
    public static float[] PitchDeg(VehicleTurretData turret) =>
        Limits(turret.PitchLimits) is { } p ? [-p.Hi * 180f / MathF.PI, -p.Lo * 180f / MathF.PI] : [-30f, 30f];

    /// <summary>The control mode a seat gives a bot: a gun the brain has numbers for, else a ride.</summary>
    public static ControlMode ModeOf(VehicleData data, int seat) =>
        seat < 0 || seat >= data.Seats.Count ? ControlMode.Ride
        : data.Seats[seat].IsDriver && !data.IsStationary ? ControlMode.Drive // BotDrive: the server moves it for a bot
        : data.Seats[seat].IsGunner && Aimable(data, seat) ? ControlMode.Turret : ControlMode.Ride;

    /// <summary>The brain's yaw (radians, 0 along +x, counter-clockwise) a vehicle faces: its model's +Z turned by its rotation.</summary>
    public static float BrainYaw(Quaternion rotation)
    {
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, rotation);
        return MathF.Atan2(forward.Z, forward.X);
    }

    // ---- heat ---------------------------------------------------------------

    /// <summary>
    /// One tick of a gun's heat [guess at how MAG combines its numbers]: each
    /// shot adds 1/ShotsToOverheat; once it has not fired for a moment the heat
    /// drains from full to cold in TimeToCool; full heat locks it for
    /// OverheatTime. True when the gun may fire now.
    /// </summary>
    public static bool CanFire(ref float heat, ref float lockedFor, float sinceShot, float refire, VehicleTurretData turret, float dt)
    {
        if (lockedFor > 0)
        {
            lockedFor -= dt;
            if (lockedFor <= 0)
                heat = 0;
            return false;
        }
        if (sinceShot > MathF.Max(0.2f, 2f * refire))
            heat = MathF.Max(0, heat - dt / MathF.Max(0.1f, turret.TimeToCool ?? 2f));
        return true;
    }

    /// <summary>A shot's heat; true when it locked the gun.</summary>
    public static bool Fired(ref float heat, ref float lockedFor, VehicleTurretData turret)
    {
        if (turret.ShotsToOverheat is not > 0)
            return false;
        heat += 1f / turret.ShotsToOverheat.Value;
        if (heat < 1f - 1e-4f) // the last shot locks it, whatever the float sum makes of it
            return false;
        heat = 1f;
        lockedFor = turret.OverheatTime ?? 5f;
        return true;
    }

    /// <summary>The heat byte of the agent record (BotBrain's <see cref="TurretHeat"/>).</summary>
    public static ulong HeatByte(float heat, float lockedFor) =>
        lockedFor > 0 ? TurretHeat.Locked : (ulong)Math.Clamp((int)(heat * 254f), 0, 254);

    // ---- the turret's fields ------------------------------------------------

    /// <summary>
    /// The turret's yaw as a gunner's client would report it [guess
    /// throughout: that the first float is the yaw is itself a guess
    /// (TurretObject); taken as radians, relative to the vehicle, in MAG's
    /// sense of turning (0 along the vehicle, growing toward its +X); a
    /// gunport's about its own facing, as its yaw limits are].
    /// </summary>
    public static float MagYaw(float gunBrainYaw, float vehicleBrainYaw, float seatFacingDeg = 0) =>
        BotMath.Wrap(vehicleBrainYaw - gunBrainYaw - seatFacingDeg * MathF.PI / 180f);

    /// <summary>The turret's pitch as reported [guess: radians, negative up, as the limits are read].</summary>
    public static float MagPitch(float gunBrainPitch) => -gunBrainPitch;

    /// <summary>FloatPacker(whole, fraction) with a sign bit, as a position's signed axis is written (sign, whole, fraction) [C].</summary>
    public static void WriteSigned(ZipperBitWriter writer, float value, int wholeBits, int fractionBits)
    {
        float magnitude = MathF.Min(MathF.Abs(value), (1 << wholeBits) - 1f / (1 << fractionBits));
        uint whole = (uint)magnitude;
        uint fraction = (uint)MathF.Round((magnitude - whole) * (1 << fractionBits));
        if (fraction == 1u << fractionBits)
        {
            whole++;
            fraction = 0;
        }
        writer.WriteBool(value < 0);
        writer.WriteBits(whole, wholeBits);
        writer.WriteBits(fraction, fractionBits);
    }
}
