using System.Numerics;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetObjectProjectile0–3 (2.12 types 17–20) and NetObjectMine (type 4): a
/// grenade, rocket or mine other consoles draw (BotBrain WO-v2-equipment
/// E0b). Fields [C] (registration 0x3c0268, mine 0x3c7940; object offsets in
/// brackets): bool active, u16 owner, u16 update rate (+0xfc, the helper
/// 0xd1d558), u8 state (+0x130, value +0x149), Token (+0x160, value +0x17c),
/// Vector (+0x1a0), Quat (+0x200), u32 (+0x260, value +0x27c).
/// <list type="bullet">
/// <item>The client queues each new one and builds a GOProjectile in the
/// world (0x5b0844, 0x5bb964 → 0x5b6458) [C]; it skips one whose owner is
/// itself (0x5bba44) [C].</item>
/// <item>The state is the projectile's life: 0 flying, 1 (a remote one does
/// nothing with it: GOProjectile slot 0xf4 is empty), 2 went off; the setter
/// 0x3bd2f8 turns anything above 2 into 0 [C]. The owner's console writes its
/// projectile's state into it each frame (0x5b0084); a remote console
/// (GOProjectile::Update 0x5bcff0) that reads 2 waits until its smoothed
/// position reaches the last one sent (the interpolator's "arrived" bit,
/// +0x1a0 bit 63, set by 0xb5402c) and then calls slot 0xec, the explosion
/// (0x5bde58: the effect, AIEventExplosion, the camera shake) [C]. Taking it
/// away (active false) without that is why nobody saw anyone else's
/// explosions or smoke until 2026-12-01.</item>
/// <item>The owner's console lets its projectile linger 2 s after it went off
/// (0x5b5bc0 sets state 2 and +0x1bc = 2.0; 0x5c0cdc counts it down, then
/// slot 0xb4, 0x5b5d9c, which only sets state 5) [C]: <see cref="LingerMs"/>.
/// It never deletes it itself. The console's "object removed" listener
/// (0x4730b0, registered by 0x45d944) does: when a NetObjectProjectile whose
/// owner is the console's own peer (+0x52 = NetObjectManager +0x95d6) goes
/// inactive, it destroys the local projectile of that pool (entity
/// 0x18800000 + pool &lt;&lt; 24) [C]. Each pool has one local slot, so a thrower
/// that is never sent its own projectile and then its removal can throw
/// four times a match (one per pool), and never again (live 2026-12-13 and
/// 2026-12-14) [C, log]. <see cref="WriteOwned"/>.</item>
/// <item>The token is sent as crc32 of the lowercased ammo id, as vehicle
/// tokens are of their type name [C]; it shows the right model live. The
/// u32 is the projectile's +0x80, copied to the net object while the console
/// owns it [C], meaning unknown; sent as 0.</item>
/// </list>
/// Only with <c>MagSettings.ReplicateProjectiles</c>.
/// </summary>
public static class ProjectileObject
{
    public const int Active = 0, Owner = 1, State = 3, Token = 4, Position = 5, Rotation = 6;

    /// <summary>Field 3's value once it has gone off.</summary>
    public const byte WentOff = 2;

    /// <summary>How long after going off the owner's console keeps it, ms (0x5b5bc0's 2.0) [C].</summary>
    public const uint LingerMs = 2000;

    private static void Write(FieldWriter fields, int count, Dictionary<int, Action<FieldWriter>> values)
    {
        for (int i = 0; i < count; i++)
        {
            if (values.TryGetValue(i, out Action<FieldWriter>? write))
                write(fields);
            else
                fields.Unchanged();
        }
    }

    /// <summary>Makes it: active, its owner (the thrower's peer for a person's, the server's for a bot's), what it is, where and which way.</summary>
    public static void WriteCreate(FieldWriter fields, int count, uint token, ushort owner, SpawnPosition at, Quaternion rotation) =>
        Write(fields, count, new()
        {
            [Active] = f => f.Bool(true),
            [Owner] = f => f.U16(owner),
            [Token] = f => f.Value(w => w.WriteU32(token)),
            [Position] = f => f.Value(at.Write),
            [Rotation] = f => f.Value(w => VehicleObject.WriteRotation(w, rotation)),
        });

    /// <summary>
    /// The thrower's own copy: active, owned by the thrower's peer
    /// (<see cref="FireGrenade.OwnerPeer"/>). Its console builds nothing for an
    /// object it owns (0x5bba44 only clears the changed flags), and its local
    /// projectile picks it up by pool and index (0x5b0084). It goes when
    /// <see cref="WriteGone"/> comes, which destroys that local projectile
    /// (0x4730b0) and frees the pool for the next throw.
    /// </summary>
    public static void WriteOwned(FieldWriter fields, int count, ushort owner) =>
        Write(fields, count, new()
        {
            [Active] = f => f.Bool(true),
            [Owner] = f => f.U16(owner),
        });

    /// <summary>Where it is now.</summary>
    public static void WriteMove(FieldWriter fields, int count, SpawnPosition at) =>
        Write(fields, count, new() { [Position] = f => f.Value(at.Write) });

    /// <summary>It went off at <paramref name="at"/>: the consoles fly it there and play its explosion (smoke, flash, blast).</summary>
    public static void WriteWentOff(FieldWriter fields, int count, SpawnPosition at) =>
        Write(fields, count, new()
        {
            [State] = f => f.U8(WentOff),
            [Position] = f => f.Value(at.Write),
        });

    /// <summary>Takes it away (<see cref="LingerMs"/> after it went off).</summary>
    public static void WriteGone(FieldWriter fields, int count) =>
        Write(fields, count, new() { [Active] = f => f.Bool(false) });

    /// <summary>A token: crc32 of the lowercased name (clv.py's token, 0x23c46c [C] for vehicle types).</summary>
    public static uint TokenOf(string name)
    {
        uint crc = 0xffffffff;
        foreach (char ch in name.Replace('\\', '/').ToLowerInvariant())
        {
            crc ^= (byte)ch;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
