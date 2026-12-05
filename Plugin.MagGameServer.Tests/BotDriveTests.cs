using System.Numerics;
using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>Bots at the wheel (BotDrive, BotGame.Drive.cs): what the brain is told, and what the clients are sent.</summary>
public sealed class BotDriveTests
{
    private static GameData Data212 => GameData.For(MagClientVersion.Patch212);

    private static BotTurret.Catalog CatalogOf(string level, out IReadOnlyList<VehicleRun> vehicles)
    {
        int[] factions = [0, 1];
        vehicles = Vehicles.ForLevel(level, Data212.Vehicles, t => factions[t],
            v => v.NetClass is { } c && Data212.NetFields.Vehicle(c) is { } layout && (layout is { Position: not null, Rotation: not null } || v.IsStationary));
        return BotTurret.Catalog.For(vehicles, WeaponSpreadTable.For(MagClientVersion.Patch212).Find);
    }

    /// <summary>
    /// Interdiction's APCs come with the handling measured from the owner's
    /// driving (15 m/s, 8 m turns), and their driver's seat is the drive mode;
    /// Canal's bunkers drive nowhere and its trucks are quicker and tighter.
    /// </summary>
    [Fact]
    public void An_apc_is_described_with_its_handling_and_its_drivers_seat_drives()
    {
        BotTurret.Catalog catalog = CatalogOf("mag_interdiction_sver_final", out IReadOnlyList<VehicleRun> vehicles);
        VehicleRun apcRun = vehicles.First(v => v.Model.TypeName == "APC");
        VehicleSpec apc = catalog.Vehicles[catalog.ClassOf(apcRun.Model)];
        Assert.NotNull(apc.Drive);
        Assert.Equal(15f, apc.Drive!.TopSpeedMs);
        Assert.Equal(8f, apc.Drive.TurnRadiusM);
        Assert.InRange(apc.Drive.WidthM, 2.5f, 3.5f);
        Assert.InRange(apc.Drive.LengthM, 6f, 7.5f);
        Assert.Equal(ControlMode.Drive, BotTurret.ModeOf(apcRun.Model.Data, 0));
        Assert.Equal("driver", apc.Seats[0].Role);

        catalog = CatalogOf("mag_canal_final", out vehicles);
        VehicleRun bunker = vehicles.First(v => v.Model.Data.IsStationary);
        Assert.Null(catalog.Vehicles[catalog.ClassOf(bunker.Model)].Drive);
        VehicleRun truck = vehicles.First(v => v.Model.TypeName == "Truck");
        DriveSpec truckDrive = catalog.Vehicles[catalog.ClassOf(truck.Model)].Drive!;
        Assert.True(truckDrive.TopSpeedMs > 15f && truckDrive.TurnRadiusM < 8f);
    }

    /// <summary>
    /// A bot-driven vehicle's rotation reads back as the yaw it was driven
    /// at, the way the server reads a person's vehicle (checked against the
    /// owner's driving: that yaw lies along the direction of travel). A nose
    /// up pitch lifts the model's front (people's own vehicles do so going
    /// uphill), and a right side down lowers the model's +X, its right.
    /// </summary>
    [Fact]
    public void A_driven_vehicles_rotation_reads_back_as_its_yaw()
    {
        foreach (float yaw in new[] { 0f, 0.7f, -2.1f, 3f })
        {
            Quaternion q = BotDrive.RotationOf(yaw, 0, 0);
            Assert.Equal(0f, BotMath.Wrap(BotTurret.BrainYaw(q) - yaw), 1e-4f);
            Assert.Equal(1f, q.Length(), 1e-4f);
        }
        Vector3 nose = Vector3.Transform(Vector3.UnitZ, BotDrive.RotationOf(0.4f, 0.2f, 0));
        Assert.True(nose.Y > 0.15f, $"nose {nose}");
        Assert.Equal(0f, BotMath.Wrap(MathF.Atan2(nose.Z, nose.X) - 0.4f), 1e-3f);
        // Right side down: the model's +X (its right, the brain's right of the facing) drops.
        foreach (float yaw in new[] { 0f, 1.2f, -2.5f })
        {
            Vector3 right = Vector3.Transform(Vector3.UnitX, BotDrive.RotationOf(yaw, 0, 0.2f));
            Vector3 brainRight = BotMath.ToBrain(right);
            Assert.True(right.Y < -0.15f, $"right side {right}");
            Vector2 facing = new(MathF.Cos(yaw), MathF.Sin(yaw));
            Assert.True(Vector2.Dot(new Vector2(brainRight.X, brainRight.Y), new Vector2(facing.Y, -facing.X)) > 0.9f, $"+X is the right: {brainRight}");
        }
    }

    /// <summary>The throttle goes out packed as a client packs it (sign, 1-bit whole, 8-bit fraction: ThrottleBits wide).</summary>
    [Fact]
    public void The_throttle_goes_out_packed_as_a_drivers_client_packs_it()
    {
        ZipperBitWriter writer = new();
        BotTurret.WriteSigned(writer, 0.5f, 1, 8);
        BotTurret.WriteSigned(writer, -1f, 1, 8);
        ZipperBitReader r = new(writer.ToArray());
        Assert.Equal((0ul << 9) | (0ul << 8) | 128ul, (ulong)VehicleObject.ReadThrottle(r));
        Assert.Equal((1ul << 9) | (1ul << 8) | 0ul, (ulong)VehicleObject.ReadThrottle(r));
    }

    /// <summary>
    /// Voz's Acquisition transports (the Prowler: a Cougar cab and a container)
    /// are driven with their own hull, 2.6 m wide (the wheel box) and 10.3 m long
    /// (the transport objective's shape), so a bot does not drive one into a gap
    /// the real one does not fit, nor stand inside its container (the owner, 2026-12-05).
    /// </summary>
    [Fact]
    public void A_transport_is_driven_with_its_own_hull()
    {
        BotTurret.Catalog catalog = CatalogOf("mag_voz_final", out IReadOnlyList<VehicleRun> vehicles);
        VehicleRun transport = vehicles.First(v => v.Model.Data.Zrb == "vehicle_cougar");
        DriveSpec drive = catalog.Vehicles[catalog.ClassOf(transport.Model)].Drive!;
        Assert.Equal(2.6f, drive.WidthM, 2);
        Assert.Equal(10.3f, drive.LengthM, 2); // the transport objective's shape, container and all
    }
}
