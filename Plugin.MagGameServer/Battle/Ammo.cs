using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's ammo, generated from the disc's projectileammo.lua and
/// hitscanammo.lua by <c>tools/re/ammo.py</c> and embedded as
/// <c>Data/mag-ammo.json</c>. Property names are the files'.
/// </summary>
public sealed class Ammo
{


    [JsonPropertyName("projectile")]
    public AmmoList<ProjectileAmmo> Projectile { get; init; } = new();

    public ProjectileAmmo? FindProjectile(string id) => Projectile.Ammo.FirstOrDefault(a => a.Id == id);

    /// <summary>The bullets (hitscanammo.lua).</summary>
    [JsonPropertyName("hitscan")]
    public AmmoList<HitscanAmmo> Hitscan { get; init; } = new();

    public HitscanAmmo? FindHitscan(string id) => Hitscan.Ammo.FirstOrDefault(a => a.Id == id);

}

public sealed class AmmoList<T>
{
    [JsonPropertyName("ammo")]
    public List<T> Ammo { get; init; } = [];
}

/// <summary>A ProjectileAmmoData entry (grenades, rockets, launched rounds).</summary>
public sealed class ProjectileAmmo
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    /// <summary>Speed when thrown or fired, m/s.</summary>
    [JsonPropertyName("launch_velocity")]
    public float LaunchVelocity { get; init; }

    /// <summary>Fuse, s (detonation_strategy kWepDetonationStrategyTimer).</summary>
    [JsonPropertyName("detonation_timer")]
    public float DetonationTimer { get; init; }

    [JsonPropertyName("detonation_strategy")]
    public string DetonationStrategy { get; init; } = "";

    /// <summary>kWepPropulsionStrategy Thrown, or RocketStraight, RocketDumb or RocketGuided.</summary>
    [JsonPropertyName("propulsion_strategy")]
    public string PropulsionStrategy { get; init; } = "";

    /// <summary>The longest it can fly, s.</summary>
    [JsonPropertyName("m_fLifetimeMax")]
    public float? LifetimeMax { get; init; }

    /// <summary>How far a rocket goes before it blows up by itself, m.</summary>
    [JsonPropertyName("rocketAutoExplodeDistance")]
    public float? AutoExplodeDistance { get; init; }

    /// <summary>Goes off when it touches something (rockets, launched rounds), not on a fuse.</summary>
    [JsonIgnore]
    public bool DetonatesOnImpact => DetonationStrategy == "kWepDetonationStrategyImpact";

    /// <summary>Set off later by its owner (charges, mines), not by flying.</summary>
    [JsonIgnore]
    public bool DetonatesOnTrigger => DetonationStrategy == "kWepDetonationStrategyTrigger";

    /// <summary>Flies under power, in a line; anything else falls.</summary>
    [JsonIgnore]
    public bool IsRocket => PropulsionStrategy.StartsWith("kWepPropulsionStrategyRocket", StringComparison.Ordinal);

    /// <summary>How long a cloud lasts, or a flash blinds, s (smoke and gas 30, flash 10).</summary>
    [JsonPropertyName("m_fDuration")]
    public float? Duration { get; init; }

    /// <summary>Degrees the throw is lifted above the aim.</summary>
    [JsonPropertyName("m_fLoftAngle")]
    public float LoftAngle { get; init; }

    [JsonPropertyName("full_damage_radius")]
    public float FullDamageRadius { get; init; }

    [JsonPropertyName("half_damage_radius")]
    public float HalfDamageRadius { get; init; }

    [JsonPropertyName("m_fTriggerRadius")]
    public float? TriggerRadius { get; init; }

    [JsonPropertyName("m_fTriggerHeight")]
    public float? TriggerHeight { get; init; }

    [JsonPropertyName("m_eTriggerType")]
    public string? TriggerType { get; init; }

    [JsonPropertyName("damage")]
    public AmmoDamage? Damage { get; init; }
}

/// <summary>An ammo's damage block: base damage per target kind, armour pierce and reduction.</summary>
public sealed class AmmoDamage
{
    [JsonPropertyName("character")]
    public float Character { get; init; }

    [JsonPropertyName("characterAPierce")]
    public float CharacterArmorPierce { get; init; }

    [JsonPropertyName("characterARedux")]
    public float CharacterArmorReduction { get; init; }

    [JsonPropertyName("vehicle")]
    public float Vehicle { get; init; }
}

/// <summary>A HitscanAmmoData entry (bullets).</summary>
public sealed class HitscanAmmo
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("damage")]
    public AmmoDamage? Damage { get; init; }
}
