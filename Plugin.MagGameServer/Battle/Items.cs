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

    /// <summary>
    /// Each PMC's armory (armory.zpr's equipment lists as items.py flattened
    /// them): what a soldier of the PMC may carry, with the level it shows
    /// from and, in 2.12, its Supply Depot price, loadout cost and group; in
    /// 1.00 its loadout cost ("cost") and no price.
    /// </summary>
    [JsonPropertyName("armory")]
    public List<ItemArmoryFaction> Armory { get; init; } = [];

    /// <summary>Gear a PlayStation Store voucher gives (pre-order bonuses), by product region.</summary>
    [JsonPropertyName("entitledGear")]
    public Dictionary<string, List<ItemEntitlement>> EntitledGear { get; init; } = [];

    /// <summary>The armory of a PMC (Valor, Raven, SVER = 0, 1, 2), or null.</summary>
    public ItemArmoryFaction? ArmoryOf(int faction) => Armory.FirstOrDefault(a => a.Faction == faction);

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

    /// <summary>kAttachTypeExtendedMagazine in mag-items.json enums.ATTACH_TYPE.</summary>
    private const int AttachTypeExtendedMagazine = 7;

    /// <summary>Whether <paramref name="itemId"/> is an extended-magazine attachment.</summary>
    public bool IsExtendedMagazine(int itemId) => Find(itemId)?.Details?.AttachType == AttachTypeExtendedMagazine;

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

    /// <summary>The localisation key of its name (WEAPON_M4A1, CHARACTER_VALOR_Forest_Solid...); null for some.</summary>
    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    /// <summary>Its availableItems bit (<c>id &amp; 0x3ff</c>).</summary>
    [JsonPropertyName("bit")]
    public int Bit { get; init; }

    /// <summary>ITEM_TYPE: weapon 0, simple 1, attachment 2, active 3, passive 4, armour 5, uniform 6.</summary>
    [JsonPropertyName("itemType")]
    public int ItemType { get; init; }

    /// <summary>The armory slot (mag-items.json armorySlots: PrimaryWeapon, Sidearm, Heavy, Gear, ApparelHead, ApparelFace, Uniform, Armor, Sight, Magazine, Firepoint, Underbarrel); null for none.</summary>
    [JsonPropertyName("armorySlot")]
    public int? ArmorySlot { get; init; }

    /// <summary>The ItemSlots it may fill [guess: from its armory slot by name; agrees with every default kit].</summary>
    [JsonPropertyName("itemSlots")]
    public List<int> ItemSlots { get; init; } = [];

    /// <summary>The ItemSlots it fills in the default kits.</summary>
    [JsonPropertyName("defaultKitSlots")]
    public List<int> DefaultKitSlots { get; init; } = [];

    /// <summary>Its PMC (0, 1, 2), or null for every PMC.</summary>
    [JsonPropertyName("faction")]
    public int? Faction { get; init; }

    /// <summary>True for a vehicle's or a turret's weapon.</summary>
    [JsonPropertyName("vehicleFaction")]
    public bool? VehicleFaction { get; init; }
}

/// <summary>One PMC's armory.</summary>
public sealed class ItemArmoryFaction
{
    [JsonPropertyName("faction")]
    public int Faction { get; init; }

    [JsonPropertyName("class")]
    public int Class { get; init; }

    [JsonPropertyName("equipment")]
    public List<ItemArmoryEntry> Equipment { get; init; } = [];
}

/// <summary>One armory equipment_list entry, as mag-items.json has it.</summary>
public sealed class ItemArmoryEntry
{
    [JsonPropertyName("item")]
    public int Item { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    /// <summary>The level the Supply Depot shows it from (0 for all in 1.00).</summary>
    [JsonPropertyName("level")]
    public int Level { get; init; }

    /// <summary>2.12: its price in CP; 0 for an item every soldier has.</summary>
    [JsonPropertyName("price")]
    public int? Price { get; init; }

    /// <summary>2.12: its weight against the loadout budget (34).</summary>
    [JsonPropertyName("loadoutCost")]
    public int? LoadoutCost { get; init; }

    /// <summary>1.00: its weight against the loadout budget (3400).</summary>
    [JsonPropertyName("cost")]
    public int? Cost { get; init; }

    [JsonPropertyName("economyType")]
    public int? EconomyType { get; init; }

    /// <summary>2.12: the item whose purchase gives this one too.</summary>
    [JsonPropertyName("groupParent")]
    public string? GroupParent { get; init; }

    /// <summary>Its weight against the loadout budget in either build.</summary>
    public int BudgetCost => LoadoutCost ?? Cost ?? 0;
}

/// <summary>A voucher's gear.</summary>
public sealed class ItemEntitlement
{
    [JsonPropertyName("entitlementId")]
    public string EntitlementId { get; init; } = "";

    [JsonPropertyName("items")]
    public List<int> Items { get; init; } = [];
}

public sealed class ItemDetails
{
    /// <summary>A weapon's ammo id (projectileammo.lua / hitscanammo.lua).</summary>
    [JsonPropertyName("ammo")]
    public string? Ammo { get; init; }

    /// <summary>A weapon's category (weapons.lua; a WEAPON_CATEGORY number, see <see cref="Items.CategoryOf"/>).</summary>
    [JsonPropertyName("category")]
    public int? Category { get; init; }

    /// <summary>Rounds per magazine and optional extended-mag capacity (weapons.lua).</summary>
    [JsonPropertyName("magazineCapacity")]
    public int? MagazineCapacity { get; init; }

    [JsonPropertyName("extendedMagazineCapacity")]
    public int? ExtendedMagazineCapacity { get; init; }

    /// <summary>Attachment kind (attachments.lua; 7 = kAttachTypeExtendedMagazine).</summary>
    [JsonPropertyName("attachType")]
    public int? AttachType { get; init; }

    /// <summary>A weapon's magazines at spawn (weapons.lua): a grenade's or mine's count, a launcher's rockets.</summary>
    [JsonPropertyName("initialMagazineCount")]
    public int? InitialMagazineCount { get; init; }

    /// <summary>An active item's uses and the seconds between them (active_items.lua).</summary>
    [JsonPropertyName("maxUses")]
    public int? MaxUses { get; init; }

    [JsonPropertyName("cooldownTime")]
    public float? CooldownTime { get; init; }

    /// <summary>A weapon's attachments, by item name: what may hang on it (weapons.lua).</summary>
    [JsonPropertyName("attachments")]
    public List<string>? Attachments { get; init; }

    /// <summary>The sight it must carry unless another fits (its iron sights or default scope).</summary>
    [JsonPropertyName("requiredSight")]
    public string? RequiredSight { get; init; }

    [JsonPropertyName("requiredUnderbarrel")]
    public string? RequiredUnderbarrel { get; init; }

    /// <summary>Armour: light 1, light improved 2, medium 3, medium improved 4, heavy 5, heavy improved 6.</summary>
    [JsonPropertyName("armorType")]
    public int? ArmorType { get; init; }

    /// <summary>A uniform: the armour it is worn over.</summary>
    [JsonPropertyName("armorDependency")]
    public string? ArmorDependency { get; init; }

    /// <summary>Headgear and facewear: the armour it fits; empty for any.</summary>
    [JsonPropertyName("validArmor")]
    public List<string>? ValidArmor { get; init; }

    /// <summary>ACTIVE_ITEM_TYPE: medkit 0, repair kit 1, first aid 2, turret scrambler 3, heavy ammo pack 4.</summary>
    [JsonPropertyName("activeItemType")]
    public int? ActiveItemType { get; init; }

    /// <summary>PASSIVE_ITEM_TYPE: motion tracker 0, acoustic locator 1, satellite jammer 2, explosive detector 3, light ammo pack 4.</summary>
    [JsonPropertyName("passiveItemType")]
    public int? PassiveItemType { get; init; }

    /// <summary>The character attach point (CHAR_ATTACH_TYPE): 6 head, 7 face for apparel.</summary>
    [JsonPropertyName("characterAttachType")]
    public int? CharacterAttachType { get; init; }
}
