using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetClientGameInfoMessage (0x05 in 1.00, server → client), the answer to
/// the claim. Fields in wire order (demarshal 0x175d10; constructor 0x175c4c)
/// with where Zipper's server fills them (GameServer::GetGameInfoMessage
/// 0x79d8f0, then MagGameServer's override 0x90e034) and where the client's
/// game loader puts them (0x4db0f0, on the GameState entity at 0x1fbd810):
/// <list type="table">
/// <item><term>u16 +0x00</term><description>the client index the server gave the player; the client keeps it at object manager +0x88c2 (handler 0x1bb3c8) [C]</description></item>
/// <item><term>string +0x04</term><description>the bare level name; the client adds levels/ and .psarc [C, live]</description></item>
/// <item><term>u32 +0x24</term><description>the game's start time on the server clock, ms (server +0x568; the client stores it at GameState +0x20) [C]</description></item>
/// <item><term>s8 +0x28</term><description>team 0's PMC, the attacker: GameStatsBase's first faction whose role is attacking or both (0x3ab450); the client sets it as team 0's faction (0x6c5c54) [C]</description></item>
/// <item><term>s8 +0x2c</term><description>team 1's PMC, the defender: the first faction whose role is defending or both (0x3ab4b0); team 1's faction on the client [C]. Both are FactionType (reader 0x17de30 reads a byte and sign-extends it); the constructor's default is -1, no faction.</description></item>
/// <item><term>2 × u16 +0x30</term><description>per team, SimGameState's starting points (its table +0xa/+0xc, 0x7e5b34), which the game copies into the current points when it starts (0x7e6398) [C]; StartingPointsTeam0/1 of the game type's rules [guess: the table is filled from those rules]. The client keeps them at GameState +8 + 4 × team (0x6c5048) [C].</description></item>
/// <item><term>2 × u16 +0x34</term><description>per team, the current points (the table's first two words, 0x7e5b1c); the client sets them with 0x6c5634, which also tells the UI [C]</description></item>
/// <item><term>u8 +0x38</term><description>the game type, as the client numbers it (MagGameTypeTable): MagGameServer sets it from SimGameInfoObject +0x34, or 2 (256 players) without one; the client stores it at GameState +0x26 [C]</description></item>
/// </list>
/// Patch 2.12 splits it in two [C]:
/// <list type="bullet">
/// <item>type 5 is NetMessageClientReservationResponse (demarshal 0x16aa64):
/// the client index alone (a u16 at +6). Its handler (0x152690) stores it at
/// object manager +0x95d6 and completes the claim transaction.</item>
/// <item>NetMessageGameInfo (0x20C, demarshal 0x3d845c) carries the rest:
/// level string, start time u32, a u32 at +0x2c, four FactionType slots
/// (+0x30..+0x3c; 2.x has three-PMC Escalation), six u16 (+0x40..+0x4a),
/// the game type u8 (+0x4c) and a u8 (+0x4d). Taking the slots as teams
/// 0..3 and the u16 as three starting points then three current points,
/// like 1.00's two-team order, is a [guess].</item>
/// </list>
/// </summary>
public sealed record ClientGameInfo(ushort ClientIndex, string Level, uint StartTime, sbyte AttackingFaction, sbyte DefendingFaction,
    ushort[] StartingPoints, ushort[] Points, byte GameType)
{
    /// <summary>The two teams' entries in <see cref="StartingPoints"/> and <see cref="Points"/>: team 0 attacks, team 1 defends.</summary>
    public const int TeamCount = 2;

    /// <summary>FactionType's "no faction", the constructor's default for both PMCs.</summary>
    public const sbyte NoFaction = -1;

    /// <summary>Team 2's PMC in Escalation (<see cref="NoFaction"/> otherwise): the third of 2.12's slots.</summary>
    public sbyte ThirdFaction { get; init; } = NoFaction;

    /// <summary>2.12's GameInfo: the u32 at +0x2c, not understood yet.</summary>
    public uint Unknown2C { get; init; }

    /// <summary>2.12's GameInfo: the u8 at +0x4d, not understood yet.</summary>
    public byte Unknown4D { get; init; }

    /// <summary>2.12's GameInfo has four PMC slots and three teams' points.</summary>
    public const int Patch212FactionSlots = 4, Patch212Teams = 3;

    /// <summary>The messages that answer the claim, in the client build's layout, in sending order.</summary>
    public IReadOnlyList<byte[]> Write(MagClientVersion version)
    {
        MagMessageIds ids = version.Messages;
        if (version.Format == MagWireFormat.Retail100)
        {
            ZipperBitWriter writer = Start(ids.ClientGameInfo);
            writer.WriteU16(ClientIndex);
            writer.WriteString(Level);
            writer.WriteU32(StartTime);
            writer.WriteU8((byte)AttackingFaction);
            writer.WriteU8((byte)DefendingFaction);
            for (int team = 0; team < TeamCount; team++)
                writer.WriteU16(StartingPoints[team]);
            for (int team = 0; team < TeamCount; team++)
                writer.WriteU16(Points[team]);
            writer.WriteU8(GameType);
            return [writer.ToArray()];
        }
        if (ids.GameInfo is not { } gameInfo || ids.ClientReservationResponse is not { } reservation)
            throw new InvalidOperationException($"{version} has no GameInfo / ClientReservationResponse");
        // The game info first, so the level is known when the claim completes [guess: order not seen live].
        ZipperBitWriter info = Start(gameInfo);
        info.WriteString(Level);
        info.WriteU32(StartTime);
        info.WriteU32(Unknown2C);
        sbyte[] factions = [AttackingFaction, DefendingFaction, ThirdFaction];
        for (int slot = 0; slot < Patch212FactionSlots; slot++)
            info.WriteU8((byte)(slot < factions.Length ? factions[slot] : NoFaction));
        for (int team = 0; team < Patch212Teams; team++)
            info.WriteU16(team < StartingPoints.Length ? StartingPoints[team] : (ushort)0);
        for (int team = 0; team < Patch212Teams; team++)
            info.WriteU16(team < Points.Length ? Points[team] : (ushort)0);
        info.WriteU8(GameType);
        info.WriteU8(Unknown4D);
        ZipperBitWriter claimed = Start(reservation);
        claimed.WriteU16(ClientIndex);
        return [info.ToArray(), claimed.ToArray()];
    }

    private static ZipperBitWriter Start(ushort type)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(type);
        return writer;
    }

    /// <summary>Reads the message after its type, as the client's demarshal does.</summary>
    public static ClientGameInfo Read(ZipperBitReader reader)
    {
        ushort clientIndex = reader.ReadU16();
        string level = reader.ReadString();
        uint startTime = reader.ReadU32();
        sbyte attacking = (sbyte)reader.ReadU8();
        sbyte defending = (sbyte)reader.ReadU8();
        ushort[] starting = [reader.ReadU16(), reader.ReadU16()];
        ushort[] points = [reader.ReadU16(), reader.ReadU16()];
        return new ClientGameInfo(clientIndex, level, startTime, attacking, defending, starting, points, reader.ReadU8());
    }

    /// <summary>Reads 2.12's NetMessageGameInfo after its type (the client index comes separately, in type 5).</summary>
    public static ClientGameInfo ReadGameInfo(ZipperBitReader reader, ushort clientIndex)
    {
        string level = reader.ReadString();
        uint startTime = reader.ReadU32();
        uint unknown2C = reader.ReadU32();
        sbyte[] factions = [.. Enumerable.Range(0, Patch212FactionSlots).Select(_ => (sbyte)reader.ReadU8())];
        ushort[] starting = [.. Enumerable.Range(0, Patch212Teams).Select(_ => reader.ReadU16())];
        ushort[] points = [.. Enumerable.Range(0, Patch212Teams).Select(_ => reader.ReadU16())];
        byte gameType = reader.ReadU8();
        return new ClientGameInfo(clientIndex, level, startTime, factions[0], factions[1], starting, points, gameType)
        {
            ThirdFaction = factions[2],
            Unknown2C = unknown2C,
            Unknown4D = reader.ReadU8(),
        };
    }
}
