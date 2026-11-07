using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// One build's replicated markup structs (NetData*): their members in wire
/// order, generated from the build's mage_g.elf by tools/re/netstructs.py
/// (each zNetwork::Member class's RTTI spells its type) into
/// Data/&lt;build&gt;/mag-net-structs.json. A Member class registered in a
/// loop appears once (NetDataCharacterInfo's u16 covers +0x2c and the squad
/// index). Writers take the widths that differ between builds from here:
/// 2.12 widened NetDataCharacterInfo's team from ranged_int&lt;0,1&gt; (1
/// bit) to ranged_int&lt;0,2&gt; (2 bits, read at 0xd18c48), for
/// Escalation's three teams [C].
/// </summary>
public sealed class NetStructs
{
    public const string CharacterInfo = "NetDataCharacterInfo";
    public const string StateActorName = "NetFieldStateActor";

    [JsonPropertyName("structs")]
    public Dictionary<string, List<NetStructMember>> Structs { get; init; } = [];

    public IReadOnlyList<NetStructMember> MembersOf(string name) =>
        Structs.TryGetValue(name, out List<NetStructMember>? members) ? members
        : throw new InvalidOperationException($"this build's struct table has no {name}");

    /// <summary>NetFieldStateActor's members, an objective's state (<see cref="ObjectiveState"/>).</summary>
    public IReadOnlyList<NetStructMember> StateActor => MembersOf(StateActorName);

    /// <summary>The teams a build knows: NetDataCharacterInfo's team range, 2 in 1.00 and 3 in 2.12.</summary>
    public int Teams =>
        MembersOf(CharacterInfo) is [{ Type: "ranged_int", Max: { } max }, ..] ? max + 1
        : throw new InvalidOperationException($"{CharacterInfo} doesn't start with a ranged_int team in this build");

    /// <summary>The bits of NetDataCharacterInfo's team, its first member (a ranged_int).</summary>
    public int CharacterInfoTeamBits =>
        MembersOf(CharacterInfo) is [{ Type: "ranged_int", Bits: { } bits }, ..] ? bits
        : throw new InvalidOperationException($"{CharacterInfo} doesn't start with a ranged_int team in this build");
}

/// <summary>One member: its type (u8, u16, u32, bool, string, ranged_int, enum, struct), a ranged_int's range and bits, an enum's or struct's name.</summary>
public sealed record NetStructMember(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("min")] int? Min,
    [property: JsonPropertyName("max")] int? Max,
    [property: JsonPropertyName("bits")] int? Bits,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("registeredAt")] string RegisteredAt);
