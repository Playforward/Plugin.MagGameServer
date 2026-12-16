using System.Text.Json;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// One bot soldier as the game server keeps it (Rule 10): the very
/// <see cref="MagCharacter"/> a person's soldier is — level, experience, CP,
/// skills, Supply Depot items, career stats, ribbons, the five loadouts,
/// face and voice — plus what the lobby keeps nowhere for anyone: the medals
/// already counted, and what is new since the bot's last match (for the
/// brain's <c>recent_unlocks</c>).
/// </summary>
internal sealed class BotCharacterRecord
{
    public MagCharacter Character { get; set; } = new();
    /// <summary>The brain has chosen the face and voice (a fresh soldier's are only the body's seeded stand-ins until then).</summary>
    public bool ProfilePicked { get; set; }
    /// <summary>Medal indexes (character_awards.zpr Medals) already won.</summary>
    public List<int> Medals { get; set; } = [];
    /// <summary>Catalog ids and award ids new since the last loadout state (BotLoadoutCatalog ids, "medal:N", "ribbon:N", "level:N").</summary>
    public List<string> RecentUnlocks { get; set; } = [];
    public int Matches { get; set; }
    /// <summary>Matches played on each level (2026-12-15), told to the brain for how well the bot knows the map (LOADOUT_STATE map_matches).</summary>
    public Dictionary<string, int> MapMatches { get; set; } = [];
    public DateTime LastPlayed { get; set; }
}

/// <summary>
/// The bots' soldiers, saved like the lobby saves people's (MapsComponent's
/// mag-characters.json), in <c>&lt;DataDir&gt;/mag-bot-characters.json</c>:
/// one per bot account, PMC and client build. A bot met again comes back
/// with everything it earned. With no path the store lives in memory only.
/// </summary>
internal sealed class BotCharacterStore(string? path)
{
    public const string FileName = "mag-bot-characters.json";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly Lock _lock = new();
    private Dictionary<string, BotCharacterRecord>? _records;

    public string? Path => path;

    public static string KeyOf(string accountId, int faction, uint protocol) => $"{accountId}|{faction}|{protocol}";

    private Dictionary<string, BotCharacterRecord> Records
    {
        get
        {
            if (_records is not null)
                return _records;
            _records = [];
            if (path is not null && File.Exists(path))
            {
                try
                {
                    using FileStream file = File.OpenRead(path);
                    _records = JsonSerializer.Deserialize<Dictionary<string, BotCharacterRecord>>(file, Options) ?? [];
                }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
                {
                    Log.Error(e, "[mag/bots] could not read {Path}; bot soldiers start afresh", path);
                    _records = [];
                }
            }
            return _records;
        }
    }

    public int Count
    {
        get { lock (_lock) return Records.Count; }
    }

    /// <summary>The bot's soldier, or a new one from <paramref name="create"/> (true in <paramref name="created"/>).</summary>
    public BotCharacterRecord GetOrCreate(string accountId, int faction, uint protocol, Func<BotCharacterRecord> create, out bool created)
    {
        lock (_lock)
        {
            string key = KeyOf(accountId, faction, protocol);
            created = !Records.TryGetValue(key, out BotCharacterRecord? record);
            if (record is null)
                Records[key] = record = create();
            return record;
        }
    }

    public BotCharacterRecord? Find(string accountId, int faction, uint protocol)
    {
        lock (_lock)
            return Records.GetValueOrDefault(KeyOf(accountId, faction, protocol));
    }

    private int _savePending;

    /// <summary>
    /// Saves soon, off the caller's thread: saves asked for while one is
    /// waiting are one save. What the game threads call (a match's end, a
    /// loadout answer), so the 30 Hz bot thread never waits on the disk.
    /// </summary>
    public void SaveSoon()
    {
        if (path is null || Interlocked.Exchange(ref _savePending, 1) == 1)
            return;
        Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            Interlocked.Exchange(ref _savePending, 0);
            Save();
        });
    }

    /// <summary>
    /// Writes every soldier now (to a temporary file moved over the old one,
    /// so a crash mid-write loses nothing). Each soldier is read under its own
    /// lock, as the game threads change it; a failure is logged, never thrown.
    /// </summary>
    public void Save()
    {
        if (path is null)
            return;
        try
        {
            List<KeyValuePair<string, BotCharacterRecord>> records;
            lock (_lock)
                records = [.. Records];
            System.Text.Json.Nodes.JsonObject all = [];
            foreach ((string key, BotCharacterRecord record) in records)
                lock (record.Character)
                    all[key] = JsonSerializer.SerializeToNode(record, Options);
            string json = all.ToJsonString(Options);
            lock (_lock)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
                string temp = path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, path, overwrite: true);
            }
        }
        catch (Exception e)
        {
            Log.Error(e, "[mag/bots] could not save {Path}", path);
        }
    }
}
