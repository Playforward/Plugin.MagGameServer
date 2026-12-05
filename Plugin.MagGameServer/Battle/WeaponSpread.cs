using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Each gun's spread, from MAG's weapons.lua (Data/&lt;folder&gt;/mag-weapon-spread.json,
/// made by tools/re/weaponspread.py), for the bots' shots. People's shots are
/// their own clients' business.
///
/// The field names are MAG's; how the client turns them into a bullet's
/// direction was not read from its code. Read here as [guess]: a spread level
/// 0..1 that each shot raises by SpreadFire, that falls by SpreadReturn a
/// second, and that moving holds up at SpreadMove (rising at MoveSpreadReturn
/// a second); the cone's full width is cone_width_range min..max at that
/// level, in degrees, times cone_width_rangeScale aiming down the sight
/// (bots always fire that way) and times the gun's sight's own
/// cone_width_rangeScale (attachments.lua: iron sights 0.4, scopes 0.001; the
/// two multiplied); shots land anywhere in the cone, evenly.
/// Read as degrees, an M4A1 at rest is about as tight as the old fixed
/// scatter, so this mostly adds bloom and the cost of moving.
/// </summary>
public sealed class WeaponSpreadTable
{
    [JsonPropertyName("weapons")]
    public Dictionary<string, WeaponSpread> Weapons { get; init; } = [];

    private Dictionary<string, WeaponSpread>? _byName;

    /// <summary>A gun by its server item name, ignoring case; null if it has no cone (or is not a gun).</summary>
    public WeaponSpread? Find(string? itemName) =>
        itemName is null ? null : (_byName ??= new(Weapons, StringComparer.OrdinalIgnoreCase)).GetValueOrDefault(itemName);

    private static readonly ConcurrentDictionary<uint, WeaponSpreadTable> Loaded = new();

    public static WeaponSpreadTable For(MagClientVersion version) => Loaded.GetOrAdd(version.Protocol, _ =>
    {
        string name = GameData.ResourceName(version, "mag-weapon-spread.json");
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is not embedded");
        return JsonSerializer.Deserialize<WeaponSpreadTable>(stream) ?? throw new InvalidOperationException($"{name} is empty");
    });
}

public sealed class WeaponSpread
{
    [JsonPropertyName("item")]
    public string? Item { get; init; }

    /// <summary>Seconds between shots.</summary>
    [JsonPropertyName("refireTime")]
    public float RefireTime { get; init; } = 0.1f;

    [JsonPropertyName("aimConeScale")]
    public float AimConeScale { get; init; } = 1f;

    /// <summary>The required sight's cone_width_rangeScale (attachments.lua): iron sights 0.4 (1.00: 0.3), scopes 0.001.</summary>
    [JsonPropertyName("sightConeScale")]
    public float SightConeScale { get; init; } = 1f;

    [JsonPropertyName("stand")]
    public StanceSpread Stand { get; init; } = new();

    [JsonPropertyName("crouch")]
    public StanceSpread Crouch { get; init; } = new();

    [JsonPropertyName("prone")]
    public StanceSpread Prone { get; init; } = new();

    /// <summary>What a bot with no known gun shoots with: MAG's M4A1, standing.</summary>
    public static readonly WeaponSpread Rifle = new()
    {
        Item = "WEAPON_M4A1",
        RefireTime = 0.095f,
        AimConeScale = 0.8f,
        SightConeScale = 0.4f,
        Stand = new StanceSpread { ConeMin = 1.6f, ConeMax = 2.6f, SpreadFire = 0.1f, SpreadMove = 0.3f, SpreadReturn = 3f, MoveSpreadReturn = 3f },
    };

    /// <summary>The spread level one step on: toward the moving level, or back down. Bots only stand.</summary>
    public float Settle(float spread, float speedFraction, float dt)
    {
        float floor = Stand.SpreadMove * Math.Clamp(speedFraction, 0f, 1f);
        return spread > floor
            ? MathF.Max(floor, spread - Stand.SpreadReturn * dt)
            : MathF.Min(floor, spread + Stand.MoveSpreadReturn * dt);
    }

    /// <summary>After a shot.</summary>
    public float Fired(float spread) => MathF.Min(1f, spread + Stand.SpreadFire);

    /// <summary>Half the cone's width at this spread level, radians.</summary>
    public float HalfAngle(float spread) =>
        0.5f * (Stand.ConeMin + (Stand.ConeMax - Stand.ConeMin) * Math.Clamp(spread, 0f, 1f)) * AimConeScale * SightConeScale * MathF.PI / 180f;

    /// <summary>A shot's direction off the aim, (yaw, pitch) radians, from two even random numbers in [0, 1).</summary>
    public Vector2 Scatter(float spread, float u, float v)
    {
        float radius = HalfAngle(spread) * MathF.Sqrt(u);
        float angle = 2 * MathF.PI * v;
        return new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
    }
}

public sealed class StanceSpread
{
    [JsonPropertyName("coneMin")] public float ConeMin { get; init; }
    [JsonPropertyName("coneMax")] public float ConeMax { get; init; }
    [JsonPropertyName("spreadFire")] public float SpreadFire { get; init; }
    [JsonPropertyName("spreadMove")] public float SpreadMove { get; init; }
    [JsonPropertyName("spreadReturn")] public float SpreadReturn { get; init; }
    [JsonPropertyName("moveSpreadReturn")] public float MoveSpreadReturn { get; init; }
}
