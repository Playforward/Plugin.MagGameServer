using System.Numerics;
using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>Bots at MAG's guns (BotTurret, BotGame): what the brain is told about the guns, and the gun's own numbers.</summary>
public sealed class BotTurretTests
{
    private static GameData Data212 => GameData.For(MagClientVersion.Patch212);

    private static bool CanPlace212(VehicleData vehicle) =>
        vehicle.NetClass is { } netClass && Data212.NetFields.Vehicle(netClass) is { } layout && (layout is { Position: not null, Rotation: not null } || vehicle.IsStationary);

    private static BotTurret.Catalog CatalogOf(string level, out IReadOnlyList<VehicleRun> vehicles)
    {
        int[] factions = [0, 1];
        vehicles = Vehicles.ForLevel(level, Data212.Vehicles, t => factions[t], CanPlace212);
        WeaponSpreadTable spreads = WeaponSpreadTable.For(MagClientVersion.Patch212);
        return BotTurret.Catalog.For(vehicles, spreads.Find);
    }

    /// <summary>
    /// Canal's bunkers and APCs, as the brain's manifest has them: a bunker is
    /// a fixed emplacement with one gun all the way round and twelve
    /// passenger seats; an APC has a driver, a main gun all the way round,
    /// three side gunports each with its own arc about its facing (front,
    /// right, left: SeatYawOffset 0, 90, 270 with yaw limits ±0.7 rad, MAG's
    /// facing growing toward the model's +X, which is the brain's clockwise),
    /// and eleven passengers. The guns' arcs, heat and refire are the
    /// game's [data]; only the reading of the pitch sign is a guess.
    /// </summary>
    [Fact]
    public void Bunkers_and_apcs_are_described_by_their_seats_arcs_and_heat()
    {
        BotTurret.Catalog catalog = CatalogOf("mag_canal_final", out IReadOnlyList<VehicleRun> vehicles);
        VehicleRun bunkerRun = vehicles.First(v => v.Model.Data.IsStationary);
        VehicleSpec bunker = catalog.Vehicles[catalog.ClassOf(bunkerRun.Model)];
        Assert.Equal("emplacement", bunker.Class);
        Assert.False(bunker.Moves);
        Assert.Equal(175, bunker.Health);
        Assert.Equal([("gunner", "turret", (int?)0, 1), ("passenger", "ride", null, 12)], bunker.Seats.Select(s => (s.Role, s.Mode, s.Gun, s.Count)));
        GunSpec minigun = Assert.Single(bunker.Guns);
        Assert.Null(minigun.YawDeg);
        Assert.Equal(-26.9f, minigun.PitchDeg[0], 0.1f);   // PitchLimits "-0.72 0.47", negative read as up
        Assert.Equal(41.3f, minigun.PitchDeg[1], 0.1f);
        Assert.Equal(80, minigun.ShotsToOverheat);
        Assert.Equal(2f, minigun.CoolS);
        Assert.Equal(5f, minigun.OverheatS);
        ItemSpec weapon = catalog.Items.Single(i => i.Id == minigun.Items[0]);
        Assert.Equal(1f / 0.065f, weapon.RoundsPerS, 0.01f);  // weapons.lua refire_time 0.065
        Assert.Equal([0f, 300f], weapon.RangeM);

        VehicleRun apcRun = vehicles.First(v => v.Model.TypeName == "APC");
        VehicleSpec apc = catalog.Vehicles[catalog.ClassOf(apcRun.Model)];
        Assert.True(apc.Moves);
        Assert.Equal(["driver", "gunner", "gunner", "gunner", "gunner", "passenger"], apc.Seats.Select(s => s.Role));
        Assert.Equal(0, apc.Seats[1].Gun);
        Assert.Equal([1, 2, 3], apc.Seats.Skip(2).Take(3).Select(s => s.Gun ?? -1));
        Assert.Null(apc.Guns[0].YawDeg);
        Assert.Equal(-40.1f, apc.Guns[1].YawDeg![0], 0.2f);   // the front port: 0 ± 40°
        Assert.Equal(40.1f, apc.Guns[1].YawDeg![1], 0.2f);
        Assert.Equal(-130.1f, apc.Guns[2].YawDeg![0], 0.2f);  // the right port (90 in MAG): −90 ± 40° for the brain
        Assert.Equal(-49.9f, apc.Guns[2].YawDeg![1], 0.2f);
        Assert.Equal(49.9f, apc.Guns[3].YawDeg![0], 0.2f);    // the left port (270 in MAG, −90): +90 ± 40°
        Assert.Equal(130.1f, apc.Guns[3].YawDeg![1], 0.2f);
        Assert.Equal(30, apc.Guns[1].ShotsToOverheat);
        Assert.Equal(11, apc.Seats[5].Count);
        Assert.Equal(12, apc.Guns[0].ShotsToOverheat);
        Assert.All(catalog.Items, i => Assert.InRange(i.Id, BotTurret.ItemBase, BotTurret.ItemBase + 40));

        Assert.Equal(ControlMode.Turret, BotTurret.ModeOf(bunkerRun.Model.Data, 0));
        Assert.Equal(ControlMode.Ride, BotTurret.ModeOf(bunkerRun.Model.Data, 5));
        Assert.Equal(ControlMode.Turret, BotTurret.ModeOf(apcRun.Model.Data, 1));
        Assert.Equal(ControlMode.Turret, BotTurret.ModeOf(apcRun.Model.Data, 2));   // a gunport, aimed about its facing
        Assert.Equal(ControlMode.Drive, BotTurret.ModeOf(apcRun.Model.Data, 0));  // the driver's seat: the server drives it for a bot (BotDrive, 2026-11-30)
    }

    /// <summary>The manifest round-trips the wire's JSON, and a level with no vehicles adds nothing.</summary>
    [Fact]
    public void A_level_without_vehicles_adds_nothing_to_the_manifest()
    {
        BotTurret.Catalog none = CatalogOf("mag_sver_sup_final", out _);
        Assert.Empty(none.Vehicles);
        Assert.Empty(none.Items);
        BotTurret.Catalog canal = CatalogOf("mag_canal_final", out _);
        Manifest manifest = Json.Decode<Manifest>(Json.Encode(new Manifest { Vehicles = canal.Vehicles, Items = canal.Items }));
        Assert.Equal(canal.Vehicles.Count, manifest.Vehicles.Count);
        Assert.Equal(canal.Vehicles[0].Guns[0].PitchDeg, manifest.Vehicles[0].Guns[0].PitchDeg);
    }

    /// <summary>
    /// The heat [guess at how MAG combines its numbers]: the bunker's
    /// minigun held down locks on its 80th shot (5.2 s at its refire), stays
    /// locked its 5 s, then fires again; let go a moment, it cools from full
    /// in its 2 s.
    /// </summary>
    [Fact]
    public void A_held_down_gun_locks_on_its_last_shot_and_cools_when_let_go()
    {
        VehicleTurretData minigun = Data212.Vehicles.Find("DefensiveEmplacement", 0)!.Data.Turrets![0];
        const float dt = 1f / 30f, refire = 0.065f;
        float heat = 0, locked = 0, since = 100, cooldown = 0, t = 0;
        int shots = 0;
        float lockedAt = -1;
        for (; t < 8f && lockedAt < 0; t += dt)
        {
            since += dt;
            cooldown -= dt;
            if (!BotTurret.CanFire(ref heat, ref locked, since, refire, minigun, dt) || cooldown > 0)
                continue;
            cooldown = refire;
            since = 0;
            shots++;
            if (BotTurret.Fired(ref heat, ref locked, minigun))
                lockedAt = t;
        }
        Assert.Equal(80, shots);
        Assert.InRange(lockedAt, 5.0f, 5.5f);
        Assert.Equal(TurretHeat.Locked, (byte)BotTurret.HeatByte(heat, locked));
        int lockedTicks = 0;
        while (!BotTurret.CanFire(ref heat, ref locked, since += dt, refire, minigun, dt))
            lockedTicks++;
        Assert.InRange(lockedTicks * dt, 4.9f, 5.1f);

        heat = 1;
        locked = 0;
        since = 0;
        for (int i = 0; i < 6; i++)
            BotTurret.CanFire(ref heat, ref locked, since += dt, refire, minigun, dt); // still firing a moment ago: no cooling yet
        Assert.True(heat > 0.95f, $"heat {heat}");
        for (int i = 0; i < 62; i++)
            BotTurret.CanFire(ref heat, ref locked, since += dt, refire, minigun, dt);
        Assert.Equal(0f, heat, 1e-4f);
        Assert.Equal(0ul, BotTurret.HeatByte(heat, locked));
    }

    /// <summary>
    /// The turret's floats are FloatPacker with a sign bit, as a position's
    /// signed axis: sign, whole, fraction [C]; the yaw (3, 7), the pitch (1, 8).
    /// </summary>
    [Fact]
    public void The_turrets_floats_are_sign_whole_and_fraction()
    {
        ZipperBitWriter writer = new();
        BotTurret.WriteSigned(writer, -1.5f, 3, 7);
        BotTurret.WriteSigned(writer, 0.25f, 1, 8);
        BotTurret.WriteSigned(writer, 9f, 3, 7); // past the range: held at the most it can say
        ZipperBitReader r = new(writer.ToArray());
        Assert.True(r.ReadBool());
        Assert.Equal(1ul, r.ReadBits(3));
        Assert.Equal(64ul, r.ReadBits(7));
        Assert.False(r.ReadBool());
        Assert.Equal(0ul, r.ReadBits(1));
        Assert.Equal(64ul, r.ReadBits(8));
        Assert.False(r.ReadBool());
        Assert.Equal(7ul, r.ReadBits(3));
        Assert.Equal(127ul, r.ReadBits(7));
    }

    /// <summary>A vehicle's facing for the brain: a spawn point's yaw a turns the model's +Z, as a character's yaw (BotMath): π/2 − a.</summary>
    [Fact]
    public void A_vehicles_facing_follows_its_rotation_as_a_characters_yaw()
    {
        foreach (float a in new[] { 0f, 30f, 90f, 200f })
        {
            float yaw = BotTurret.BrainYaw(Vehicles.RotationOf(new Vector3(0, a, 0)));
            Assert.Equal(0f, BotMath.Wrap(yaw - (MathF.PI / 2 - a * MathF.PI / 180f)), 1e-4f);
        }
        // The gun's yaw relative to the vehicle: 0 along it, growing the way MAG's yaw grows [guess].
        Assert.Equal(0f, BotTurret.MagYaw(1f, 1f), 1e-6f);
        Assert.Equal(0.5f, BotTurret.MagYaw(0.5f, 1f), 1e-6f);
        Assert.Equal(-0.3f, BotTurret.MagPitch(0.3f), 1e-6f);
    }
}
