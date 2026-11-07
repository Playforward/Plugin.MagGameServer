using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetMessageEndOfGame (1.00 0x1fe, 2.12 0x20d): the game is over. Marshal
/// 1.00 0x457334, 2.12 0x3d9814 [C]: the winning team (+6) in the build's
/// team bits (1.00 1, 2.12 2, like <see cref="NetScoreChange"/>), major
/// victory (bool +7), and the game time the end-of-game countdown runs out
/// (u32 +8). SimGameState::SendEndOfGame (1.00 0x7e5bc8) fills them from
/// EndGame's winner (+0x5c), major victory (+0x60) and end time (+0x64 =
/// now + EndGameDelay), and sends it to everyone from EndGame (0x7e6730) or
/// to one player joining later (0x79bdcc) [C]. The client's handler
/// (GameNetClient::NetMessage_EndOfGame, 0x4d269c: "end of game countdown
/// set to conclude at game time %u") marks the game ended and keeps the team
/// and the time [C].
/// </summary>
public sealed record NetEndOfGame(int Winner, bool MajorVictory, uint EndsAt)
{
    public byte[] Write(MagMessageIds ids, int teamBits)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.EndOfGame);
        writer.WriteBits((uint)Winner, teamBits);
        writer.WriteBool(MajorVictory);
        writer.WriteU32(EndsAt);
        return writer.ToArray();
    }
}
