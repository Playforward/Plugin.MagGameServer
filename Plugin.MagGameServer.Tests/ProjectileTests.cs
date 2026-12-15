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

    /// <summary>A 2.12 throw as 0x642dac builds it: character 1's handle, its peer, and the pool its console took.</summary>
    [Fact]
    public void A_throw_names_the_consoles_own_pool_peer_and_character()
    {
        ZipperBitWriter w = new();
        foreach (float f in new float[] { 1, 2, 3, 0, 0, 0, 1, 0, 0, 0 })
            w.WriteU32((uint)BitConverter.SingleToInt32Bits(f));
        w.WriteU8(4);                                    // +0x40 item slot
        w.WriteBits(511, FireGrenade.StrengthBits);      // +0x44 strength 1.0
        w.WriteU32(0xffffffff);                          // +0x48
        w.WriteU32(0x03800001);                          // +0x4c the thrower's character handle (0x643120)
        w.WriteU16(1);                                   // +0x50 its own peer, NetObjectManager +0x95d6 (0x642ff0)
        w.WriteU16(2);                                   // +0x52 the pool it took (0x6430d8)
        FireGrenade thrown = FireGrenade.Read(new ZipperBitReader(w.ToArray()));
        Assert.Equal(1, thrown.CharacterIndex);
        Assert.Equal(1, thrown.OwnerPeer);
        Assert.Equal(2, thrown.Pool);
        Assert.True(thrown.ConsoleOwned);
        // The branch that makes no projectile of its own sends the server's peer (0x642d98).
        Assert.False((thrown with { OwnerPeer = FieldUpdateHeader.ServerPeer }).ConsoleOwned);
    }

    /// <summary>
    /// The 2026-12-14 match: four throws (one per pool) and none after, since the
    /// console's own projectiles were never removed. The person's projectile goes
    /// in the pool their console took, marked as theirs, and the slot comes back
    /// for the next throw once removed.
    /// </summary>
    [Fact]
    public void A_persons_projectile_takes_the_pool_their_console_took_and_frees_it()
    {
        ProjectileSlots slots = new(4);
        MagReservation person = new("dyllan500", 1, "dyllan500", 1, 0, DateTime.MaxValue, 0) { Game = null! };
        ProjectileSlot second = slots.TakeConsoles(1, 2, person)!.Value;
        Assert.Equal(new ProjectileSlot(2, 1), second);
        Assert.True(slots.ConsoleOwned(second));
        Assert.Same(person, slots.ThrowerOf(second));
        Assert.Null(slots.TakeConsoles(1, 2, person));                   // held until it is removed
        Assert.Equal(new ProjectileSlot(0, 1), slots.Take(1, person));   // a bot-style take still finds the first free one
        Assert.False(slots.ConsoleOwned(new ProjectileSlot(0, 1)));
        Assert.Null(slots.TakeConsoles(1, 4, person));                   // no fifth pool
        Assert.Null(slots.TakeConsoles(256, 0, person));
        slots.Free(second);
        Assert.False(slots.ConsoleOwned(second));
        Assert.Equal(second, slots.TakeConsoles(1, 2, person));
    }

    /// <summary>The thrower's own copy carries only active and the owner (its peer), so its console builds nothing (0x5bba44) and nothing moves its own projectile (0x5b0084).</summary>
    [Fact]
    public void The_throwers_own_copy_is_active_and_theirs_and_nothing_else()
    {
        List<NetField> fields = Data.NetFields.Classes["NetObjectProjectile1"];
        Assert.Equal("bool", fields[ProjectileObject.Active].Type);
        Assert.Equal("u16", fields[ProjectileObject.Owner].Type);
        ZipperBitWriter writer = new();
        ProjectileObject.WriteOwned(new FieldWriter(writer), fields.Count, 1);
        ZipperBitReader r = new(writer.ToArray());
        Assert.True(r.ReadBool()); Assert.True(r.ReadBool());           // active: true
        Assert.True(r.ReadBool()); Assert.Equal(1, r.ReadU16());        // owner: peer 1
        for (int i = ProjectileObject.Owner + 1; i < fields.Count; i++)
            Assert.False(r.ReadBool());

        writer = new();
        ProjectileObject.WriteGone(new FieldWriter(writer), fields.Count);
        r = new(writer.ToArray());
        Assert.True(r.ReadBool()); Assert.False(r.ReadBool());          // active: false, which removes the console's own (0x4730b0)
        for (int i = ProjectileObject.Owner; i < fields.Count; i++)
            Assert.False(r.ReadBool());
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
