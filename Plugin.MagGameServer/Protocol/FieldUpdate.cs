using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// One build's replicated object types: the index of each type's object
/// array in the client's NetObjectManager (1.00: arrays of 0x45c bytes from
/// manager+0x3190, set up by 0x181f5c), and the width of the update
/// header's type mask. Generated from each build's mage_g.elf by
/// tools/re/objecttypes.py (MagNetClient's registrations: type, slot count,
/// CRC32 of the lowercased class name) into Data/&lt;build&gt;/mag-object-types.json.
/// 2.12 renumbered them (GameState 7 → 8, Squad 8 → 9, ...), dropped
/// NetObjectDynamicSupplyPoint, added NetObjectTurret (21) and widened the
/// mask from 20 to 23 bits [C].
/// </summary>
public sealed class NetObjectTypes
{
    public const string CharacterClass = "MagNetObjectCharacter";
    public const string GameStateClass = "NetObjectGameState";
    public const string SquadClass = "MagNetObjectSquad";
    public const string TurretClass = "NetObjectTurret";

    [System.Text.Json.Serialization.JsonPropertyName("typeMaskBits")]
    public int MaskBits { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("types")]
    public List<NetObjectType> Types { get; init; } = [];

    /// <summary>The number of types the header can name: the mask's width (the client walks types 0..width-1).</summary>
    public int Count => MaskBits;

    /// <summary>The type number of a class, by its name (as the build's RTTI spells it).</summary>
    public int IdOf(string className) =>
        Types.FirstOrDefault(t => string.Equals(t.Name, className, StringComparison.Ordinal))?.Id
        ?? throw new InvalidOperationException($"this build registers no replicated type {className}");

    /// <summary>The type number of a class, or null if the build registers none.</summary>
    public int? TryIdOf(string className) =>
        Types.FirstOrDefault(t => string.Equals(t.Name, className, StringComparison.Ordinal))?.Id;

    /// <summary>MagNetObjectCharacter (1.00 and 2.12: 3, 256 slots).</summary>
    public int Character => IdOf(CharacterClass);

    /// <summary>
    /// NetObjectGameState: one slot. 1.00's EnterGame check reads this
    /// array at ClientNetObjectManager+0x5014 = 0x3190 + 7 * 0x45c [C].
    /// </summary>
    public int GameState => IdOf(GameStateClass);

    /// <summary>MagNetObjectSquad (1.00: 8, 32 slots; 2.12: 9, 48).</summary>
    public int Squad => IdOf(SquadClass);

    public const string ObjectiveClass = "NetObjectGameObjective";

    /// <summary>NetObjectGameObjective (1.00: 12, 2.12: 13; 128 slots), one per level objective (<see cref="ObjectiveObject"/>).</summary>
    public int Objective => IdOf(ObjectiveClass);

    public const string PlatoonClass = "MagNetObjectPlatoon";
    public const string CompanyClass = "NetObjectCompany";

    /// <summary>How many objects of a class the build has room for.</summary>
    public int SlotsOf(string className) =>
        Types.FirstOrDefault(t => string.Equals(t.Name, className, StringComparison.Ordinal))?.Slots
        ?? throw new InvalidOperationException($"this build registers no replicated type {className}");

    /// <summary>
    /// Squads per company (team): the squad slots over the company slots, 16
    /// in both builds (1.00: 32 squads, 8 platoons, 2 companies; 2.12: 48, 12,
    /// 3), i.e. 4 squads to a platoon and 4 platoons to a company. The deploy
    /// screen shows "First Platoon" with four squad boxes, and squad 1 was
    /// its second box. That squad s belongs to company s / 16 is a [guess]
    /// from those counts, not read from the client.
    /// </summary>
    public int SquadsPerCompany => SlotsOf(SquadClass) / SlotsOf(CompanyClass);

    /// <summary>Platoons per company: the platoon slots over the company slots, 4 in both builds; the levels' platoon objects number 0–3 per team.</summary>
    public int PlatoonsPerCompany => SlotsOf(PlatoonClass) / SlotsOf(CompanyClass);

    /// <summary>Squads per platoon (4): each level platoon object lists four squads.</summary>
    public int SquadsPerPlatoon => SquadsPerCompany / PlatoonsPerCompany;
}

/// <summary>One registered replicated class.</summary>
public sealed record NetObjectType(
    [property: System.Text.Json.Serialization.JsonPropertyName("id")] int Id,
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string? Name,
    [property: System.Text.Json.Serialization.JsonPropertyName("crc")] string Crc,
    [property: System.Text.Json.Serialization.JsonPropertyName("slots")] int Slots);

/// <summary>
/// NetUpdateMessageHeader (marshal 0x1fdda0, demarshal 0x1fde68), after the
/// message type: u32 seqno, u32 nak, u16 peer, a mask of the object types
/// that follow (<see cref="NetObjectTypes.MaskBits"/> wide: 20 bits in 1.00,
/// 23 in 2.12, demarshal 0x172c34), u32 timestamp. The log line names three of them
/// ("seqno: %d  nak: %d  tstamp: %d").
/// </summary>
/// <param name="Sequence">
/// Must grow: the client drops an update whose seqno it has already seen
/// (NetClientImpl+0x2124), and each field only takes a value newer than the
/// seqno it last took one from.
/// </param>
/// <param name="Nak">Nonzero is handed to the client's resend logic (0x1bd248); 0 when there is nothing to report.</param>
/// <param name="Peer">
/// Who the update is from. The client indexes per-peer bandwidth counters
/// with it unless it is <see cref="ServerPeer"/>, so the server sends that.
/// </param>
public readonly record struct FieldUpdateHeader(uint Sequence, uint Nak, ushort Peer, uint TypeMask, uint TimeStamp)
{
    /// <summary>The server's peer index: a NetObject's owner field defaults to it (0x18a51c), and DeMarshalPacket special-cases it.</summary>
    public const ushort ServerPeer = 0x105;

    public void Write(ZipperBitWriter writer, NetObjectTypes types)
    {
        writer.WriteU32(Sequence);
        writer.WriteU32(Nak);
        writer.WriteU16(Peer);
        writer.WriteBits(TypeMask, types.MaskBits);
        writer.WriteU32(TimeStamp);
    }

    public static FieldUpdateHeader Read(ZipperBitReader reader, NetObjectTypes types) => new(
        reader.ReadU32(), reader.ReadU32(), reader.ReadU16(), (uint)reader.ReadBits(types.MaskBits), reader.ReadU32());
}

/// <summary>
/// Writes one object's fields: every field the object registered, in
/// registration order, as a "changed" bit followed by the value when set
/// (client side 0x18863c; each field's demarshal is its entry's vtable
/// slot 3, reading the value through slot 9).
/// </summary>
public sealed class FieldWriter(ZipperBitWriter writer)
{
    public void Unchanged() => writer.WriteBool(false);

    /// <summary>A changed field whose value has its own encoding (markup structs and the like).</summary>
    public void Value(Action<ZipperBitWriter> write) { writer.WriteBool(true); write(writer); }

    public void Bool(bool value) { writer.WriteBool(true); writer.WriteBool(value); }
    public void U8(byte value) { writer.WriteBool(true); writer.WriteU8(value); }
    public void U16(ushort value) { writer.WriteBool(true); writer.WriteU16(value); }
    public void U32(uint value) { writer.WriteBool(true); writer.WriteU32(value); }

    /// <summary>std::bitset&lt;128&gt;: 128 single bits, bit 0 first (reader 0xfdb380).</summary>
    public void Bits128(UInt128 value)
    {
        writer.WriteBool(true);
        for (int i = 0; i < 128; i++)
            writer.WriteBool(((value >> i) & 1) != 0);
    }
}

/// <remarks>
/// An object's field list may stop early, but only in the last object of
/// an update: once the bits run out, the client reads every remaining
/// "changed" bit as unchanged (a failed read skips the field) and finds no
/// further objects. So an object whose later fields aren't decoded yet goes
/// last, or in an update of its own.
/// </remarks>
/// <summary>
/// Builds a FieldUpdate (message type 8), as the in-client server writes it
/// (MarshalFieldUpdate, 0x1f7070) and the client reads it (handler 0x1bdd9c,
/// DeMarshalPacket 0x18570c): the header, then for each type in the mask, in
/// ascending order, each object as [1 bit][u16 index][fields], then a 0 bit.
/// </summary>
public sealed class FieldUpdateBuilder(NetObjectTypes types)
{
    private readonly SortedDictionary<int, List<(ushort Index, Action<FieldWriter> Fields)>> _objects = [];

    public FieldUpdateBuilder Object(int type, ushort index, Action<FieldWriter> fields)
    {
        if ((uint)type >= types.Count)
            throw new ArgumentOutOfRangeException(nameof(type));
        if (!_objects.TryGetValue(type, out var list))
            _objects[type] = list = [];
        list.Add((index, fields));
        return this;
    }

    /// <summary>
    /// A client's update body passed on: a header for the receiver (its seqno,
    /// the server as peer, the client's type mask) and the body's bits as they
    /// came.
    /// </summary>
    public static byte[] Relay(MagMessageIds ids, NetObjectTypes types, uint sequence, uint timeStamp, uint typeMask, BitSpan body)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.FieldUpdate);
        new FieldUpdateHeader(sequence, 0, FieldUpdateHeader.ServerPeer, typeMask, timeStamp).Write(writer, types);
        body.WriteTo(writer);
        return writer.ToArray();
    }

    public byte[] Build(MagMessageIds ids, uint sequence, uint timeStamp, uint nak = 0)
    {
        uint mask = 0;
        foreach (int type in _objects.Keys)
            mask |= 1u << type;

        ZipperBitWriter writer = new();
        writer.WriteU16(ids.FieldUpdate);
        new FieldUpdateHeader(sequence, nak, FieldUpdateHeader.ServerPeer, mask, timeStamp).Write(writer, types);
        FieldWriter fields = new(writer);
        foreach ((_, var objects) in _objects)
        {
            foreach ((ushort index, var write) in objects)
            {
                writer.WriteBool(true);
                writer.WriteU16(index);
                write(fields);
            }
            writer.WriteBool(false);
        }
        return writer.ToArray();
    }
}

/// <summary>A run of bits taken from a message, to be written out again as they were.</summary>
public sealed class BitSpan
{
    private readonly List<(ulong Value, int Bits)> _chunks = [];

    /// <summary>Everything left in <paramref name="reader"/> (including the final byte's padding).</summary>
    public static BitSpan Rest(ZipperBitReader reader)
    {
        BitSpan span = new();
        while (reader.BitsLeft > 0)
        {
            int bits = Math.Min(32, reader.BitsLeft);
            span._chunks.Add((reader.ReadBits(bits), bits));
        }
        return span;
    }

    public int Length => _chunks.Sum(c => c.Bits);

    public void WriteTo(ZipperBitWriter writer)
    {
        foreach ((ulong value, int bits) in _chunks)
            writer.WriteBits(value, bits);
    }
}
