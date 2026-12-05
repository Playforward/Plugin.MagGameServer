namespace Plugin.MagGameServer.Battle;

/// <summary>
/// A shown projectile's place on the consoles: NetObjectProjectile<c>Pool</c>
/// (0–3, net types 17–20) at <c>Index</c>.
/// </summary>
public readonly record struct ProjectileSlot(int Pool, int Index)
{
    /// <summary>As kept in <see cref="PendingGrenade.Replica"/> and <see cref="PendingRocket.Replica"/> (-1 is none).</summary>
    public int Code => Pool << 8 | Index;

    public static ProjectileSlot FromCode(int code) => new(code >> 8, code & 0xff);
}

/// <summary>
/// Which projectile slots a game's server-shown grenades and rockets hold.
/// A console keeps one projectile per character per pool: each of
/// NetObjectProjectile0–3 has 256 slots, one per character [data], and a
/// console about to throw or fire checks that its pool's slot at its own
/// index is free and silently refuses the throw if not (2.12 0x642dac →
/// 0x63e150, from the item's ammo pool bits and a virtual on the item) [C].
/// That index is the thrower's character index [guess: the virtual isn't
/// read; 256 slots for 256 characters]. Until 2026-12-01 the server put every
/// projectile in the lowest free slot of pool 0, so with bots throwing a
/// person's own slot (character 1 on the test server) was often taken and
/// their grenades and rockets "didn't come back" though the count showed.
/// So a projectile goes at its thrower's own index, in the first pool free
/// there, as the thrower's console would put it.
/// </summary>
public sealed class ProjectileSlots(int pools, int slots = 256)
{
    private readonly MagReservation?[,] _throwers = new MagReservation?[pools, slots];
    private readonly bool[,] _used = new bool[pools, slots];

    /// <summary>A slot at <paramref name="index"/> (the thrower's character index) in the first pool free there; null when all are taken.</summary>
    public ProjectileSlot? Take(int index, MagReservation? thrower)
    {
        if (index < 0 || index >= slots)
            return null;
        lock (_used)
        {
            for (int pool = 0; pool < pools; pool++)
            {
                if (_used[pool, index])
                    continue;
                _used[pool, index] = true;
                _throwers[pool, index] = thrower;
                return new ProjectileSlot(pool, index);
            }
        }
        return null;
    }

    /// <summary>Who threw what is in <paramref name="slot"/>: their own console drew it already.</summary>
    public MagReservation? ThrowerOf(ProjectileSlot slot)
    {
        lock (_used)
            return _throwers[slot.Pool, slot.Index];
    }

    public bool InUse(ProjectileSlot slot)
    {
        lock (_used)
            return _used[slot.Pool, slot.Index];
    }

    public void Free(ProjectileSlot slot)
    {
        lock (_used)
        {
            _used[slot.Pool, slot.Index] = false;
            _throwers[slot.Pool, slot.Index] = null;
        }
    }
}
