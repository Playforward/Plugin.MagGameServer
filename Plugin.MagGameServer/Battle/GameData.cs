using System.Reflection;
using System.Text.Json;
using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// The game data tables of one client build, embedded side by side as
/// <c>Data/&lt;folder&gt;/mag-*.json</c> (<see cref="MagClientVersion.DataFolder"/>:
/// v100 from 1.00's game.psarc.sdat, v212 from patch 2.12's tpps.psarc.sdat
/// laid over it; generators and commands in docs/GAME-DATA.md). Spawn points
/// and level objects come from the level archives, which the patch did not
/// change, so they are shared (<see cref="SpawnPoints"/>).
/// </summary>
public sealed class GameData
{
    public MagClientVersion Version { get; }
    public GameTypes GameTypes { get; }
    public CharacterClasses CharacterClasses { get; }
    public Items Items { get; }
    public Ammo Ammo { get; }
    /// <summary>The build's replicated object types and update header (from its mage_g.elf).</summary>
    public NetObjectTypes ObjectTypes { get; }
    /// <summary>The build's replicated markup structs (from its mage_g.elf).</summary>
    public NetStructs NetStructs { get; }
    /// <summary>The build's character stat ids (from its mage_g.elf).</summary>
    public CharacterStatTypes CharacterStats { get; }
    /// <summary>The build's net object field lists (from its mage_g.elf).</summary>
    public NetFields NetFields { get; }
    /// <summary>The build's experience awards and heal amounts (from its scripts).</summary>
    public BattleRules BattleRules { get; }
    /// <summary>The build's character states (from its mage_g.elf).</summary>
    public PlayerStates PlayerStates { get; }
    /// <summary>The build's objective states (from its mage_g.elf).</summary>
    public ObjectiveStates ObjectiveStates { get; }
    /// <summary>The build's vehicle types (from its scripts).</summary>
    public VehicleTable Vehicles { get; }
    /// <summary>Medals and ribbons (character_awards.zpr; tools/re/awards.py).</summary>
    public CharacterAwards Awards { get; }

    private GameData(MagClientVersion version)
    {
        Version = version;
        GameTypes = Load<GameTypes>(version, "mag-game-types.json");
        CharacterClasses = Load<CharacterClasses>(version, "mag-character-classes.json");
        Items = Load<Items>(version, "mag-items.json");
        Ammo = Load<Ammo>(version, "mag-ammo.json");
        ObjectTypes = Load<NetObjectTypes>(version, "mag-object-types.json");
        NetStructs = Load<NetStructs>(version, "mag-net-structs.json");
        NetFields = Load<NetFields>(version, "mag-net-fields.json");
        CharacterStats = Load<CharacterStatTypes>(version, "mag-char-stats.json");
        BattleRules = Load<BattleRules>(version, "mag-battle-rules.json");
        PlayerStates = Load<PlayerStates>(version, "mag-player-states.json");
        ObjectiveStates = Load<ObjectiveStates>(version, "mag-objective-states.json");
        Vehicles = Load<VehicleTable>(version, "mag-vehicles.json");
        Awards = Load<CharacterAwards>(version, "mag-awards.json");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, GameData> Loaded = new();

    /// <summary>The tables of <paramref name="version"/>'s game data.</summary>
    public static GameData For(MagClientVersion version) => Loaded.GetOrAdd(version.Protocol, _ => new GameData(version));

    /// <summary>The resource name of one of a build's tables.</summary>
    public static string ResourceName(MagClientVersion version, string file) => $"Plugin.MagGameServer.Data.{version.DataFolder}.{file}";

    private static T Load<T>(MagClientVersion version, string file)
    {
        string name = ResourceName(version, file);
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is not embedded");
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidOperationException($"{name} is empty");
    }
}
