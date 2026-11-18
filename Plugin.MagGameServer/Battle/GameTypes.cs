using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's game creation table: for each game type its player limits, how its
/// map is picked, and its levels with their rules; and the staging delay.
/// Generated from run/mag/ps3/settings/gameproperties.zpr (the server's
/// GameCreationPropertiesTable) by <c>tools/re/gameproperties.py</c> and
/// embedded per client build as <c>Data/&lt;build&gt;/mag-game-types.json</c>
/// (<see cref="GameData"/>): 1.00's from game.psarc.sdat, 2.12's from its
/// tpps.psarc.sdat.
/// </summary>
public sealed class GameTypes
{


    /// <summary>m_stagingDelay: how long a game stays in staging, in ms.</summary>
    [JsonPropertyName("stagingDelayMs")]
    public uint StagingDelayMs { get; init; }

    [JsonPropertyName("gameTypes")]
    public List<GameTypeRules> Types { get; init; } = [];

    /// <summary>The game type named <paramref name="gameType"/> (<see cref="MagGameTypes"/>), if the table has it.</summary>
    public GameTypeRules? Find(string gameType) =>
        Types.FirstOrDefault(t => string.Equals(t.Name, gameType, StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads a table in the generated JSON shape.</summary>
    public static GameTypes Parse(string json) =>
        JsonSerializer.Deserialize<GameTypes>(json) ?? throw new InvalidDataException("empty game type table");

}

/// <summary>m_mapSelectionType: how a new game's map is picked among the type's levels.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MapSelection>))]
public enum MapSelection
{
    /// <summary>The defender's own map: in 1.00 a map's owner defends it (1.00 has no such field; docs/ORIGINAL-GAME.md).</summary>
    Owner,
    /// <summary>Any of the type's maps, at random, with any two PMCs (every game type in 2.12).</summary>
    Random,
    /// <summary>The type's maps in turn, with any two PMCs.</summary>
    RoundRobin,
}

/// <summary>One GameCreationType: its limits, map selection and m_gameLevels.</summary>
public sealed class GameTypeRules
{
    /// <summary>m_gameType, e.g. GameType64 (<see cref="MagGameTypes"/>).</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("displayName")]
    public string DisplayName { get; init; } = "";

    [JsonPropertyName("maxPlayers")]
    public int MaxPlayers { get; init; }

    [JsonPropertyName("minPlayers")]
    public int MinPlayers { get; init; }

    /// <summary>m_numFactions: PMCs per game, 2 (3 for Escalation); 2 before the field existed.</summary>
    [JsonPropertyName("numFactions")]
    public int NumFactions { get; init; } = 2;

    /// <summary>m_minLevel: the level a soldier needs to queue (the client enforces it); null where the table has none (1.00).</summary>
    [JsonPropertyName("minLevel")]
    public int? MinLevel { get; init; }

    /// <summary>m_directiveBonus: the XP bonus, in percent, for a game joined through a directive.</summary>
    [JsonPropertyName("directiveBonus")]
    public int DirectiveBonus { get; init; }

    [JsonPropertyName("mapSelection")]
    public MapSelection MapSelection { get; init; } = MapSelection.Owner;

    [JsonPropertyName("levels")]
    public List<GameLevelData> Levels { get; init; } = [];

    /// <summary>
    /// Whether one PMC can be on both sides: Suppression, which in 1.00 is "a
    /// PMC's exercise against itself" on its own map (with neutral maps two
    /// PMCs are preferred, see <see cref="MagMatchmaker"/>).
    /// </summary>
    public bool AgainstItself => string.Equals(Name, MagGameTypes.Suppression, StringComparison.OrdinalIgnoreCase);

    /// <summary>The level owned by <paramref name="faction"/> (m_owningFaction), if this game type has one.</summary>
    public GameLevelData? LevelOwnedBy(int faction) => Levels.FirstOrDefault(l => l.OwningFaction == faction);

    /// <summary>The most players a team can have: m_maxPlayers shared between the PMCs.</summary>
    public int MaxPlayersPerTeam => MaxPlayers / Math.Max(1, NumFactions);
}

/// <summary>One GameLevelData: the level, the PMC whose territory it is, and its m_gameRules.</summary>
public sealed class GameLevelData
{
    [JsonPropertyName("level")]
    public string Level { get; init; } = "";

    [JsonPropertyName("displayName")]
    public string DisplayName { get; init; } = "";

    /// <summary>FactionType: Green (Valor) 0, Black (Raven) 1, Red (SVER) 2.</summary>
    [JsonPropertyName("owningFaction")]
    public int OwningFaction { get; init; }

    /// <summary>m_gameRules as written in the file (team 0 attacks, team 1 defends). Per level in 2.12; 1.00's per-type rules are copied to each level.</summary>
    [JsonPropertyName("rules")]
    public Dictionary<string, JsonElement> Rules { get; init; } = [];

    /// <summary>SpawnIntervalTeam{n}: the time between a team's spawn waves, in ms.</summary>
    public uint SpawnInterval(int team) => Rule($"SpawnIntervalTeam{team}");

    /// <summary>SpawnInitialDelayTeam{n}: when a team's first spawn wave comes after the game starts, in ms.</summary>
    public uint SpawnInitialDelay(int team) => Rule($"SpawnInitialDelayTeam{team}");

    /// <summary>StartingPointsTeam{n}: the points a team starts with (sent in ClientGameInfo).</summary>
    public ushort StartingPoints(int team) => (ushort)Rule($"StartingPointsTeam{team}");

    /// <summary>PointsLostPerDeathTeam{n}: what each death costs the victim's team (SimGameState's death scoring, 1.00 0x7e8a04: ChangeTeamPoints(team, -lost, kScoreChangeDeath)) [C]. 0 in every 2.12 rule set.</summary>
    public int PointsLostPerDeath(int team) => (int)Rule($"PointsLostPerDeathTeam{team}");

    /// <summary>
    /// What a spawn wave costs a team, and the score change reason that goes with it
    /// (SimGameState::OnPlayerSpawnWave, 1.00 0x7e8e3c, 2.12 0x697dbc) [C]. The share
    /// of the team spawning in the wave is checked against
    /// Team{n}_LightReinforcementPercent, then _MediumReinforcementPercent (× 0.01).
    /// Up to the light share costs the Light cost, up to the medium share the
    /// Medium cost, and anything more the Heavy cost. _HeavyReinforcementPercent
    /// isn't read. A wave nobody spawns in, or a team with no players, costs the
    /// Light cost. The game scales the cost by 1 + a per-team modifier
    /// (MagSimGameState +0x68, read by 1.00 0x941504), which is taken as 0 here
    /// [guess: what sets it isn't known].
    /// </summary>
    /// <param name="team">The team whose wave it is.</param>
    /// <param name="spawning">How many of the team spawn in the wave.</param>
    /// <param name="teamSize">How many players the team has.</param>
    public (int Cost, byte Reason) Reinforcement(int team, int spawning, int teamSize)
    {
        float share = teamSize > 0 ? (float)spawning / teamSize : 0f;
        if (share <= Rule($"Team{team}_LightReinforcementPercent") * 0.01f)
            return ((int)Rule($"Team{team}_LightReinforcementCost"), ScoreChangeReasons.LightReinforcement);
        if (share <= Rule($"Team{team}_MediumReinforcementPercent") * 0.01f)
            return ((int)Rule($"Team{team}_MediumReinforcementCost"), ScoreChangeReasons.MediumReinforcement);
        return ((int)Rule($"Team{team}_HeavyReinforcementCost"), ScoreChangeReasons.HeavyReinforcement);
    }

    /// <summary>MajorVictoryPercent: the share of its starting points the winner must keep for a major victory (SimGameState::EndGame 1.00 0x7e644c, the table's byte +8 × 0.01) [C].</summary>
    public int MajorVictoryPercent => (int)Rule("MajorVictoryPercent");

    /// <summary>ClockEndGameTime: when the game ends by the clock, in ms after its start; only Escalation and Interdiction have one (the others' clock is the attackers' points).</summary>
    public uint? ClockEndGameTime => Rules.TryGetValue("ClockEndGameTime", out JsonElement value) && value.TryGetUInt32(out uint n) ? n : null;

    /// <summary>EndGameDelay: how long the end-of-game countdown lasts before the post game, in ms (SimGameState::EndGame: end = now + delay) [C].</summary>
    public uint EndGameDelay => Rule("EndGameDelay");

    /// <summary>FriendlyFireDamageMultiplier: the share of its damage a hit on a teammate does (0.5 in every 1.00 and 2.12 rule set).</summary>
    public float FriendlyFireDamageMultiplier =>
        Rules.TryGetValue("FriendlyFireDamageMultiplier", out JsonElement value) && value.TryGetSingle(out float f)
            ? f
            : throw new KeyNotFoundException($"{Level} has no rule FriendlyFireDamageMultiplier");

    private uint Rule(string name) =>
        Rules.TryGetValue(name, out JsonElement value) && value.TryGetUInt32(out uint n)
            ? n
            : throw new KeyNotFoundException($"{Level} has no rule {name}");
}
