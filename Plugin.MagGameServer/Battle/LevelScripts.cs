using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Battle;

/// <summary>A script parameter: a level object by name hash, or a number when there's no object.</summary>
public sealed record LevelScriptParam(
    [property: JsonPropertyName("object")] string? Object,
    [property: JsonPropertyName("number")] double Number);

/// <summary>One call of a Lua function of the game's server scripts.</summary>
public sealed class LevelScriptCall
{
    /// <summary>The script, relative to the game's scripts folder (<c>objective_control/gametype_64.lua</c>).</summary>
    [JsonPropertyName("script")] public string? Script { get; init; }
    [JsonPropertyName("function")] public string? Function { get; init; }
    [JsonPropertyName("params")] public List<LevelScriptParam> Params { get; init; } = [];
    /// <summary>For an entry point: how long after the trigger it runs.</summary>
    [JsonPropertyName("timeDelayMs")] public int TimeDelayMs { get; init; }

    public override string ToString() => $"{Script}:{Function}({Params.Count} params)";
}

/// <summary>
/// A level script object, as <c>tools/re/levelscripts.py</c> writes it: a
/// call made when it's triggered, and entry points, calls made after a delay.
/// Objectives trigger them as they enter states (<see cref="ObjectiveInfo.Scripts"/>).
/// </summary>
public sealed class LevelScriptObject
{
    [JsonPropertyName("script")] public string? Script { get; init; }
    [JsonPropertyName("function")] public string? Function { get; init; }
    [JsonPropertyName("params")] public List<LevelScriptParam> Params { get; init; } = [];
    [JsonPropertyName("entryPoints")] public List<LevelScriptCall> EntryPoints { get; init; } = [];

    /// <summary>The call made at once (when it names a function), then the delayed ones.</summary>
    public IEnumerable<LevelScriptCall> Calls()
    {
        if (!string.IsNullOrEmpty(Script) && !string.IsNullOrEmpty(Function))
            yield return new LevelScriptCall { Script = Script, Function = Function, Params = Params };
        foreach (LevelScriptCall entry in EntryPoints)
            yield return entry;
    }
}

/// <summary>Every level's script objects by name, embedded as <c>Data/mag-level-scripts.json</c>.</summary>
public static class LevelScriptTable
{
    private const string ResourceName = "Plugin.MagGameServer.Data.mag-level-scripts.json";

    private static readonly Lazy<Dictionary<string, Dictionary<string, LevelScriptObject>>> Generated = new(() =>
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
        return stream is null ? [] : JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, LevelScriptObject>>>(stream) ?? [];
    });

    /// <summary>The level's script objects; empty for a level without any.</summary>
    public static IReadOnlyDictionary<string, LevelScriptObject> For(string? level) =>
        level is not null && Generated.Value.TryGetValue(level, out Dictionary<string, LevelScriptObject>? objects) ? objects : new Dictionary<string, LevelScriptObject>();
}
