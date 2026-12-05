using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Bots at the wheel (BotBrain's <c>drive</c> mode, V2 "simple driving",
/// 2026-11-30): the handling the brain is told and the server moves a
/// bot-driven vehicle by. MAG's clients simulate the vehicle their own
/// player drives and send where it is; a bot has no client, so the server
/// moves the vehicle itself on the level's navigation mesh
/// (<see cref="GroundVehicle"/>, the kinematic model the sandbox uses too) and
/// sends its position, rotation and throttle as a driver's client would.
/// </summary>
internal static class BotDrive
{
    /// <summary>
    /// A ground vehicle's handling. APCs: cruise 15 m/s, tightest turn 8 m,
    /// 50 deg/s, measured from the owner's own APC driving in three live
    /// recordings (2026-11-29/30: speed p90 13.5-15.2 m/s, turn radius p10
    /// 7.0-7.9 m, yaw rate p90 47-51 deg/s). Reverse, acceleration and brake
    /// [guess]. Trucks and transports: their .zpr Transmission_TopSpeed is 40
    /// against the APCs' 30 and MaxSteeringAngle 35 against 25-30, so 20 m/s
    /// and 6 m [guess: scaled from the APC]. The hull from the .zpr's
    /// WheelPhantomRadiusDimensions read as half width and half length
    /// [guess], every ground vehicle's (2026-12-05: the Cougar transport, the
    /// Kangaroo and the Maultier had none and took a 5.2 m fallback), plus
    /// <see cref="BodyOverhangM"/> of length. The same numbers are in RE-Work's
    /// vehiclesfile.py for the sandbox.
    /// </summary>
    public static DriveSpec SpecOf(VehicleModel model)
    {
        bool apc = model.TypeName.Equals("APC", StringComparison.OrdinalIgnoreCase);
        (float width, float length) = model.Data.Zrb switch
        {
            "vehicle_stryker" => (3.0f, 6.3f),
            "vehicle_mrav" => (3.3f, 6.8f),
            "vehicle_btr80" => (3.0f, 7.0f),
            "vehicle_hmmwv" => (2.7f, 4.2f),
            "vehicle_fennek" => (2.9f, 5.4f),
            "vehicle_panhard" => (2.5f, 5.26f),
            // The Acquisition transport (VEHICLE_Prowler): a Cougar cab with a cargo container. Its wheel box is the cab's
            // 5.4 m; the transport objective's own shape at its start is 10.3 m long (Subpen, 2026-12-05: a bot stood
            // inside the container, and on Voz one was driven into a shed with the container sticking out) [data: the
            // shape; guess: that it is the vehicle's length]. Width: the wheel box's.
            "vehicle_cougar" => (2.6f, 10.3f - BodyOverhangM),
            "vehicle_kangaroo" => (2.7f, 6.2f),
            "vehicle_maultier" => (2.6f, 6.8f),
            _ => apc ? (3.0f, 6.5f) : (2.6f, 5.4f),
        };
        length += BodyOverhangM;
        return new DriveSpec
        {
            TopSpeedMs = apc ? 15 : 20,
            ReverseSpeedMs = 5,
            AccelMs2 = apc ? 3 : 4,
            BrakeMs2 = 6,
            TurnRadiusM = apc ? 8 : 6,
            MaxYawDegS = apc ? 50 : 60,
            LengthM = length,
            WidthM = width,
        };
    }

    /// <summary>
    /// The body's length past the wheel box: a real Stryker is 7.0 m against its
    /// 6.3 m box, an HMMWV 4.9 against 4.2 (widths are within the box). Without it a
    /// bot drove Voz's Cougar transport into a shed gap the real one does not fit,
    /// wedging it so no person could drive it out (the owner, 2026-12-05) [guess:
    /// the same for every vehicle].
    /// </summary>
    public const float BodyOverhangM = 0.7f;

    public static GroundVehicle.Handling HandlingOf(DriveSpec d) =>
        new(d.TopSpeedMs, d.ReverseSpeedMs, d.AccelMs2, d.BrakeMs2, d.TurnRadiusM, d.MaxYawDegS * MathF.PI / 180f, d.LengthM / 2, d.WidthM / 2);

    /// <summary>
    /// A vehicle's rotation from the brain's yaw, the hull's pitch (nose up
    /// positive) and roll (right side down positive): its model's +Z turned to
    /// face along the yaw, as <see cref="BotTurret.BrainYaw"/> reads it back
    /// (the owner's driving: that yaw lies along the direction of travel,
    /// median 0°, 2026-11-30). Pitch: in people's own vehicles the model's +Z
    /// rises with the climb (225 of 225 samples climbing over 4°, the server's
    /// relays of 2026-11-05/06) [measured]. The model's +X is its right side
    /// (yaw 0 puts it to the brain's −y, the right of a hull facing +x), so a
    /// right side down is a turn of −roll about +Z; until 2026-12-01 it was
    /// +roll, and hulls leaned into side slopes instead of with them.
    /// </summary>
    public static Quaternion RotationOf(float brainYaw, float pitch, float roll)
    {
        Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2 - brainYaw);
        // In the model's own frame: nose up is a turn about -X (+Z toward +Y); right side down about -Z.
        Quaternion tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -pitch) * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -roll);
        return Quaternion.Normalize(turn * tilt);
    }

    /// <summary>How far above its Placement_Y_Offset over the ground a person's client holds a ground vehicle, metres [measured: the owner's Stryker on Valor, median 1.07 against 1.0].</summary>
    public const float RideAboveOffset = 0.07f;

    /// <summary>How often a bot-driven vehicle's place goes to the clients, in body ticks (30 Hz): 15 a second [guess: the owner's client rate is not read].</summary>
    public const int ReplicateEvery = 2;

    /// <summary>A vehicle driven forward this far from its spawn point draws respawns at its point [guess].</summary>
    public const float ForwardM = 40f;

    /// <summary>The share of respawns that take an APC driven forward while one is, as people chose the spawn nearest the fight [guess]. The sandbox's forward_spawn_share.</summary>
    public const double ForwardShare = 0.6;

    /// <summary>A body pushed out of a hull it stands in, and how long before the same vehicle can hurt the same person again (the client's per-character repeat timer, 0x5fca98, length not read) [guess: 1 s].</summary>
    public const uint StrikeRepeatMs = 1000;
}
