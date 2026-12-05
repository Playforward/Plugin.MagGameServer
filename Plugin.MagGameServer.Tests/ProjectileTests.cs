using System.Numerics;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Tests;

/// <summary>Grenades and rockets as other consoles are shown them (MagGameComponent.Projectiles.cs, ProjectileObject).</summary>
public sealed class ProjectileTests
{
    private static readonly GameData Data = GameData.For(MagClientVersion.Patch212);

    [Fact]
    public void A_projectile_that_went_off_carries_state_2_and_where_it_went_off()
    {
        List<NetField> fields = Data.NetFields.Classes["NetObjectProjectile0"];
        Assert.Equal("u8", fields[ProjectileObject.State].Type);          // the state the client's 0x5bcff0 reads
        Assert.Equal("Vector", fields[ProjectileObject.Position].Type);

        ZipperBitWriter writer = new();
        ProjectileObject.WriteWentOff(new FieldWriter(writer), fields.Count, new SpawnPosition(1, 2, 3));
        ZipperBitReader r = new(writer.ToArray());
        for (int i = 0; i < fields.Count; i++)
        {
            bool changed = r.ReadBool();
            Assert.Equal(i is ProjectileObject.State or ProjectileObject.Position, changed);
            if (i == ProjectileObject.State)
                Assert.Equal(ProjectileObject.WentOff, r.ReadU8());
            else if (i == ProjectileObject.Position)
                Assert.Equal(new SpawnPosition(1, 2, 3), SpawnPosition.Read(r));
        }
        Assert.Equal(2, ProjectileObject.WentOff);
        Assert.Equal(2000u, ProjectileObject.LingerMs);                  // 0x5b5bc0's 2.0 s
    }

    [Fact]
    public void A_projectile_goes_at_its_throwers_own_index_never_in_someone_elses_slot()
    {
        ProjectileSlots slots = new(4);
        ProjectileSlot bot = slots.Take(7, null)!.Value;
        Assert.Equal(new ProjectileSlot(0, 7), bot);
        Assert.False(slots.InUse(new ProjectileSlot(0, 1)));                 // a person's own slot (character 1) stays free
        // A second one in flight goes to the next pool, at the same index.
        Assert.Equal(new ProjectileSlot(1, 7), slots.Take(7, null));
        Assert.Equal(new ProjectileSlot(2, 7), slots.Take(7, null));
        Assert.Equal(new ProjectileSlot(3, 7), slots.Take(7, null));
        Assert.Null(slots.Take(7, null));                                    // all four pools taken: not shown
        slots.Free(bot);
        Assert.Equal(bot, slots.Take(7, null));
        Assert.Null(slots.Take(256, null));
        Assert.Equal(bot, ProjectileSlot.FromCode(bot.Code));
        Assert.Equal(new ProjectileSlot(3, 255), ProjectileSlot.FromCode(new ProjectileSlot(3, 255).Code));
    }

    [Fact]
    public void Each_projectile_type_has_a_slot_per_character()
    {
        foreach (string name in new[] { "NetObjectProjectile0", "NetObjectProjectile1", "NetObjectProjectile2", "NetObjectProjectile3" })
            Assert.Equal(256, Data.ObjectTypes.Types.Single(t => t.Name == name).Slots);
    }

    [Fact]
    public void A_rocket_aimed_down_at_a_vehicle_reaches_its_hull()
    {
        // 2026-12-01 00:51:54: fired 21° down from 39.85 m at an APC; the floor 1 m under the
        // lowest position stopped it 6.7 m out.
        RocketTarget apc = new(new Vector3(100, 38.5f, 112), 3.5f);
        float floor = Grenades.RocketFloor(38.5f, [apc]);
        Assert.Equal(38.5f - 3.5f - 1, floor, 0.01f);
        Quaternion down = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 21 * MathF.PI / 180);
        FireGrenade fired = new(new Vector3(100, 39.85f, 100), down, Vector3.Zero, 1, 1, 0xffffffff, 0x03800001, 0, 0);
        PendingRocket rocket = Grenades.Launch(fired, Data.Ammo.FindProjectile("rocket_green_dumb")!, null!, 0, floor);
        Vector3? at = rocket.Fly(1, [apc]);
        Assert.NotNull(at);
        Assert.True(Vector3.Distance(at!.Value, apc.Position) <= apc.Radius + 0.1f, $"went off at {at}");
    }
}
