using System.Numerics;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Grenades, rockets and mines as NetObjectProjectile0–3
/// (<see cref="ProjectileObject"/>), at the thrower's character index
/// (<see cref="ProjectileSlots"/>).
/// <list type="bullet">
/// <item>With <c>MagSettings.ReplicateProjectiles</c> (BotBrain
/// WO-v2-equipment E0b, 2026-11-22), every one the server flies, people's
/// and bots', is shown on every console but the thrower's: made when thrown,
/// moved about ten times a second as it flies, set off where it goes off
/// (state 2: the consoles play its explosion, smoke or flash), and taken away
/// <see cref="ProjectileObject.LingerMs"/> later.</item>
/// <item>Always, a person's console that made its own projectile
/// (<see cref="FireGrenade.ConsoleOwned"/>) is sent its own copy, owned by it,
/// in the pool it took, and that copy's removal at the same time. Only that
/// removal destroys the console's local projectile and frees the pool
/// (0x4730b0). Without it, a person could throw four times a match and never
/// again (2026-12-14).</item>
/// </list>
/// </summary>
public sealed partial class MagGameComponent
{
    private static readonly string[] ProjectileClasses = ["NetObjectProjectile0", "NetObjectProjectile1", "NetObjectProjectile2", "NetObjectProjectile3"];
    /// <summary>How often a flying projectile's position goes out, ms (characters' updates go about this often).</summary>
    private const uint ProjectileMoveMs = 100;
    private readonly Dictionary<MagGame, ProjectileSlots> _projectileSlots = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<MagGame, uint> _projectilesMovedAt = new(ReferenceEqualityComparer.Instance);

    /// <summary>How many of NetObjectProjectile0–3 this build has, in order.</summary>
    private int ProjectilePools =>
        ProjectileClasses.TakeWhile(c => data.NetFields.Classes.ContainsKey(c) && types.TryIdOf(c) is not null).Count();

    /// <summary>Whether projectiles are shown to the other consoles (<c>MagSettings.ReplicateProjectiles</c>).</summary>
    private bool ProjectilesOn => settings.ReplicateProjectiles && ProjectilePools > 0;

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
    /// A new projectile: shown to every console but the thrower's (which drew
    /// its own: sent the full object, with the server as owner, a person saw
    /// every grenade and rocket of theirs twice, live 2026-12-01). A person's
    /// console that made its own (<paramref name="thrown"/>) gets its own copy
    /// instead (<see cref="ProjectileObject.WriteOwned"/>). Its
    /// <see cref="ProjectileSlot.Code"/>, or -1 when nothing was made.
    /// </summary>
    /// <param name="thrown">A person's FireGrenade (null for a bot's): the pool, index and peer of the console's own projectile.</param>
    private int ShowProjectile(MagGame game, string ammoId, Vector3 at, Quaternion rotation, MagReservation thrower, FireGrenade? thrown = null)
    {
        if (ProjectilePools == 0)
            return -1;
        bool consoles = thrown is { ConsoleOwned: true } && thrower.Connection is not null;
        if (!consoles && !ProjectilesOn)
            return -1;
        ProjectileSlots slots = SlotsOf(game);
        ProjectileSlot? taken;
        ushort owner = FieldUpdateHeader.ServerPeer;
        if (consoles && thrown is { } own)
        {
            if (own.CharacterIndex != thrower.CharacterIndex)
                Log.Warning("{Tag}: {Account} threw as character {Sent}, but sits as character {Seat}; the console's own slot is the one it named",
                    Tag, thrower.AccountName, own.CharacterIndex, thrower.CharacterIndex);
            owner = own.OwnerPeer;
            taken = slots.TakeConsoles(own.CharacterIndex, own.Pool, thrower);
            if (taken is null)
            {
                // The server still holds the slot the console says is free: show it elsewhere; the console's own pool can't be freed.
                Log.Warning("{Tag}: {Account}'s console took pool {Pool} at {Index}, which the server still holds; its own projectile there won't be removed",
                    Tag, thrower.AccountName, own.Pool, own.CharacterIndex);
                consoles = false;
                owner = FieldUpdateHeader.ServerPeer;
                taken = ProjectilesOn ? slots.Take(thrower.CharacterIndex, thrower) : null;
            }
        }
        else
            taken = slots.Take(thrower.CharacterIndex, thrower);
        if (taken is not { } slot)
            return -1;
        int count = data.NetFields.Classes[ProjectileClasses[slot.Pool]].Count;
        if (ProjectilesOn)
        {
            uint token = ProjectileObject.TokenOf(ammoId);
            SpawnPosition position = new(at.X, at.Y, at.Z);
            ToEveryoneProjectile(game, slot, f => ProjectileObject.WriteCreate(f, count, token, owner, position, rotation), $"projectile {ammoId} (token 0x{token:X8})");
        }
        if (consoles)
            ToThrowerProjectile(game, slot, f => ProjectileObject.WriteOwned(f, count, owner), $"own projectile {ammoId} (owner 0x{owner:X})");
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
        if (replica < 0 || ProjectilePools == 0)
            return;
        ProjectileSlot slot = ProjectileSlot.FromCode(replica);
        int count = data.NetFields.Classes[ProjectileClasses[slot.Pool]].Count;
        if (ProjectilesOn)
            ToEveryoneProjectile(game, slot, f => ProjectileObject.WriteWentOff(f, count, new SpawnPosition(at.X, at.Y, at.Z)), "projectile went off");
        _later.Add(server.Now + ProjectileObject.LingerMs, () => RemoveProjectile(game, slot, count, "projectile gone"));
    }

    /// <summary>Takes it away on every console that has it, the thrower's own copy included (which removes the thrower's own projectile, 0x4730b0), and frees the slot.</summary>
    private void RemoveProjectile(MagGame game, ProjectileSlot slot, int count, string what)
    {
        if (ProjectilesOn)
            ToEveryoneProjectile(game, slot, f => ProjectileObject.WriteGone(f, count), what);
        if (SlotsOf(game).ConsoleOwned(slot))
            ToThrowerProjectile(game, slot, f => ProjectileObject.WriteGone(f, count), $"own {what}");
        SlotsOf(game).Free(slot);
    }

    /// <summary>Removes a replicated projectile immediately without playing a detonation (e.g. an evicted mine).</summary>
    private void HideProjectile(MagGame game, int replica)
    {
        if (replica < 0 || ProjectilePools == 0)
            return;
        ProjectileSlot slot = ProjectileSlot.FromCode(replica);
        RemoveProjectile(game, slot, data.NetFields.Classes[ProjectileClasses[slot.Pool]].Count, "projectile removed");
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

    /// <summary>Sends the thrower's console its own copy of the projectile in <paramref name="slot"/> (create or removal).</summary>
    private void ToThrowerProjectile(MagGame game, ProjectileSlot slot, Action<FieldWriter> fields, string what)
    {
        if (SlotsOf(game).ThrowerOf(slot) is not { Connection: { } connection, EnteredGame: true } thrower)
            return;
        int type = types.IdOf(ProjectileClasses[slot.Pool]);
        byte[] update = BuildUpdate(thrower, new FieldUpdateBuilder(types).Object(type, (ushort)slot.Index, fields));
        Log.Debug("{Tag} {Connection}: {What} {Class} #{Index}: {Bytes}", Tag, connection, what, ProjectileClasses[slot.Pool], slot.Index, Convert.ToHexString(update));
        Reply(connection, update);
    }
}
