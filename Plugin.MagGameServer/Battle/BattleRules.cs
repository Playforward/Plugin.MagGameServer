using System.Text.Json;
using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// The in-battle rules of one build: the battle experience each event is
/// worth (experience.zpr's ExperienceTable.Awards) and how much the healing
/// items heal (active_items.lua's <c>&lt;item&gt;_heal_*</c> entries), generated
/// by <c>tools/re/battlerules.py</c> into <c>Data/&lt;build&gt;/mag-battle-rules.json</c>.
/// </summary>
public sealed class BattleRules
{
    /// <summary>Award name → experience (EnemyKilled, EnemyKillAssist, ExperienceToHealOtherRatio, ...); nested tables stay as JSON.</summary>
    [JsonPropertyName("experienceAwards")]
    public Dictionary<string, JsonElement> ExperienceAwards { get; init; } = [];

    /// <summary>Item name (as in mag-items.json) → its heal settings.</summary>
    [JsonPropertyName("healing")]
    public Dictionary<string, HealSettings> Healing { get; init; } = [];

    /// <summary>How long a downed character lasts and how big a hit kills outright (character_gameplay.zpr).</summary>
    [JsonPropertyName("incapacitation")]
    public IncapacitationSettings Incapacitation { get; init; } = new();

    /// <summary>
    /// experience.zpr's ExperienceTable.LongDistanceKills_Range: metres a kill must
    /// span to count as kCharStatLongDistanceKills (120 in both builds); 0 when absent.
    /// </summary>
    [JsonPropertyName("longDistanceKillRange")]
    public float LongDistanceKillRange { get; init; }

    /// <summary>The experience an award is worth, 0 if this build has no such award.</summary>
    public float Award(string name) =>
        ExperienceAwards.TryGetValue(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetSingle() : 0;

    /// <summary>How the item named <paramref name="itemName"/> heals, or null if it doesn't.</summary>
    public HealSettings? HealOf(string? itemName) => itemName is null ? null : Healing.GetValueOrDefault(itemName);
}

public sealed class IncapacitationSettings
{
    /// <summary>fIncapacitatedTime: seconds from going down to bleeding out, before kCharModIncapacitatedTime.</summary>
    [JsonPropertyName("time")]
    public float Time { get; init; }

    /// <summary>
    /// fIncapacitatedDamageThreshold: a killing hit of at least this much
    /// kills outright (SimCharacter::ApplyDamage, 1.00 0x939bdc, against the
    /// last hit); a downed character dies once the damage it takes while down
    /// reaches it ("Incapacitated Applied_Damage %.2f Incapacitated_Threshold
    /// %.2f", 0x7caefc).
    /// </summary>
    [JsonPropertyName("damageThreshold")]
    public float DamageThreshold { get; init; }
}

public sealed class HealSettings
{
    /// <summary>Percent of the target's full health one use restores.</summary>
    [JsonPropertyName("healPercent")]
    public float Percent { get; init; }

    /// <summary>Seconds the heal is spread over.</summary>
    [JsonPropertyName("healDuration")]
    public float Duration { get; init; }
}
