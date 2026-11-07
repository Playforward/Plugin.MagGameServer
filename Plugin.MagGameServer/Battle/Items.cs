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
}
