using System.Numerics;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Only with <c>MagSettings.ReplicateProjectiles</c> (BotBrain
/// WO-v2-equipment E0b, 2026-11-22): every grenade and rocket the server
/// flies, people's and bots', is also a NetObjectProjectile on every console
/// but the thrower's (<see cref="ProjectileObject"/>): made when thrown, moved
/// about ten times a second as it flies, set off where it goes off (state 2:
/// the consoles play its explosion, smoke or flash), and taken away
/// <see cref="ProjectileObject.LingerMs"/> later, as the thrower's console
/// does with its own. It sits at the thrower's character index
/// (<see cref="ProjectileSlots"/>), so it never takes a person's own slot.
/// </summary>
public sealed partial class MagGameComponent
{
    private static readonly string[] ProjectileClasses = ["NetObjectProjectile0", "NetObjectProjectile1", "NetObjectProjectile2", "NetObjectProjectile3"];
    /// <summary>How often a flying projectile's position goes out, ms (characters' updates go about this often).</summary>
    private const uint ProjectileMoveMs = 100;
    private readonly Dictionary<MagGame, ProjectileSlots> _projectileSlots = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<MagGame, uint> _projectilesMovedAt = new(ReferenceEqualityComparer.Instance);

    /// <summary>How many of NetObjectProjectile0–3 this build has, in order (0 when off).</summary>
    private int ProjectilePools =>
        settings.ReplicateProjectiles ? ProjectileClasses.TakeWhile(c => data.NetFields.Classes.ContainsKey(c) && types.TryIdOf(c) is not null).Count() : 0;

    private bool ProjectilesOn => ProjectilePools > 0;

    private ProjectileSlots SlotsOf(MagGame game)
    {
        lock (_projectileSlots)
        {
            if (!_projectileSlots.TryGetValue(game, out ProjectileSlots? slots))
                _projectileSlots[game] = slots = new ProjectileSlots(ProjectilePools);
            return slots;
        }
    }

    /// <summary>
    /// Shows a new projectile to every console but the thrower's (which drew
    /// its own: sent there too, a person saw every grenade and rocket of
    /// theirs twice, live 2026-12-01); its <see cref="ProjectileSlot.Code"/>,
    /// or -1 when off or the thrower has one in flight in every pool.
    /// </summary>
    private int ShowProjectile(MagGame game, string ammoId, Vector3 at, Quaternion rotation, MagReservation thrower)
    {
        if (!ProjectilesOn || SlotsOf(game).Take(thrower.CharacterIndex, thrower) is not { } slot)
            return -1;
        uint token = ProjectileObject.TokenOf(ammoId);
        int count = data.NetFields.Classes[ProjectileClasses[slot.Pool]].Count;
        SpawnPosition position = new(at.X, at.Y, at.Z);
        ToEveryoneProjectile(game, slot, f => ProjectileObject.WriteCreate(f, count, token, FieldUpdateHeader.ServerPeer, position, rotation), $"projectile {ammoId} (token 0x{token:X8})");
        return slot.Code;
    }

    /// <summary>Sends the position of every projectile in flight, about ten times a second.</summary>
    private void MoveProjectiles(MagGame game)
    {
        if (!ProjectilesOn)
            return;
        uint now = server.Now;
        lock (_projectilesMovedAt)
        {
            if (_projectilesMovedAt.TryGetValue(game, out uint last) && now - last < ProjectileMoveMs)
                return;
            _projectilesMovedAt[game] = now;
        }
        foreach (PendingGrenade grenade in game.Grenades)
        {
            if (grenade.Replica < 0 || grenade.Thrown is not { } thrown)
                continue;
            Vector3 at = Grenades.PositionAt(thrown, grenade.Ammo, grenade.Ground, unchecked(now - grenade.ThrownAt) / 1000f);
            MoveProjectile(game, grenade.Replica, at);
        }
        foreach (PendingRocket rocket in game.Rockets)
        {
            if (rocket.Replica >= 0)
                MoveProjectile(game, rocket.Replica, rocket.At(unchecked(now - rocket.FiredAt) / 1000f));
        }
    }

    private void MoveProjectile(MagGame game, int replica, Vector3 at)
    {
        ProjectileSlot slot = ProjectileSlot.FromCode(replica);
        int count = data.NetFields.Classes[ProjectileClasses[slot.Pool]].Count;
        ToEveryoneProjectile(game, slot, f => ProjectileObject.WriteMove(f, count, new SpawnPosition(at.X, at.Y, at.Z)), "projectile moved");
    }

    /// <summary>
    /// It went off at <paramref name="at"/>: the consoles are told (state 2 and
    /// the final position), which plays its explosion; it is taken away and its
    /// slot freed <see cref="ProjectileObject.LingerMs"/> later.
    /// </summary>
    private void EndProjectile(MagGame game, int replica, Vector3 at)
    {
        if (replica < 0 || !ProjectilesOn)
            return;
        ProjectileSlot slot = ProjectileSlot.FromCode(replica);
        int count = data.NetFields.Classes[ProjectileClasses[slot.Pool]].Count;
        ToEveryoneProjectile(game, slot, f => ProjectileObject.WriteWentOff(f, count, new SpawnPosition(at.X, at.Y, at.Z)), "projectile went off");
        _later.Add(server.Now + ProjectileObject.LingerMs, () =>
        {
            ToEveryoneProjectile(game, slot, f => ProjectileObject.WriteGone(f, count), "projectile gone");
            SlotsOf(game).Free(slot);
        });
    }

    private void ToEveryoneProjectile(MagGame game, ProjectileSlot slot, Action<FieldWriter> fields, string what)
    {
        int type = types.IdOf(ProjectileClasses[slot.Pool]);
        MagReservation? thrower = SlotsOf(game).ThrowerOf(slot);
        foreach (MagReservation seat in game.Seats)
        {
            if (seat.Connection is not { } connection || !seat.EnteredGame || ReferenceEquals(seat, thrower))
                continue;
            byte[] update = BuildUpdate(seat, new FieldUpdateBuilder(types).Object(type, (ushort)slot.Index, fields));
            Log.Debug("{Tag} {Connection}: {What} {Class} #{Index}: {Bytes}", Tag, connection, what, ProjectileClasses[slot.Pool], slot.Index, Convert.ToHexString(update));
            Reply(connection, update);
        }
    }
}
