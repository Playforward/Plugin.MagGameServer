using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// CharacterAwardTable (<c>scripts/character_awards.zpr</c>), embedded per
/// build as <c>Data/&lt;build&gt;/mag-awards.json</c> by
/// <c>tools/re/awards.py</c>. Ribbons are won in one game: a stat of that
/// game reaching the ribbon's Value. Medals are the same tests on the
/// career. An award's index is its place in the file (removed awards stay
/// as null); the server's MagCharacterStats keeps the game's ribbons as a
/// 128-bit set at +0x74..+0x80 and sends it in NetMessageCharacterGameAwards
/// (2.12 0x75f9e4 to the lobby, 0x73bfa4 to each player) [C].
/// </summary>
public sealed class CharacterAwards
{
    /// <summary>The ribbon set's size: four u32 (MagCharacterStats +0x74..+0x80) [C].</summary>
    public const int RibbonBits = 128;

    private const string StatPrefix = "kCharStat";

    [JsonPropertyName("medals")]
    public List<CharacterAward?> Medals { get; init; } = [];

    [JsonPropertyName("ribbons")]
    public List<CharacterAward?> Ribbons { get; init; } = [];

    /// <summary>
    /// The ribbons a game's stats win, by index: each whose stat reached its
    /// Value. <paramref name="stats"/> is named as <see cref="CharacterStatTypes"/>
    /// names them, without the kCharStat prefix; a stat the server doesn't
    /// count is 0. Escalation's QuickVictory and EnemyFactionKiller ribbons
    /// read stats the server doesn't set yet.
    /// </summary>
    public IReadOnlyList<int> RibbonsWon(IReadOnlyDictionary<string, long> stats)
    {
        List<int> won = [];
        for (int index = 0; index < Ribbons.Count && index < RibbonBits; index++)
            if (Ribbons[index] is { } ribbon && ribbon.Value > 0 && stats.GetValueOrDefault(ribbon.Stat) >= ribbon.Value)
                won.Add(index);
        return won;
    }

    /// <summary>The CP the ribbons give (CashAward, patch 2.00 on; 0 in 1.00).</summary>
    public uint CashFor(IEnumerable<int> ribbons) =>
        (uint)ribbons.Sum(index => Ribbons.ElementAtOrDefault(index)?.CashAward ?? 0);

    /// <summary>
    /// The ribbons as the four words of the set, bit <c>index &amp; 31</c> of
    /// word <c>index &gt;&gt; 5</c> [guess: the order the client's other bit sets
    /// use, availableItems 0x6ffaa4 and the skills].
    /// </summary>
    public static uint[] RibbonWords(IEnumerable<int> ribbons)
    {
        uint[] words = new uint[RibbonBits / 32];
        foreach (int index in ribbons)
            if (index is >= 0 and < RibbonBits)
                words[index >> 5] |= 1u << (index & 31);
        return words;
    }

    /// <summary>A stat name as <see cref="CharacterStatTypes"/> has it: kCharStatSuicides → Suicides.</summary>
    internal static string StatName(string name) => name.StartsWith(StatPrefix, StringComparison.Ordinal) ? name[StatPrefix.Length..] : name;
}

/// <summary>One CharacterAward: a stat reaching a value.</summary>
public sealed class CharacterAward
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    /// <summary>The stat, without the kCharStat prefix (Suicides).</summary>
    [JsonIgnore]
    public string Stat => CharacterAwards.StatName(StatName);

    [JsonPropertyName("statName")]
    public string StatName { get; init; } = "";

    [JsonPropertyName("value")]
    public long Value { get; init; }

    /// <summary>The CP the award gives.</summary>
    [JsonPropertyName("cashAward")]
    public int CashAward { get; init; }
}
