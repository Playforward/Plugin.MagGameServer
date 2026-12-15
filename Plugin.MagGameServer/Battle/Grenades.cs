using System.Numerics;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>A thrown grenade waiting for its fuse.</summary>
/// <param name="ExplodesAt">Game server clock, ms.</param>
/// <param name="Position">Where it explodes.</param>
public sealed record PendingGrenade(uint ExplodesAt, Vector3 Position, ProjectileAmmo Ammo, MagReservation Thrower)
{
    /// <summary>The throw, its ground and when (for the flying object other consoles draw: <see cref="MagGameComponent"/>'s projectiles, experimental).</summary>
    public FireGrenade? Thrown { get; init; }
    public float Ground { get; init; }
    public uint ThrownAt { get; init; }
    /// <summary>Its NetObjectProjectile index while other consoles are shown it; -1 for none.</summary>
    public int Replica { get; set; } = -1;
}

/// <summary>A placed mine or claymore waiting for an enemy character or vehicle to enter its trigger volume.</summary>
public sealed record PendingMine(uint Id, Vector3 Position, Quaternion Orientation, ProjectileAmmo Ammo, MagReservation Owner, uint PlacedAt, uint ArmedAt, int ItemId)
{
    /// <summary>Its NetObjectProjectile index while other consoles are shown it; -1 for none.</summary>
    public int Replica { get; set; } = -1;
}

/// <summary>Something that can stop a rocket: where it is and how far out it is hit.</summary>
public readonly record struct RocketTarget(Vector3 Position, float Radius);

/// <summary>
/// A rocket or launched round in the air. The client never says where one
/// lands, and the server has no level geometry, so it flies through terrain
/// and walls: it stops at a character or vehicle, at <paramref name="Ground"/>,
/// or at the end of its range. Zipper's server flies it in Havok.
/// </summary>
/// <param name="Velocity">m/s; only what isn't a rocket falls.</param>
/// <param name="FiredAt">Game server clock, ms.</param>
/// <param name="Ground">The height it can't go under.</param>
/// <param name="Range">How far it goes, m.</param>
public sealed record PendingRocket(Vector3 From, Vector3 Velocity, uint FiredAt, ProjectileAmmo Ammo, MagReservation Thrower, float Ground, float Range)
{
    private const float Step = 1 / 60f;

    /// <summary>How long it has flown when last checked, s.</summary>
    public float Flown { get; set; }

    /// <summary>Its NetObjectProjectile index while other consoles are shown it; -1 for none (experimental).</summary>
    public int Replica { get; set; } = -1;

    /// <summary>Its position after <paramref name="seconds"/>.</summary>
    public Vector3 At(float seconds) => Ammo.IsRocket
        ? From + Velocity * seconds
        : From + Velocity * seconds + Vector3.UnitY * (-0.5f * Grenades.Gravity * seconds * seconds);

    /// <summary>
    /// Flies it on to <paramref name="now"/> (the clock, s after firing), in
    /// steps short enough not to pass through a target. Returns where it goes
    /// off, or null while it is still flying. A target it started inside
    /// doesn't count: fired from beside a bunker, it hit at once and killed
    /// the firer, as a rocket with no flight did (live, 2026-11-05).
    /// </summary>
    public Vector3? Fly(float now, IEnumerable<RocketTarget> targets)
    {
        RocketTarget[] list = [.. targets.Where(target => Vector3.DistanceSquared(From, target.Position) > target.Radius * target.Radius)];
        for (float t = Flown; t < now; t += Step)
        {
            Vector3 at = At(t);
            if (list.Any(target => Vector3.DistanceSquared(at, target.Position) <= target.Radius * target.Radius))
                return at;
            if (at.Y <= Ground)
                return at with { Y = Ground };
            if (Vector3.Distance(at, From) >= Range)
                return at;
        }
        Flown = now;
        return null;
    }
}

/// <summary>
/// How a thrown grenade flies and how hard it hits, from its ammo data. A
/// first approximation, to be finished (docs/ROADMAP.md):
/// <list type="bullet">
/// <item>The flight is an arc under gravity with no collision except a ground plane at the thrower's feet: Zipper's server flies it in Havok against the level's collision (bounces, walls, slopes), which we don't load yet.</item>
/// <item>The throw direction takes the orientation's +Z as forward [guess], lifted by m_fLoftAngle; gravity is 9.81 m/s² [guess].</item>
/// <item>Damage falls off linearly: full at the centre, half at half_damage_radius, none at full_damage_radius; armour reduces it by characterARedux [guess: the client's formula isn't read yet].</item>
/// </list>
/// </summary>
public static class Grenades
{
    public const float Gravity = 9.81f;
    private const float Step = 1 / 60f;

    /// <summary>
    /// A character's hit size [guess: the capsule isn't read], for rockets
    /// (<see cref="PendingRocket"/>).
    /// </summary>
    public const float CharacterHitRadius = 1;

    /// <summary>The direction of a throw or shot: the orientation's +Z (<see cref="Detonation"/>).</summary>
    public static Vector3 AimOf(FireGrenade thrown) => Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, thrown.Orientation));

    /// <summary>Starts a rocket or launched round: thrown rounds lift by their loft, rockets don't.</summary>
    /// <summary>
    /// The lowest a rocket flies, for want of terrain: 1 m under the firer and
    /// under the bottom of everything it could hit (a target's position less
    /// its hit radius), so shooting down from a height still reaches them.
    /// Until 2026-12-01 the floor went under targets' positions only, which
    /// cut off the lower half of a vehicle's hit ball: a person's rocket aimed
    /// 21° down at an APC went off on that floor 6.7 m out (live, 00:51:54).
    /// </summary>
    public static float RocketFloor(float? firerY, IEnumerable<RocketTarget> targets) =>
        new[] { firerY ?? float.MaxValue }.Concat(targets.Select(t => t.Position.Y - t.Radius)).Min() - 1;

    public static PendingRocket Launch(FireGrenade thrown, ProjectileAmmo ammo, MagReservation thrower, uint now, float ground)
    {
        Vector3 aim = AimOf(thrown);
        Vector3 velocity = (ammo.IsRocket ? aim : Loft(aim, ammo.LoftAngle)) * ammo.LaunchVelocity * (ammo.IsRocket ? 1 : thrown.Strength);
        float range = ammo.AutoExplodeDistance ?? ammo.LaunchVelocity * (ammo.LifetimeMax is > 0 and var life ? life : DefaultLifetime);
        return new PendingRocket(thrown.Position, velocity, now, ammo, thrower, ground, range);
    }

    /// <summary>How long a round with no m_fLifetimeMax flies [guess].</summary>
    private const float DefaultLifetime = 10;

    /// <summary>Where a throw explodes: where it is when the fuse runs out, or where it first reaches the ground (it stays there).</summary>
    public static Vector3 Detonation(FireGrenade thrown, ProjectileAmmo ammo, float groundY)
    {
        Vector3 aim = AimOf(thrown);
        Vector3 velocity = Loft(aim, ammo.LoftAngle) * ammo.LaunchVelocity * thrown.Strength;
        Vector3 position = thrown.Position;
        for (float t = 0; t < ammo.DetonationTimer; t += Step)
        {
            velocity.Y -= Gravity * Step;
            Vector3 next = position + velocity * Step;
            if (next.Y <= groundY)
                return next with { Y = groundY };
            position = next;
        }
        return position;
    }

    /// <summary>Where a throw is <paramref name="seconds"/> after it left the hand: on its arc, or where it came down (it stays there).</summary>
    public static Vector3 PositionAt(FireGrenade thrown, ProjectileAmmo ammo, float groundY, float seconds)
    {
        Vector3 velocity = Loft(AimOf(thrown), ammo.LoftAngle) * ammo.LaunchVelocity * thrown.Strength;
        Vector3 position = thrown.Position;
        for (float t = 0; t < MathF.Min(seconds, ammo.DetonationTimer); t += Step)
        {
            velocity.Y -= Gravity * Step;
            Vector3 next = position + velocity * Step;
            if (next.Y <= groundY)
                return next with { Y = groundY };
            position = next;
        }
        return position;
    }

    /// <summary>The aim lifted by <paramref name="degrees"/> towards straight up.</summary>
    private static Vector3 Loft(Vector3 aim, float degrees)
    {
        Vector3 flat = new(aim.X, 0, aim.Z);
        if (flat.LengthSquared() < 1e-6f)
            return aim;
        float pitch = MathF.Asin(Math.Clamp(aim.Y, -1, 1)) + degrees * MathF.PI / 180;
        return Vector3.Normalize(flat) * MathF.Cos(pitch) + Vector3.UnitY * MathF.Sin(pitch);
    }

    /// <summary>Damage to a character <paramref name="distance"/> metres from the explosion.</summary>
    public static float Damage(ProjectileAmmo ammo, float distance) =>
        ammo.Damage is { } damage ? damage.Character * Falloff(ammo.FullDamageRadius, ammo.HalfDamageRadius, distance) * (1 - damage.CharacterArmorReduction) : 0;

    /// <summary>Damage to a vehicle before its armour, <paramref name="distance"/> metres from its hull (<see cref="VehicleArmor.Reduce"/>).</summary>
    public static float VehicleDamage(ProjectileAmmo ammo, float distance) =>
        ammo.Damage is { } damage ? damage.Vehicle * Falloff(ammo.FullDamageRadius, ammo.HalfDamageRadius, distance) : 0;

    /// <summary>The share of an explosion's damage at a distance: all of it at the centre, half at the half radius, none at the full radius.</summary>
    public static float Falloff(float fullRadius, float halfRadius, float distance)
    {
        if (distance >= fullRadius)
            return 0;
        float half = Math.Min(halfRadius, fullRadius);
        return distance <= half
            ? 1 - 0.5f * distance / Math.Max(half, 1e-3f)
            : 0.5f * (fullRadius - distance) / Math.Max(fullRadius - half, 1e-3f);
    }
}
