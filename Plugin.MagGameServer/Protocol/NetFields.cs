using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// One build's net object field lists, in wire order, generated from its
/// mage_g.elf by tools/re/netfields.py into Data/&lt;build&gt;/mag-net-fields.json.
/// </summary>
public sealed class NetFields
{
    [JsonPropertyName("classes")]
    public Dictionary<string, List<NetField>> Classes { get; init; } = [];

    /// <summary>MagNetObjectCharacter's fields as roles (<see cref="CharacterFields"/>).</summary>
    [JsonIgnore]
    public CharacterFields Character => _character ??= new CharacterFields(
        Classes.TryGetValue(NetObjectTypes.CharacterClass, out List<NetField>? fields) ? fields
        : throw new InvalidOperationException($"this build's field table has no {NetObjectTypes.CharacterClass}"));

    private CharacterFields? _character;

    /// <summary>NetObjectGameObjective's fields as roles (<see cref="ObjectiveFields"/>).</summary>
    [JsonIgnore]
    public ObjectiveFields Objective => _objective ??= new ObjectiveFields(
        Classes.TryGetValue(NetObjectTypes.ObjectiveClass, out List<NetField>? fields) ? fields
        : throw new InvalidOperationException($"this build's field table has no {NetObjectTypes.ObjectiveClass}"));

    private ObjectiveFields? _objective;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, VehicleFields> _vehicles = new();

    /// <summary>A vehicle class's fields as roles (<see cref="VehicleFields"/>); null if the table doesn't list the class.</summary>
    public VehicleFields? Vehicle(string className) =>
        Classes.TryGetValue(className, out List<NetField>? fields) ? _vehicles.GetOrAdd(className, _ => new VehicleFields(fields)) : null;

    /// <summary>NetObjectTurret's fields, or null in a build without it (1.00).</summary>
    public TurretFields? Turret => _turret ??= Classes.TryGetValue(NetObjectTypes.TurretClass, out List<NetField>? fields) ? new TurretFields(fields) : null;
    private TurretFields? _turret;
}

/// <summary>One registered field: its index (wire position), its type (u8, u16, bool, ranged_int&lt;a,b&gt; or the class name) and whether it's a markup struct.</summary>
public sealed record NetField(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("markup")] bool Markup,
    [property: JsonPropertyName("registeredAt")] string RegisteredAt);

/// <summary>
/// The character's fields by role, found by type in the build's list, so
/// the writers follow each build's numbering. Fields 0–14 are the same in
/// 1.00 (22 fields) and 2.12 (23); 2.12 adds a bool at 15, so its inventory
/// fields are 16–18, not 15–17 [C]. Writing 1.00's numbering to 2.12, the
/// respawn update's inventory landed on the new bool and the client's update
/// reader (0x140a6c) ran off the end of the message (crash at 0x140fcc,
/// 2026-11-01).
/// </summary>
public sealed class CharacterFields(IReadOnlyList<NetField> fields)
{
    public IReadOnlyList<NetField> Fields { get; } = fields;
    public int Count => Fields.Count;

    /// <summary>NetDataCharacterInfo, markup.</summary>
    public int Info => Only("NetDataCharacterInfo");
    /// <summary>NetCharacterStateData, owned by the player's client.</summary>
    public int State => Only("NetCharacterStateData");
    /// <summary>The "Object::Position" markup (an SMath::Vector).</summary>
    public int Position => Only("Vector");
    /// <summary>The u8 spawn pitch, registered right after the position.</summary>
    public int Pitch => Fields[Position + 1].Type == "u8" ? Position + 1 : throw new InvalidOperationException("no u8 pitch after the position");
    /// <summary>
    /// ranged_int&lt;0,1023&gt;: the character's yaw (heading) in 1024ths of a turn
    /// (see <see cref="CharacterSpawn.YawSteps"/>).
    /// </summary>
    public int Yaw => Only("ranged_int<0,1023>");
    /// <summary>
    /// ranged_int&lt;0,127&gt;: the spawn point the player has picked, as the
    /// server accepted it. SimCharacter::SetSpawnPointID (1.00 0x7cce2c, run
    /// for every CharacterSpawnSelection) checks the pick, falls back to an
    /// unblocked point, and ends by setting this field (0x4360e4, net object
    /// +0x464; above 127 becomes 0) [C]. The deploy screen's preview shows
    /// it: never sent, it stayed 0, the attackers' first point, on both
    /// teams' consoles (live, 2026-11-03).
    /// </summary>
    public int SpawnPointId => Only("ranged_int<0,127>");
    /// <summary>The width of a ranged_int&lt;min,max&gt; field: ceil(log2(max - min + 1)) bits, as netstructs.py counts them.</summary>
    public int RangedBits(int index)
    {
        string type = TypeOf(index);
        if (!type.StartsWith("ranged_int<", StringComparison.Ordinal))
            throw new InvalidOperationException($"field {index} is {type}, not a ranged_int");
        string[] range = type["ranged_int<".Length..^1].Split(',');
        long span = long.Parse(range[1]) - long.Parse(range[0]) + 1;
        return Math.Max(1, (int)Math.Ceiling(Math.Log2(span)));
    }
    /// <summary>NetDataMAGDamageModel, owned by the server.</summary>
    public int DamageModel => Only("NetDataMAGDamageModel");
    /// <summary>NullFieldData owned by the server: the respawn event.</summary>
    public int Respawn => Only("NullFieldData");
    /// <summary>The five loadouts, the current inventory and its handle, owned by the server.</summary>
    public int InventoryArray => Only("NetCharacterInventoryArray");
    public int Inventory => Only("NetCharacterInventory");
    public int InventoryHandle => Only("NetInventoryHandle");
    /// <summary>MagNetCharacterRecordSkills, owned by the server: the soldier's skill words (<see cref="CharacterObject.WriteSkills"/>).</summary>
    public int Skills => Only("MagNetCharacterRecordSkills");
    /// <summary>
    /// NetDataMagInfo (2.12 field 19, markup, owned by the server): the soldier's
    /// level, specialty and so on (<see cref="MagInfo"/>); null in a build without it.
    /// </summary>
    public int? MagInfo => Fields.SingleOrDefault(f => f.Type == "NetDataMagInfo")?.Index;
    /// <summary>
    /// 2.12: the u8 registered right after NetDataMagInfo (field 20, +0x844,
    /// value +0x85d, setter 0x714e8c): the leadership level a member inherits
    /// from a leader near it (1 squad, 2 platoon, 3 OIC); null without it.
    /// </summary>
    public int? InheritedLeadership => MagInfo is { } i && i + 1 < Fields.Count && Fields[i + 1].Type == "u8" ? i + 1 : null;
    /// <summary>The two NetInventoryItem fields the client sends, in order.</summary>
    public IReadOnlyList<int> Items => [.. Fields.Where(f => f.Type == "NetInventoryItem").Select(f => f.Index)];

    public string TypeOf(int index) => Fields[index].Type;

    private int Only(string type) =>
        Fields.SingleOrDefault(f => f.Type == type)?.Index
        ?? throw new InvalidOperationException($"the character has no single {type} field in this build");
}
