using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetCorrectionAckMessage (0x09, client → server; Zipper's server handles
/// it in GameServer::HandleCorrectionAck, "Handling NetCorrectionAckMessage
/// from peer %d.  %d total ack(s)"): the client confirms the corrections it
/// applied to fields it owns. After the type: a u8 count, then per entry the
/// update's seqno, a u32, the object type (u8), its index (u16) and the field
/// (u8) [live: "04 | 00000013 00000012 03 0000 04 | ..." for fields 4–7 of
/// character 0 from our update 0x13].
/// </summary>
public sealed record CorrectionAck(IReadOnlyList<CorrectionAckEntry> Entries)
{
    public static CorrectionAck Read(ZipperBitReader reader)
    {
        int count = reader.ReadU8();
        List<CorrectionAckEntry> entries = new(count);
        for (int i = 0; i < count; i++)
            entries.Add(new CorrectionAckEntry(reader.ReadU32(), reader.ReadU32(), reader.ReadU8(), reader.ReadU16(), reader.ReadU8()));
        return new CorrectionAck(entries);
    }
}

/// <param name="Sequence">The seqno of the server update the correction came in.</param>
/// <param name="Unknown">A u32 that grows between acks (0x12, 0x38, 0x4A seen) [guess: the client's own update seqno].</param>
/// <param name="ObjectType">The object's type (<see cref="NetObjectTypes"/>).</param>
/// <param name="Index">The object's index.</param>
/// <param name="Field">The field, in registration order.</param>
public readonly record struct CorrectionAckEntry(uint Sequence, uint Unknown, byte ObjectType, ushort Index, byte Field);
