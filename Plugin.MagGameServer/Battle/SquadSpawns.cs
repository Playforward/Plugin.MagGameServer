using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>One of a squad's spawn points: its client index, SpawnPointCategory (Insertion, Alternate, Forward) and whether it is open at the start.</summary>
public sealed record SquadSpawnPoint(
    [property: JsonPropertyName("index")] ushort Index,
    [property: JsonPropertyName("category")] string? Category,
    [property: JsonPropertyName("active")] bool? Active);

/// <summary>A level platoon object: its team, number, each squad's spawn points, and its name (the hash its level's scripts call it by).</summary>
public sealed record PlatoonSpawns(
    [property: JsonPropertyName("team")] int Team,
    [property: JsonPropertyName("platoon")] int Platoon,
    [property: JsonPropertyName("squads")] List<List<SquadSpawnPoint>> Squads,
    [property: JsonPropertyName("squadObjectives")] List<List<ushort>>? SquadObjectives = null,
    [property: JsonPropertyName("name")] string? Name = null);

/// <summary>
/// Each level's squads and the spawn points they deploy from, embedded as
/// <c>Data/mag-squad-spawns.json</c> (<c>tools/re/squadspawns.py</c>, from the
/// levels' platoon objects).
/// </summary>
public static class SquadSpawns
{
    private const string ResourceName = "Plugin.MagGameServer.Data.mag-squad-spawns.json";

    private static readonly Lazy<Dictionary<string, List<PlatoonSpawns>>> Generated = new(() =>
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
        return stream is null ? [] : JsonSerializer.Deserialize<Dictionary<string, List<PlatoonSpawns>>>(stream) ?? [];
    });

    /// <summary>
    /// The spawn points of net squad <paramref name="squad"/>: company (team)
    /// squad / squads per company, then platoon and squad within it in
    /// order (<see cref="NetObjectTypes.SquadsPerPlatoon"/>). That the net
    /// squads follow the level's platoon objects in this order is a [guess]
    /// from the counts. Empty when the level has no such squad.
    /// </summary>
    public static IReadOnlyList<SquadSpawnPoint> Of(string? level, int squad, NetObjectTypes types) =>
        PlatoonOf(level, squad, types, out int inPlatoon)?.Squads.ElementAtOrDefault(inPlatoon) ?? [];

    /// <summary>The objectives on net squad <paramref name="squad"/>'s list, by net index (the same numbering as <see cref="Of"/>); empty for none.</summary>
    public static IReadOnlyList<ushort> ObjectivesOf(string? level, int squad, NetObjectTypes types) =>
        PlatoonOf(level, squad, types, out int inPlatoon)?.SquadObjectives?.ElementAtOrDefault(inPlatoon) ?? [];

    /// <summary>The name of net squad <paramref name="squad"/>'s platoon object ("#0348b996"), as the level's scripts pass it (CommandAbility_Disable_*); null when unknown.</summary>
    public static string? PlatoonNameOf(string? level, int squad, NetObjectTypes types) => PlatoonOf(level, squad, types, out _)?.Name;

    private static PlatoonSpawns? PlatoonOf(string? level, int squad, NetObjectTypes types, out int inPlatoon)
    {
        int team = squad / types.SquadsPerCompany;
        int inCompany = squad % types.SquadsPerCompany;
        int platoon = inCompany / types.SquadsPerPlatoon;
        inPlatoon = inCompany % types.SquadsPerPlatoon;
        return level is not null && Generated.Value.TryGetValue(level, out List<PlatoonSpawns>? platoons)
            ? platoons.FirstOrDefault(p => p.Team == team && p.Platoon == platoon) : null;
    }

    /// <summary>The point a squad deploys from by default: its first open point (the Insertion point in every level).</summary>
    public static ushort? DefaultOf(string? level, int squad, NetObjectTypes types) =>
        Of(level, squad, types).FirstOrDefault(p => p.Active != false)?.Index;
}
