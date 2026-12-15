using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// The client's character states (kPlayerState, NetCharacterStateData's
/// state) by name, per build, from its mage_g.elf by
/// <c>tools/re/playerstates.py</c> (<c>Data/&lt;build&gt;/mag-player-states.json</c>;
/// 1.00 and 2.12 agree).
/// </summary>
public sealed class PlayerStates
{
    [JsonPropertyName("states")]
    public Dictionary<string, int> States { get; init; } = [];

    /// <summary>The value of the state <paramref name="name"/> (without the kPlayerState prefix).</summary>
    public int IdOf(string name) => States.TryGetValue(name, out int id) ? id : throw new KeyNotFoundException($"no kPlayerState{name} in this build");

    /// <summary>The state's name, for logs; the number if this build has no such state.</summary>
    public string NameOf(int id) => States.FirstOrDefault(s => s.Value == id).Key ?? id.ToString();

    /// <summary>A spawned character on its feet.</summary>
    public int Basic => IdOf("Basic");
    public int Mounted => IdOf("Mounted");
    public int Sprint => States.GetValueOrDefault("Sprint", -1);
    public int Prone => States.GetValueOrDefault("Prone", -1);
    public int DeployedProne => States.GetValueOrDefault("DeployedProne", -1);
    public int DeployedWeapon => States.GetValueOrDefault("DeployedWeapon", -1);
    public int Cover => States.GetValueOrDefault("Cover", -1);
    public int Jumpfall => States.GetValueOrDefault("Jumpfall", -1);
    public int Parachuting => States.GetValueOrDefault("Parachuting", -1);

    /// <summary>The states a character can't take a seat from (2.12 0x687190, a bit mask of Deployed, DeployedWeapon, DeployEntry, Dying and Respawn) [C].</summary>
    public IReadOnlySet<int> CantMount => _cantMount ??= new HashSet<int>(new[] { "Deployed", "DeployedWeapon", "DeployEntry", "Dying", "Respawn" }.Select(IdOf));
    private IReadOnlySet<int>? _cantMount;

    /// <summary>A dead or downed character (which one is the damage model's <see cref="Protocol.DamageModel.Incapacitated"/> flag).</summary>
    public int Dying => IdOf("Dying");

    /// <summary>
    /// States in which a killing hit kills outright instead of downing:
    /// SimCharacter::ApplyDamage's incapacitation (1.00 0x939ba0) skips
    /// characters in states 0x11, 0xc and 0xd [C].
    /// </summary>
    public IEnumerable<int> NoIncapacitation => new[] { "Parachuting", "Ladder", "Ledge" }.Select(IdOf);
}
