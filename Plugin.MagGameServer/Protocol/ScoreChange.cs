using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetMessageScoreChange (1.00 0x207, 2.12 0x219): a team's points changed.
/// Marshal 1.00 0x457240, 2.12 0x3d99a4 [C]: the team (+6) in the build's
/// team bits (1.00 1 bit, 2.12 2: the same widths as the character's team,
/// <see cref="NetStructs.CharacterInfoTeamBits"/>), the team's new total as
/// an s16 (+8), the reason (+0xf, the low byte of the u32 at +0xc) in 3 bits,
/// anything above 6 sent as 0 (<see cref="Battle.ScoreChangeReasons"/>). The
/// game's server sends one to everyone for every change
/// (SimGameState::ChangeTeamPoints 1.00 0x7e7bc8). The client sets that
/// team's points on its GameState (1.00 handler 0x4cdae8 → 0x6c5634, which
/// also tells the UI) [C].
/// </summary>
public sealed record NetScoreChange(int Team, int Points, byte Reason)
{
    /// <summary>The reason's width; the marshal clamps it to 6.</summary>
    public const int ReasonBits = 3;

    public byte[] Write(MagMessageIds ids, int teamBits)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.ScoreChange);
        writer.WriteBits((uint)Team, teamBits);
        writer.WriteU16(unchecked((ushort)(short)Math.Clamp(Points, short.MinValue, short.MaxValue)));
        writer.WriteBits(Reason <= Battle.ScoreChangeReasons.Death ? Reason : 0u, ReasonBits);
        return writer.ToArray();
    }
}
