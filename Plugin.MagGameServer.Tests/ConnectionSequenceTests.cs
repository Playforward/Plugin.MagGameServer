using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.Medius.Tests;
using static Plugin.Medius.Tests.MagClientSteps;

using static Plugin.MagGameServer.Tests.TestTypes;
namespace Plugin.MagGameServer.Tests;

/// <summary>
/// Plays the retail client's join, step by step, as it was mapped live
/// (docs/PROTOCOL.md): lobby join, RT connect with the one-time key, the
/// server's plugin id and ProtocolInfo, the client's ProtocolInfo and claim,
/// and the game info that sends it to a level.
/// </summary>
[Collection(GameServerCollection.Name)]
public sealed class ConnectionSequenceTests(GameServerFixture fixture)
{
    /// <summary>The build the test title serves (its MagSettings.Protocol is the default, 1740).</summary>
    private static readonly MagClientVersion Retail = MagClientVersion.Retail;

    [Fact]
    public async Task Join_connect_claim_and_game_info()
    {
        await using MediusTestClient lobby = new(113);
        await LoginAsync(lobby, fixture.MapsPort, "MagDeployer", 44);
        SendJoinRequest(lobby, transId: 22);

        ZipperBitReader join = await ExpectPluginAsync(lobby, MagIds.Retail.JoinGameResponse);
        Assert.Equal(22, MapsEnvelope.Read(join).TransId);
        Assert.Equal(0, join.ReadU8());                         // success
        uint gameId = join.ReadU32();
        Assert.Equal(1, join.ReadU16());                        // client-server TCP
        Assert.Equal(1, join.ReadU16());
        Assert.Equal("127.0.0.1", ReadFixed(join, 16));
        Assert.Equal(fixture.MagGamePort, join.ReadU16());
        Assert.Equal(gameId, join.ReadU32());                   // world id
        string accessKey = ReadFixed(join, 17);
        Assert.NotEmpty(accessKey);
        join.ReadU32();                                         // piuid

        await using MediusTestClient game = new(113);
        await game.ConnectAsync(fixture.MagGamePort);
        await game.HandshakeAsync(LobbyFlowFixture.MagAppId, accessToken: accessKey, worldId: gameId);

        // The server speaks first: plugin id, then ProtocolInfo.
        await ExpectPluginAsync(game, MagIds.Retail.PluginId);
        ZipperBitReader protocol = await ExpectPluginAsync(game, MagIds.Retail.ProtocolInfo);
        Assert.Equal(1740u, protocol.ReadU32());

        // The join is confirmed on the lobby connection.
        ZipperBitReader confirm = await ExpectPluginAsync(lobby, MagIds.Retail.JoinGameConfirm);
        Assert.Equal(22, confirm.ReadI32());

        // The claim is answered with the level to load.
        SendPlugin(game, w => { w.WriteU16(MagIds.Retail.ClientClaimReservation); for (int i = 0; i < 48; i++) w.WriteU8(0); });
        ClientGameInfo info = ClientGameInfo.Read(await ExpectPluginAsync(game, MagIds.Retail.ClientGameInfo));
        Assert.Equal(0, info.ClientIndex);
        Assert.Equal("mag_sver_sup_final", info.Level);         // no soldier: SVER's Suppression level
        Assert.Equal(GameLevels.Sver, info.AttackingFaction);   // Suppression: SVER on both teams
        Assert.Equal(GameLevels.Sver, info.DefendingFaction);
        Assert.Equal([1000, 1000], info.StartingPoints);        // StartingPointsTeam0/1
        Assert.Equal(info.StartingPoints, info.Points);
        Assert.Equal(Retail.GameTypes.IdOf(MagGameTypes.Suppression), info.GameType);
    }

    /// <summary>
    /// Sabotage, Acquisition and Domination: a Raven and a Valor player queue
    /// (the test title's minimum is one a side); whichever queued first
    /// attacks the other's map, and the claim's answer names both PMCs.
    /// </summary>
    [Theory]
    [InlineData(MagGameTypes.Sabotage)]
    [InlineData(MagGameTypes.Acquisition)]
    [InlineData(MagGameTypes.Domination)]
    public async Task Two_PMCs_queueing_for_a_battle_share_a_game(string gameType)
    {
        int number = (int)Retail.GameTypes.IdOf(gameType)!.Value;
        ulong id = 80 + 2 * (ulong)number;
        await using MediusTestClient ravenLobby = new(113), valorLobby = new(113);
        await LoginAsync(ravenLobby, fixture.MapsPort, $"MagRaven{number}", id);
        await CreateCharacterAsync(ravenLobby, $"Raven{number}", GameLevels.Raven);
        await LoginAsync(valorLobby, fixture.MapsPort, $"MagValor{number}", id + 1);
        await CreateCharacterAsync(valorLobby, $"Valor{number}", GameLevels.Valor);

        SendJoinRequest(ravenLobby, transId: 5, gameType);      // waits for an opponent
        SendJoinRequest(valorLobby, transId: 6, gameType);
        (uint ravenGame, string ravenKey) = await ReadJoinAsync(ravenLobby, transId: 5);
        (uint valorGame, _) = await ReadJoinAsync(valorLobby, transId: 6);
        Assert.Equal(ravenGame, valorGame);

        await using MediusTestClient game = await ConnectAsync(ravenGame, ravenKey);
        SendPlugin(game, w => { w.WriteU16(MagIds.Retail.ClientClaimReservation); for (int i = 0; i < 48; i++) w.WriteU8(0); });
        ClientGameInfo info = ClientGameInfo.Read(await ExpectPluginAsync(game, MagIds.Retail.ClientGameInfo));
        Battle.GameTypeRules rules = Battle.GameData.For(Retail).GameTypes.Find(gameType)!;
        Assert.Equal(Retail.GameTypes.IdOf(gameType), info.GameType);
        // The two joins come in on separate connections, so either may be first in the queue.
        Assert.Equal([GameLevels.Valor, GameLevels.Raven], new int[] { info.AttackingFaction, info.DefendingFaction }.Order());
        Battle.GameLevelData level = rules.LevelOwnedBy(info.DefendingFaction)!;   // the defender's own map (1.00)
        Assert.Equal(level.Level, info.Level);
        Assert.Equal([level.StartingPoints(0), level.StartingPoints(1)], info.StartingPoints);
    }

    [Fact]
    public async Task Join_for_training_is_refused()
    {
        await using MediusTestClient lobby = new(113);
        await LoginAsync(lobby, fixture.MapsPort, "MagTrainee", 70);
        SendJoinRequest(lobby, transId: 4, MagGameTypes.Training);
        ZipperBitReader join = await ExpectPluginAsync(lobby, MagIds.Retail.JoinGameResponse);
        Assert.Equal(4, MapsEnvelope.Read(join).TransId);
        Assert.Equal(1, join.ReadU8());                         // failure
    }

    [Fact]
    public async Task Ready_client_gets_the_game_state_in_phase_2()
    {
        await using MediusTestClient lobby = new(113);
        await LoginAsync(lobby, fixture.MapsPort, "MagLoader", 46);
        await using MediusTestClient game = await JoinAndConnectAsync(lobby, transId: 4);
        SendPlugin(game, w => { w.WriteU16(MagIds.Retail.ClientClaimReservation); for (int i = 0; i < 48; i++) w.WriteU8(0); });
        await ExpectPluginAsync(game, MagIds.Retail.ClientGameInfo);

        SendPlugin(game, w => { w.WriteU16(MagIds.Retail.ClientReady); w.WriteBool(true); });
        ZipperBitReader update = await ExpectPluginAsync(game, MagIds.Retail.FieldUpdate);
        FieldUpdateHeader header = FieldUpdateHeader.Read(update, RetailTypes);
        Assert.Equal(1u, header.Sequence);
        Assert.Equal(0u, header.Nak);
        Assert.Equal(FieldUpdateHeader.ServerPeer, header.Peer);
        Assert.Equal(1u << RetailTypes.GameState, header.TypeMask);

        Assert.True(update.ReadBool());                         // an object of type 7
        Assert.Equal(GameStateObject.Index, update.ReadU16());
        Assert.True(update.ReadBool()); Assert.True(update.ReadBool());               // active = true
        Assert.True(update.ReadBool()); Assert.Equal(FieldUpdateHeader.ServerPeer, update.ReadU16()); // owner
        Assert.False(update.ReadBool());                        // u8
        Assert.False(update.ReadBool());                        // bitset<128>
        Assert.True(update.ReadBool()); Assert.Equal(GameStateObject.PhaseReady, update.ReadU16());
        for (int team = 0; team < 2; team++)
        {
            Assert.True(update.ReadBool()); Assert.NotEqual(0u, update.ReadU32()); // players' next spawn wave
            Assert.False(update.ReadBool());                    // user class 1's, not sent
        }
        Assert.True(update.ReadBool()); Assert.Equal(0, update.ReadU8());   // the global flags, none set
        Assert.False(update.ReadBool());                        // end of type 7
        Assert.True(update.BitsLeft < 8);

        // Then the player's squad and character, each in its own (truncated) update.
        ZipperBitReader squad = await ExpectPluginAsync(game, MagIds.Retail.FieldUpdate);
        FieldUpdateHeader squadHeader = FieldUpdateHeader.Read(squad, RetailTypes);
        Assert.Equal(2u, squadHeader.Sequence);
        Assert.Equal(1u << RetailTypes.Squad, squadHeader.TypeMask);
        Assert.True(squad.ReadBool());
        ushort squadIndex = squad.ReadU16();                    // the player's team's squad
        Assert.True(squad.ReadBool()); Assert.True(squad.ReadBool());   // active

        ZipperBitReader character = await ExpectPluginAsync(game, MagIds.Retail.FieldUpdate);
        FieldUpdateHeader characterHeader = FieldUpdateHeader.Read(character, RetailTypes);
        Assert.Equal(3u, characterHeader.Sequence);
        Assert.Equal(1u << RetailTypes.Character, characterHeader.TypeMask);
        Assert.True(character.ReadBool());
        Assert.Equal(0, character.ReadU16());                   // character 0
        Assert.True(character.ReadBool()); Assert.True(character.ReadBool());   // active
        Assert.True(character.ReadBool()); Assert.Equal(FieldUpdateHeader.ServerPeer, character.ReadU16()); // created server-owned
        Assert.False(character.ReadBool());                     // u16 +0xfc
        Assert.True(character.ReadBool());                      // character info
        int characterTeam = character.ReadBool() ? 1 : 0;      // team (alone in the game: either)
        Assert.Equal(characterTeam * RetailTypes.SquadsPerCompany, squadIndex); // the first squad of the team's company
        Assert.Equal((byte)GameLevels.Sver, character.ReadU8()); // no soldier: SVER
        Assert.Equal((byte)Battle.GameData.For(Retail).CharacterClasses.Mag, character.ReadU8());
        Assert.Equal("MagLoader", character.ReadString());
        Assert.Equal(0, character.ReadU16());                   // its player's client index: the first player is 0
        Assert.Equal(squadIndex, character.ReadU16());          // in that squad

        // Then handed to the player's client.
        ZipperBitReader owner = await ExpectPluginAsync(game, MagIds.Retail.FieldUpdate);
        Assert.Equal(characterHeader.Sequence + 1, FieldUpdateHeader.Read(owner, RetailTypes).Sequence);
        Assert.True(owner.ReadBool());
        Assert.Equal(0, owner.ReadU16());
        Assert.False(owner.ReadBool());                         // active unchanged
        Assert.True(owner.ReadBool()); Assert.Equal(0, owner.ReadU16());   // owner: client 0

        // Then every other squad of the game, each created once (ClientSwitches.AllSquadsAtClaim), before any platoon.
        HashSet<ushort> squads = [squadIndex];
        uint sequence = 5;
        ZipperBitReader preview;
        while (true)
        {
            ZipperBitReader next = await ExpectPluginAsync(game, MagIds.Retail.FieldUpdate);
            FieldUpdateHeader nextHeader = FieldUpdateHeader.Read(next, RetailTypes);
            Assert.Equal(sequence++, nextHeader.Sequence);
            if (nextHeader.TypeMask != 1u << RetailTypes.Squad)
            {
                preview = next;
                break;
            }
            Assert.True(next.ReadBool());
            Assert.True(squads.Add(next.ReadU16()));            // each squad once
            Assert.True(next.ReadBool()); Assert.True(next.ReadBool());     // active: created
        }
        Assert.True(squads.Count > 1);
        Assert.Equal(0, squads.Count % RetailTypes.SquadsPerCompany);    // whole companies: every squad of every team
        Assert.Equal(Enumerable.Range(0, squads.Count).Select(i => (ushort)i), squads.Order());

        // And told which spawn point the deploy screen previews: field 14, the squad's point.
        Assert.True(preview.ReadBool());
        Assert.Equal(0, preview.ReadU16());
        for (int field = 0; field < 14; field++)
            Assert.False(preview.ReadBool());
        Assert.True(preview.ReadBool());
        Assert.Equal(Battle.SquadSpawns.DefaultOf(null, squadIndex, RetailTypes) ?? 0u, preview.ReadBits(7));

        // Each client update is answered with the state again, without re-activating it.
        SendPlugin(game, w => { w.WriteU16(MagIds.Retail.FieldUpdate); new FieldUpdateHeader(1, 0, 0, 0, 1000).Write(w, RetailTypes); });
        ZipperBitReader again = await ExpectPluginAsync(game, MagIds.Retail.FieldUpdate);
        Assert.Equal(sequence, FieldUpdateHeader.Read(again, RetailTypes).Sequence);
        Assert.True(again.ReadBool());
        Assert.Equal(GameStateObject.Index, again.ReadU16());
        Assert.False(again.ReadBool());                         // active unchanged

        // Once the client enters the game, its updates are no longer answered with it.
        SendPlugin(game, w => w.WriteU16(MagIds.Retail.ClientEnterGame));
        SendPlugin(game, w => { w.WriteU16(MagIds.Retail.FieldUpdate); new FieldUpdateHeader(2, 0, 0, 0, 2000).Write(w, RetailTypes); });
        SendPlugin(game, w => { w.WriteU16(MagIds.Retail.NetTimeRequest); w.WriteU32(7); });
        await ExpectPluginAsync(game, MagIds.Retail.NetTimeResponse);
    }

    [Fact]
    public async Task Time_request_echoes_the_client_clock()
    {
        await using MediusTestClient lobby = new(113);
        await LoginAsync(lobby, fixture.MapsPort, "MagClock", 45);
        SendJoinRequest(lobby, transId: 3);
        ZipperBitReader join = await ExpectPluginAsync(lobby, MagIds.Retail.JoinGameResponse);
        MapsEnvelope.Read(join);
        join.ReadU8();
        uint gameId = join.ReadU32();
        join.ReadU16(); join.ReadU16(); ReadFixed(join, 16); join.ReadU16(); join.ReadU32();
        string accessKey = ReadFixed(join, 17);

        await using MediusTestClient game = new(113);
        await game.ConnectAsync(fixture.MagGamePort);
        await game.HandshakeAsync(LobbyFlowFixture.MagAppId, accessToken: accessKey, worldId: gameId);
        await ExpectPluginAsync(game, MagIds.Retail.PluginId);
        await ExpectPluginAsync(game, MagIds.Retail.ProtocolInfo);

        SendPlugin(game, w => { w.WriteU16(MagIds.Retail.NetTimeRequest); w.WriteU32(0x000E65B8); });
        ZipperBitReader time = await ExpectPluginAsync(game, MagIds.Retail.NetTimeResponse);
        time.ReadU32();                                         // server clock
        Assert.Equal(0x000E65B8u, time.ReadU32());
    }

    [Fact]
    public async Task Connect_without_a_reservation_is_refused()
    {
        await using MediusTestClient game = new(113);
        await game.ConnectAsync(fixture.MagGamePort);
        await Assert.ThrowsAnyAsync<Exception>(() => game.HandshakeAsync(LobbyFlowFixture.MagAppId, accessToken: "NOT-A-KEY", worldId: 1));
    }

    /// <summary>Joins from the lobby and connects to the game server with the one-time key, through the server's ProtocolInfo.</summary>
    private async Task<MediusTestClient> JoinAndConnectAsync(MediusTestClient lobby, int transId, string gameType = MagGameTypes.Suppression)
    {
        SendJoinRequest(lobby, transId, gameType);
        (uint gameId, string accessKey) = await ReadJoinAsync(lobby, transId);
        return await ConnectAsync(gameId, accessKey);
    }

    /// <summary>A successful NetJoinGameResponse: the game and the one-time key.</summary>
    private static async Task<(uint GameId, string AccessKey)> ReadJoinAsync(MediusTestClient lobby, int transId)
    {
        ZipperBitReader join = await ExpectPluginAsync(lobby, MagIds.Retail.JoinGameResponse);
        Assert.Equal(transId, MapsEnvelope.Read(join).TransId);
        Assert.Equal(0, join.ReadU8());
        uint gameId = join.ReadU32();
        join.ReadU16(); join.ReadU16(); ReadFixed(join, 16); join.ReadU16(); join.ReadU32();
        return (gameId, ReadFixed(join, 17));
    }

    /// <summary>Connects to the game server with the one-time key, through the server's ProtocolInfo.</summary>
    private async Task<MediusTestClient> ConnectAsync(uint gameId, string accessKey)
    {
        MediusTestClient game = new(113);
        await game.ConnectAsync(fixture.MagGamePort);
        await game.HandshakeAsync(LobbyFlowFixture.MagAppId, accessToken: accessKey, worldId: gameId);
        await ExpectPluginAsync(game, MagIds.Retail.PluginId);
        await ExpectPluginAsync(game, MagIds.Retail.ProtocolInfo);
        return game;
    }

    /// <summary>NetJoinGameRequest as the retail client sent it from the Suppression queue (u8 1, game type 3, u32 0, u8 0, u32 0).</summary>
    private static void SendJoinRequest(MediusTestClient lobby, int transId, string gameType = MagGameTypes.Suppression) =>
        SendPlugin(lobby, w =>
        {
            w.WriteU16(MagIds.Retail.JoinGameRequest);
            new MapsEnvelope { TransId = transId }.Write(w);
            new MagJoinGameRequest(1, Retail.GameTypes.IdOf(gameType)!.Value, 0, 0, 0).Write(w);
        });
}
