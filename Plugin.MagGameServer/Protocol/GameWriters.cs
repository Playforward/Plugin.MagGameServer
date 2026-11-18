using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>Server-to-client game messages, as Zipper bit-streams (type first).</summary>
public static class GameWriters
{
    /// <summary>
    /// NetMessageConfirmRespawnResult (1.00 0x212, 2.12 0x224) and
    /// NetMessageCancelRespawnResult (0x214, 0x226): the server's answer to
    /// the deploy screen's ConfirmRespawn / CancelRespawn, one bool at +6
    /// (2.12 marshal 0x3d3c28 and demarshal 0x3d3ab0, shared by both: the
    /// 1-bit reader 0xf7254) [C], true for done. Unanswered, the deploy
    /// screen locked up: X did nothing, no spawn point or loadout could be
    /// changed (live, 2026-11-03).
    /// </summary>
    public static byte[] RespawnResult(ushort type, bool ok)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(type);
        writer.WriteBool(ok);
        return writer.ToArray();
    }

    /// <summary>
    /// NetMessageCharacterStatsComplete (1.00 0x205, 2.12 0x216): the
    /// scoreboard is final. No body (its marshal and demarshal, 1.00
    /// 0x22d358 / 2.12 0x195c70, return at once) [C]. The client's
    /// MagNetClient dispatch (1.00 0x8e7a8 case 1, 2.12 0x6c96c) finalizes the
    /// GameScoreboard (1.00 0x769ac, 2.12 0x5b214: two flags, one of them
    /// ScoreboardIsFinalized), and the post game binds START, its only way
    /// out, once that is set (ui_postgame timerFunction → onBindStart). Retail
    /// sent it to everyone from MagGameServer::OnEndOfGame (1.00 0x910ba0),
    /// after the MVPs and every character's stats [C].
    /// </summary>
    public static byte[] CharacterStatsComplete(MagMessageIds ids)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.CharacterStatsComplete);
        return writer.ToArray();
    }

    /// <summary>
    /// NetMessageCharacterGameAwards (1.00 0x245, 2.12 0x25d): five u32
    /// (marshal 2.12 0x712334, the 32-bit writer 0xf7448; 1.00 0x8c4f58). The
    /// constructor (0x7123bc) zeroes all five; the game server's send to each
    /// player (0x73bfa4) copies its MagCharacterStats +0x74..+0x80, the
    /// ribbons won, into the last four and leaves the first 0 [C].
    /// </summary>
    public static byte[] CharacterGameAwards(MagMessageIds ids, IEnumerable<int> ribbons)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.CharacterGameAwards);
        writer.WriteU32(0);
        foreach (uint word in Battle.CharacterAwards.RibbonWords(ribbons))
            writer.WriteU32(word);
        return writer.ToArray();
    }

    /// <summary>
    /// NetMessageClockEndGameTime (2.12 0x20E): one u32 (marshal 0x10b690),
    /// when the game's clock runs out on the server clock; the HUD's
    /// NetClockEndGameTimer counts down to it in seconds (0x4a301c) [C]. 1.00
    /// has no such message and no game with a clock.
    /// </summary>
    public static byte[]? ClockEndGameTime(MagMessageIds ids, uint endsAt)
    {
        if (ids.ClockEndGameTime is not { } type)
            return null;
        ZipperBitWriter writer = new();
        writer.WriteU16(type);
        writer.WriteU32(endsAt);
        return writer.ToArray();
    }

    /// <summary>NetTimeResponse: the server clock, then the request's userData echoed (field order from its Dump, "timeStamp=%u userData=%u").</summary>
    public static byte[] NetTimeResponse(MagMessageIds ids, uint timeStamp, uint userData)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.NetTimeResponse);
        writer.WriteU32(timeStamp);
        writer.WriteU32(userData);
        return writer.ToArray();
    }

    /// <summary>NetMessagePingResp: the PingReq's transaction id echoed (both marshal through 0x154f00).</summary>
    public static byte[] PingResponse(MagMessageIds ids, uint transId)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.PingResponse);
        writer.WriteU32(transId);
        return writer.ToArray();
    }
}

/// <summary>MAG's PMCs as the game numbers them.</summary>
public static class GameLevels
{
    /// <summary>Faction ids (FactionType: Green, Black, Red): Valor 0, Raven 1, SVER 2.</summary>
    public const int Valor = 0, Raven = 1, Sver = 2;

    /// <summary>Every PMC, in id order.</summary>
    public static readonly IReadOnlyList<int> Factions = [Valor, Raven, Sver];
}
