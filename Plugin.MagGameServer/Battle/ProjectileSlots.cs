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
/// Which projectile slots a game's grenades, rockets and mines hold.
/// Each of NetObjectProjectile0–3 has 256 slots, one per character [data].
/// A console about to throw or fire takes the first pool free for its own
/// character (2.12 0x51c710): free means no local projectile of its own in
/// that pool (entity GOProjectileLocal, type 0x18 + pool, one slot each:
/// registry 0x5670c) and nothing in that pool's net slot at its character
/// index (0x63e150) [C]. If no pool is free, it silently refuses. Until
/// 2026-12-01 the server put every projectile in the lowest free slot of
/// pool 0, so with bots throwing a person's own slot (character 1 on the test
/// server) was often taken. So a projectile goes at its thrower's own index:
/// a person's in the pool their console took (<see cref="FireGrenade.Pool"/>),
/// a bot's in the first pool free there.
/// </summary>
public sealed class ProjectileSlots(int pools, int slots = 256)
{
    private readonly MagReservation?[,] _throwers = new MagReservation?[pools, slots];
    private readonly bool[,] _used = new bool[pools, slots];
    private readonly bool[,] _consoleOwned = new bool[pools, slots];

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

    /// <summary>
    /// The slot a person's console took for its own projectile: <paramref name="pool"/>
    /// at <paramref name="index"/>; null when it is out of range or already held.
    /// The thrower's console is sent its own copy (<see cref="ConsoleOwned"/>).
    /// </summary>
    public ProjectileSlot? TakeConsoles(int index, int pool, MagReservation thrower)
    {
        if (index < 0 || index >= slots || pool < 0 || pool >= pools)
            return null;
        lock (_used)
        {
            if (_used[pool, index])
                return null;
            _used[pool, index] = true;
            _throwers[pool, index] = thrower;
            _consoleOwned[pool, index] = true;
            return new ProjectileSlot(pool, index);
        }
    }

    /// <summary>Whether the thrower's console has its own projectile in <paramref name="slot"/>, and so its own copy of the net object.</summary>
    public bool ConsoleOwned(ProjectileSlot slot)
    {
        lock (_used)
            return _consoleOwned[slot.Pool, slot.Index];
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
            _consoleOwned[slot.Pool, slot.Index] = false;
        }
    }
}
