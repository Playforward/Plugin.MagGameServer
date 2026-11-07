using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using System.Text.Json.Serialization;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetMessageCharacterStats (1.00 0x215?, 2.12 0x215): a character's stats
/// for the scoreboard. Demarshal 1.00 0x462138, 2.12 0x3de164 [C]: u16
/// character index; a list (1.00 0x461f48, 2.12 0x3ddea0): u8 count, then
/// per stat a u8 stat id (CharacterStatType, checked &lt; 199) and the value
/// as a varint (1.00 reader 0x12e230: bytes, low 7 bits each, least
/// significant group first, while the top bit is set); 2.12 then a bool.
/// The client's MagNetClient::HandleCharacterStats (1.00 0x8c0a8) looks the
/// index up in the character array and passes the stats to
/// GameScoreboard::UpdateCharacterStats (0x78e64), which fills the
/// character's scoreboard row ("non-scoreboard stat" for the rest); for
/// the local player's character they also go to its own stats (0x9414c).
/// The values are taken to be totals for the game so far [guess].
/// </summary>
public sealed record NetCharacterStats(ushort Character, IReadOnlyList<(byte Stat, uint Value)> Stats, bool Unknown = false)
{
    public byte[] Write(MagClientVersion version)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(version.Messages.CharacterStats);
        writer.WriteU16(Character);
        writer.WriteU8((byte)Stats.Count);
        foreach ((byte stat, uint value) in Stats)
        {
            writer.WriteU8(stat);
            WriteVarint(writer, value);
        }
        if (version.Format != MagWireFormat.Retail100)
            writer.WriteBool(Unknown);
        return writer.ToArray();
    }

    /// <summary>7 bits a byte, least significant first, the top bit set on every byte but the last.</summary>
    public static void WriteVarint(ZipperBitWriter writer, uint value)
    {
        do
        {
            byte group = (byte)(value & 0x7f);
            value >>= 7;
            writer.WriteU8(value != 0 ? (byte)(group | 0x80) : group);
        } while (value != 0);
    }

    public static uint ReadVarint(ZipperBitReader reader)
    {
        uint value = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte group = reader.ReadU8();
            value |= (uint)(group & 0x7f) << shift;
            if ((group & 0x80) == 0)
                return value;
        }
    }
}

/// <summary>
/// One build's character stat ids (CharacterStatType), by name without the
/// kCharStat prefix, generated from its mage_g.elf by tools/re/charstats.py.
/// 2.12 renumbered them (EnemiesKilled 10 → 14, Deaths 12 → 16).
/// </summary>
public sealed class CharacterStatTypes
{
    [JsonPropertyName("stats")]
    public Dictionary<string, int> Stats { get; init; } = [];

    public byte IdOf(string name) =>
        Stats.TryGetValue(name, out int id) ? (byte)id : throw new InvalidOperationException($"this build has no stat {name}");
}
