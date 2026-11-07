using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's character classes per PMC, generated from the disc's
/// scripts/character_class.zpr by <c>tools/re/characterclasses.py</c> and
/// embedded as <c>Data/mag-character-classes.json</c>.
/// </summary>
public sealed class CharacterClasses
{


    [JsonPropertyName("classes")]
    public List<CharacterClassInfo> Classes { get; init; } = [];

    public CharacterClassInfo? Find(int faction, int characterClass) =>
        Classes.FirstOrDefault(c => c.Faction == faction && c.Class == characterClass);

    /// <summary>The CharacterClassType number of a class, by its name in character_class.zpr (without the prefix).</summary>
    public int IdOf(string name) =>
        Classes.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))?.Class
        ?? throw new InvalidOperationException($"no character class {name} in this build's table");

    /// <summary>The class soldiers play in battle (CharacterClassTypeMAG: 21 in both builds).</summary>
    public int Mag => IdOf(MagName);

    public const string MagName = "MAG", MagTrainingName = "MagTraining";

}

/// <summary>One CharacterClassInfo: the PMC (FactionType), the CharacterClassType and its base health.</summary>
public sealed class CharacterClassInfo
{
    [JsonPropertyName("faction")]
    public int Faction { get; init; }

    [JsonPropertyName("class")]
    public int Class { get; init; }

    /// <summary>The CharacterClassType's name without its prefix ("MAG", "MagTraining").</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    /// <summary>Health before skills (kCharModHealth raises it).</summary>
    [JsonPropertyName("health")]
    public float Health { get; init; }

    /// <summary>
    /// The class's InventoryList: its default kits, each the 22 loadout slots
    /// in ItemSlot order with item ids as the client numbers them (0x4b9944),
    /// 0xFFFF where a slot is empty.
    /// </summary>
    [JsonPropertyName("defaultLoadouts")]
    public List<ushort[]> DefaultLoadouts { get; init; } = [];
}
