using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's items by the id loadouts carry (0x4b9944, unmasked), generated from
/// the disc's item_list.zpr and the item scripts by <c>tools/re/items.py</c>
/// and embedded as <c>Data/mag-items.json</c> (see docs/GAME-DATA.md).
/// </summary>
public sealed class Items
{


    [JsonPropertyName("items")]
    public List<ItemData> All { get; init; } = [];

    private Dictionary<int, ItemData>? _byId;

    /// <summary>An item by its script name, ignoring case; null if none (turret weapons name theirs in the vehicle's properties).</summary>
    public ItemData? FindByName(string? name) =>
        string.IsNullOrEmpty(name) ? null : All.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));

    public ItemData? Find(int id) => (_byId ??= All.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First())).GetValueOrDefault(id);

    /// <summary>The scripts' enums items.py kept (ITEM_TYPE, WEAPON_CATEGORY, ...): number → name.</summary>
    [JsonPropertyName("enums")]
    public Dictionary<string, Dictionary<string, string>> Enums { get; init; } = [];

    private const string CategoryPrefix = "kWepCategory";

    /// <summary>
    /// A weapon's category without the kWepCategory prefix (AssaultRifle,
    /// SniperRifle, TurretGun, ...), as weapons.lua's category names it; null for
    /// an item that isn't a weapon or an unknown id.
    /// </summary>
    public string? CategoryOf(int itemId) => CategoryName(Find(itemId)?.Details?.Category);

    /// <summary>The category of the weapon that fires <paramref name="ammoId"/> (a grenade's, a rocket's), if one does.</summary>
    public string? CategoryOfAmmo(string? ammoId) => ammoId is null ? null
        : CategoryName(All.FirstOrDefault(i => i.Details is { Category: not null } d && string.Equals(d.Ammo, ammoId, StringComparison.OrdinalIgnoreCase))?.Details?.Category);

    private string? CategoryName(int? category) =>
        category is { } number && Enums.GetValueOrDefault("WEAPON_CATEGORY")?.GetValueOrDefault(number.ToString(System.Globalization.CultureInfo.InvariantCulture)) is { } name
            ? name.StartsWith(CategoryPrefix, StringComparison.Ordinal) ? name[CategoryPrefix.Length..] : name
            : null;

}

public sealed class ItemData
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("details")]
    public ItemDetails? Details { get; init; }
}

public sealed class ItemDetails
{
    /// <summary>A weapon's ammo id (projectileammo.lua / hitscanammo.lua).</summary>
    [JsonPropertyName("ammo")]
    public string? Ammo { get; init; }

    /// <summary>A weapon's category (weapons.lua; a WEAPON_CATEGORY number, see <see cref="Items.CategoryOf"/>).</summary>
    [JsonPropertyName("category")]
    public int? Category { get; init; }

    /// <summary>A weapon's magazines at spawn (weapons.lua): a grenade's or mine's count, a launcher's rockets.</summary>
    [JsonPropertyName("initialMagazineCount")]
    public int? InitialMagazineCount { get; init; }

    /// <summary>An active item's uses and the seconds between them (active_items.lua).</summary>
    [JsonPropertyName("maxUses")]
    public int? MaxUses { get; init; }

    [JsonPropertyName("cooldownTime")]
    public float? CooldownTime { get; init; }
}
