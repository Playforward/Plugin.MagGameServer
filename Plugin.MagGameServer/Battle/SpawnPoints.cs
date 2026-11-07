using System.Reflection;
using System.Text.Json;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Spawn point positions for every level, indexed the way the client
/// numbers its spawn points (entity type 0x23, in level instance order),
/// which is what CharacterSpawnSelection carries [live for
/// mag_raven_sup_final; assumed for the rest].
/// </summary>
/// <remarks>
/// The table is generated from the disc: <c>tools/re/spawnpoints.py</c> reads
/// each level's .clv (instances keyed by a SpawnPointProperties block) and
/// is embedded as <c>Data/mag-spawn-points.json</c>. A
/// <c>mag-spawn-points.json</c> in the server's working directory, same
/// shape, overrides entries; it is re-read on every lookup so positions can
/// be tried without a restart.
/// </remarks>
public static class SpawnPoints
{
    public const string OverrideFileName = "mag-spawn-points.json";
    private const string ResourceName = "Plugin.MagGameServer.Data.mag-spawn-points.json";

    private static readonly Lazy<Dictionary<string, Dictionary<string, SpawnPointInfo>>> Generated = new(() =>
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
        return stream is null ? [] : Parse(JsonDocument.Parse(stream));
    });

    /// <summary>How many spawn points a level has in the generated table.</summary>
    public static int Count(string level) => Generated.Value.TryGetValue(level, out var points) ? points.Count : 0;

    /// <summary>The levels in the generated table.</summary>
    public static IEnumerable<string> Levels => Generated.Value.Keys;

    /// <summary>A level's spawn points in the generated table, by client spawn index, in index order.</summary>
    public static IEnumerable<(ushort Index, SpawnPointInfo Info)> All(string level) =>
        Generated.Value.TryGetValue(level, out var points)
            ? points.Select(p => (ushort.Parse(p.Key), p.Value)).OrderBy(p => p.Item1)
            : [];

    public static SpawnPosition? Find(string? level, ushort point) => Info(level, point)?.Position;

    /// <summary>A spawn point with what the table knows of it (an override entry has its position only).</summary>
    public static SpawnPointInfo? Info(string? level, ushort point)
    {
        if (level is null)
            return null;
        return Lookup(ReadOverride(), level, point) ?? Lookup(Generated.Value, level, point);
    }

    /// <summary>
    /// The spawn point a player of <paramref name="team"/> spawns at for a
    /// pick: the pick if it is an active point of their team (or the table
    /// doesn't say whose it is), else <paramref name="fallback"/> (their
    /// squad's point) if it is their team's, else their team's first active
    /// infantry point. The client offers points by its own idea of the team; a
    /// defender once picked point 0, an attacker's, and both teams spawned
    /// on top of each other (2026-11-01). <paramref name="active"/> holds the
    /// points play has turned on or off (forward spawns, <see cref="MagGame.SpawnPointsActive"/>),
    /// over the level's own flag.
    /// </summary>
    public static ushort ForTeam(string level, int team, ushort picked, ushort? fallback = null, IReadOnlyDictionary<ushort, bool>? active = null)
    {
        bool? IsActive(ushort point, SpawnPointInfo info) => active is not null && active.TryGetValue(point, out bool now) ? now : info.Active;
        if (Info(level, picked) is not { } info || info.Team is null || (info.Team == team && IsActive(picked, info) != false))
            return picked;
        if (fallback is { } squadPoint && Info(level, squadPoint) is { } squad && squad.Team == team)
            return squadPoint;
        if (!Generated.Value.TryGetValue(level, out var points))
            return picked;
        return points
            .Where(p => p.Value.Team == team && IsActive(ushort.Parse(p.Key), p.Value) == true && p.Value.Type == 0)
            .Select(p => ushort.Parse(p.Key))
            .OrderBy(i => i)
            .Cast<ushort?>()
            .FirstOrDefault() ?? picked;
    }

    private static SpawnPointInfo? Lookup(Dictionary<string, Dictionary<string, SpawnPointInfo>>? levels, string level, ushort point) =>
        levels is not null && levels.TryGetValue(level, out var points) && points.TryGetValue(point.ToString(), out SpawnPointInfo? p) ? p : null;

    /// <summary>
    /// The table (tools/re/spawntable.py): per level and client spawn index,
    /// an object with position, yaw, team, active, type and category; or, in
    /// an override file, the older [x, y, z] position alone.
    /// </summary>
    private static Dictionary<string, Dictionary<string, SpawnPointInfo>> Parse(JsonDocument document)
    {
        Dictionary<string, Dictionary<string, SpawnPointInfo>> levels = [];
        foreach (JsonProperty level in document.RootElement.EnumerateObject())
        {
            Dictionary<string, SpawnPointInfo> points = [];
            foreach (JsonProperty point in level.Value.EnumerateObject())
            {
                JsonElement v = point.Value;
                JsonElement position = v.ValueKind == JsonValueKind.Array ? v : v.GetProperty("position");
                float[] p = [.. position.EnumerateArray().Select(e => e.GetSingle())];
                if (p.Length != 3)
                    continue;
                int? Int(string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out JsonElement e) ? e.GetInt32() : null;
                string? Text(string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out JsonElement e) ? e.GetString() : null;
                float[]? rotation = v.ValueKind == JsonValueKind.Object && v.TryGetProperty("rotation", out JsonElement r)
                    ? [.. r.EnumerateArray().Select(e => e.GetSingle())] : null;
                points[point.Name] = new SpawnPointInfo(new SpawnPosition(p[0], p[1], p[2]),
                    v.ValueKind == JsonValueKind.Object && v.TryGetProperty("yaw", out JsonElement yaw) ? yaw.GetSingle() : null,
                    Int("team"),
                    v.ValueKind == JsonValueKind.Object && v.TryGetProperty("active", out JsonElement active) ? active.GetBoolean() : null,
                    Int("type"), Int("category"), Text("typeName"), Text("vehicleType"),
                    rotation is [var rx, var ry, var rz] ? new System.Numerics.Vector3(rx, ry, rz) : null);
            }
            levels[level.Name] = points;
        }
        return levels;
    }

    private static Dictionary<string, Dictionary<string, SpawnPointInfo>>? ReadOverride()
    {
        if (!File.Exists(OverrideFileName))
            return null;
        try
        {
            return Parse(JsonDocument.Parse(File.ReadAllText(OverrideFileName)));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// One spawn point: where, which way it faces (degrees), the team that owns
/// it, whether it is active at the start, its type (0 infantry) and its
/// SpawnPointType name, and category; the vehicle type it names, by its
/// vehicles.zpr name (VehicleType_NONE for none), and its whole rotation in
/// degrees as the level has it.
/// </summary>
public sealed record SpawnPointInfo(SpawnPosition Position, float? Yaw, int? Team, bool? Active, int? Type, int? Category, string? TypeName = null,
    string? VehicleType = null, System.Numerics.Vector3? Rotation = null)
{
    /// <summary>SpawnPointLALODropZone: players come down on it by parachute (Kennicott's attackers' forward spawns).</summary>
    public bool IsParachuteDrop => TypeName == "SpawnPointLALODropZone";
}
