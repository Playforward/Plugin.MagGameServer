using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetMessageDeath (1.00 0x210?, 2.12 0x20F): the server tells the clients a
/// character died. Demarshal 1.00 0x454440, 2.12 0x3d58f0, the same reads
/// [C]: u16 +0x06, u16 +0x08, u8 +0x70, 32 bits +0x10, bool +0x14, bool
/// +0x15. Zipper's server builds it from a killer handle and a victim handle
/// (2.12 0x669030: the second gets the victim-only handling, 0x6899c4) and
/// fills it through its game's virtual +0xb4 with (killer, victim), so the
/// two u16 are taken to be the killer's and the victim's character indexes
/// in that order [guess]. The rest is sent as zero until it is known.
/// </summary>
public sealed record NetDeath(ushort Killer, ushort Victim, byte Unknown70 = 0, uint Unknown10 = 0, bool Unknown14 = false, bool Unknown15 = false)
{
    public byte[] Write(MagMessageIds ids)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.Death);
        writer.WriteU16(Killer);
        writer.WriteU16(Victim);
        writer.WriteU8(Unknown70);
        writer.WriteU32(Unknown10);
        writer.WriteBool(Unknown14);
        writer.WriteBool(Unknown15);
        return writer.ToArray();
    }
}
