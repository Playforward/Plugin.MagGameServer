using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>Running characters over (NetMessageVehicle): the vehicle's speed from its driver's updates, and the damage at a speed.</summary>
public sealed class VehicleCollisionTests
{
    /// <summary>
    /// Below 7 m/s nothing; above, 35 a metre per second over it, so about
    /// 10 m/s kills an unskilled soldier outright. A teammate takes the
    /// rules' half, at most 50; Cow Catcher lowers the threshold and adds
    /// damage; impact resistance takes some off.
    /// </summary>
    [Fact]
    public void A_vehicle_hurts_by_its_speed_over_the_threshold_and_spares_teammates_most_of_it()
    {
        Assert.Equal(0f, MagGameComponent.CollisionDamage(6.9f, 0, 0, 0, false, 0.5f));
        Assert.Equal(35f, MagGameComponent.CollisionDamage(8f, 0, 0, 0, false, 0.5f), 3);
        Assert.Equal(105f, MagGameComponent.CollisionDamage(10f, 0, 0, 0, false, 0.5f), 3);
        Assert.Equal(17.5f, MagGameComponent.CollisionDamage(8f, 0, 0, 0, true, 0.5f), 3);
        Assert.Equal(50f, MagGameComponent.CollisionDamage(20f, 0, 0, 0, true, 0.5f), 3);
        Assert.Equal(35f * 1.6f * 1.19f, MagGameComponent.CollisionDamage(8f, -0.6f, 0.19f, 0, false, 0.5f), 3);
        Assert.Equal(35f * 0.9f, MagGameComponent.CollisionDamage(8f, 0, 0, -0.1f, false, 0.5f), 3);
    }

    /// <summary>The speed is the distance between the driver's last two positions over the time between them; a long silence starts it from rest.</summary>
    [Fact]
    public void A_vehicles_speed_comes_from_its_drivers_position_updates()
    {
        GameData data = GameData.For(MagClientVersion.Patch212);
        int[] factions = [0, 1];
        VehicleRun vehicle = Vehicles.ForLevel("mag_canal_final", data.Vehicles, t => factions[t], _ => true).First(v => !v.Model.Data.IsStationary);
        SpawnPosition start = vehicle.Position;
        vehicle.MovedTo(start, 1000);
        Assert.Equal(0f, vehicle.Speed);
        vehicle.MovedTo(new SpawnPosition(start.X + 1.2f, start.Y, start.Z), 1100);
        Assert.Equal(12f, vehicle.Speed, 2);
        vehicle.MovedTo(new SpawnPosition(start.X + 1.21f, start.Y, start.Z), 1110); // too soon to measure: the speed stands
        Assert.Equal(12f, vehicle.Speed, 2);
        vehicle.MovedTo(new SpawnPosition(start.X + 5f, start.Y, start.Z), 4000);
        Assert.Equal(0f, vehicle.Speed);
    }
}

/// <summary>Who spawns into a vehicle: bunkers by their properties, APCs by the SpawnPointAPC point they park on.</summary>
public sealed class VehicleSpawnTests
{
    /// <summary>
    /// Interdiction's APCs stand on SpawnPointAPC points and are spawned
    /// into, though their properties say IsSpawningVehicle false; a bunker is
    /// by its properties; other vehicles are not.
    /// </summary>
    [Fact]
    public void Apcs_on_their_spawn_points_and_bunkers_are_spawned_into_and_nothing_else()
    {
        GameData data = GameData.For(MagClientVersion.Patch212);
        int[] factions = [0, 1];
        IReadOnlyList<VehicleRun> sver = Vehicles.ForLevel("mag_interdiction_sver_final", data.Vehicles, t => factions[t], _ => true);
        List<VehicleRun> apcs = [.. sver.Where(v => SpawnPoints.Info("mag_interdiction_sver_final", v.SpawnPoint)?.TypeName == MagGameComponent.ApcSpawnType)];
        Assert.NotEmpty(apcs);
        Assert.All(apcs, v => Assert.True(MagGameComponent.SpawnsInto("mag_interdiction_sver_final", v)));
        Assert.All(apcs, v => Assert.NotEqual(true, v.Model.Data.IsSpawningVehicle));
        IReadOnlyList<VehicleRun> canal = Vehicles.ForLevel("mag_canal_final", data.Vehicles, t => factions[t], _ => true);
        Assert.Contains(canal, v => v.Model.Data.IsStationary && MagGameComponent.SpawnsInto("mag_canal_final", v));
        Assert.Contains(canal, v => !v.Model.Data.IsStationary && !MagGameComponent.SpawnsInto("mag_canal_final", v));
    }
}
