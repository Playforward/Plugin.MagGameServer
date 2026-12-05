using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// The queue (MagBattleServer.Queue and MagMatchmaker): players wait per
/// game type and PMC until two sides can be formed; the longest-waiting PMC
/// attacks; with owned maps (1.00) the map's owner defends and Suppression
/// is one PMC against itself; with neutral maps any two PMCs meet.
/// </summary>
public sealed class MatchmakingTests
{
    private int _nextAccount = 1;

    /// <summary>One player a side is enough with a minimum of 2.</summary>
    /// <summary>1.00's game creation table: every map belongs to a PMC (MapSelection Owner).</summary>
    private static readonly GameTypes RetailTable = GameData.For(MagClientVersion.Retail).GameTypes;

    private static MagMatchmakingSettings Minimum(int players) => new()
    {
        MinPlayers = { ["GameType64"] = players, ["GameType128"] = players, ["GameType256"] = players, ["GameTypeFactionExercise"] = players },
    };

    private static readonly GameTypes PatchTable = GameData.For(MagClientVersion.Patch212).GameTypes;

    private static MagMatchmakingSettings MinimumOfEscalation(int players) => new() { MinPlayers = { ["GameType_96_Sabotage"] = players } };

    /// <summary>
    /// With bots on and a minimum of one, one person starts Sabotage alone:
    /// their PMC on one side, another PMC with nobody in it on the other (bots
    /// fill it). With bots off they wait for a second PMC, as before.
    /// </summary>
    [Fact]
    public void One_person_starts_Sabotage_against_a_PMC_of_bots_only_when_bots_are_on()
    {
        MagBattleServer withBots = new(PatchTable, matchmaking: Minimum(1), botsFill: () => true);
        Waiter alone = Queue(withBots, GameLevels.Raven, MagGameTypes.Sabotage);
        Assert.True(alone.Answered);
        MagReservation seat = Claim(withBots, alone);
        MagGame game = seat.Game;
        Assert.Equal(GameLevels.Raven, game.FactionOf(seat.Team));
        Assert.NotEqual(game.FactionOf(0), game.FactionOf(1));
        Assert.Equal(0, game.PlayersOn(1 - seat.Team));

        MagBattleServer withoutBots = new(PatchTable, matchmaking: Minimum(1));
        Assert.False(Queue(withoutBots, GameLevels.Raven, MagGameTypes.Sabotage).Answered);
    }

    /// <summary>Escalation has all three PMCs, each on its own team, and a small minimum starts without one of them.</summary>
    [Fact]
    public void Escalation_seats_every_PMC_on_a_team_of_its_own()
    {
        MagBattleServer server = new(PatchTable, matchmaking: MinimumOfEscalation(3));
        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Escalation);
        Waiter valor = Queue(server, GameLevels.Valor, MagGameTypes.Escalation);
        Assert.False(valor.Answered);
        Waiter sver = Queue(server, GameLevels.Sver, MagGameTypes.Escalation);
        Assert.True(raven.Answered && valor.Answered && sver.Answered);
        MagReservation r = Claim(server, raven), v = Claim(server, valor), s = Claim(server, sver);
        Assert.Same(r.Game, v.Game);
        Assert.Same(r.Game, s.Game);
        Assert.Equal([0, 1, 2], new[] { r.Team, v.Team, s.Team });
        Assert.Equal(3, r.Game.TeamCount);
        Assert.Equal(GameLevels.Sver, r.Game.ThirdFaction);
        Assert.Equal([800, 800, 800], r.Game.Score.Points.Select(p => (int)p));
        Assert.Equal(1200000u + r.Game.StartTime, r.Game.Score.ClockEndsAt);
    }

    [Fact]
    public void Two_players_can_start_Escalation_for_a_test_with_a_low_minimum()
    {
        MagBattleServer server = new(PatchTable, matchmaking: MinimumOfEscalation(2));
        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Escalation);
        Waiter valor = Queue(server, GameLevels.Valor, MagGameTypes.Escalation);
        Assert.True(raven.Answered && valor.Answered);
        Assert.Equal(3, Claim(server, raven).Game.TeamCount);
    }

    [Fact]
    public void A_lone_player_waits_until_another_PMC_queues()
    {
        MagBattleServer server = new(RetailTable, matchmaking: Minimum(2));
        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Sabotage);
        Assert.False(raven.Answered);
        Assert.Single(server.Waiting);

        // Another Raven player doesn't make a game: Sabotage is two PMCs.
        Waiter raven2 = Queue(server, GameLevels.Raven, MagGameTypes.Sabotage);
        Assert.False(raven2.Answered);

        Waiter valor = Queue(server, GameLevels.Valor, MagGameTypes.Sabotage);
        Assert.True(raven.Answered && valor.Answered && raven2.Answered);
        MagReservation r = Claim(server, raven), v = Claim(server, valor), r2 = Claim(server, raven2);
        Assert.Same(r.Game, v.Game);
        Assert.Same(r.Game, r2.Game);
        Assert.Equal([0, 1, 0], new[] { r.Team, v.Team, r2.Team });
        Assert.Equal(GameLevels.Raven, r.Game.AttackingFaction);   // Raven waited longest
        Assert.Equal(GameLevels.Valor, r.Game.DefendingFaction);   // on the defender's own map (1.00)
        Assert.Equal("mag_kennicott_final", r.Game.Level);
        Assert.Empty(server.Waiting);
    }

    /// <summary>The PMC whose first player has waited longest attacks; the defender is the longest-waiting of the others.</summary>
    /// <summary>
    /// 2.12's multiqueue: a player queued for several game types goes into
    /// the first that forms, and leaves the other queues.
    /// </summary>
    [Fact]
    public void A_multiqueued_player_takes_the_first_game_that_forms()
    {
        MagBattleServer server = new(RetailTable, matchmaking: Minimum(2));
        Waiter both = new(Request(GameLevels.Raven, MagGameTypes.Sabotage, MagGameTypes.Suppression));
        server.Queue(both.Request, both.Answer);
        Assert.False(both.Answered);

        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Suppression);   // Suppression forms; Sabotage still needs Valor or SVER
        Assert.Equal(MagGameTypes.Suppression, Claim(server, both).GameType, StringComparer.OrdinalIgnoreCase);
        Assert.Same(Claim(server, both).Game, Claim(server, raven).Game);
        Assert.Empty(server.Waiting);
    }

    /// <summary>Game types the server can't host are dropped; a request with none left is turned away.</summary>
    [Fact]
    public void Unhostable_game_types_are_dropped_from_a_multiqueue()
    {
        MagBattleServer server = new(RetailTable, matchmaking: Minimum(2));
        Waiter training = new(Request(GameLevels.Raven, "Training"));
        server.Queue(training.Request, training.Answer);
        Assert.True(training.Answered);
        Assert.Null(training.Ticket);

        Waiter mixed = new(Request(GameLevels.Raven, "Training", MagGameTypes.Suppression));
        server.Queue(mixed.Request, mixed.Answer);
        Assert.False(mixed.Answered);
        Assert.Single(server.Waiting);
    }

    [Fact]
    public void The_longest_waiting_PMC_attacks()
    {
        MagBattleServer server = new(RetailTable, matchmaking: Minimum(4));   // the defender's own map (1.00)
        Waiter valor1 = Queue(server, GameLevels.Valor, MagGameTypes.Acquisition);
        Waiter sver1 = Queue(server, GameLevels.Sver, MagGameTypes.Acquisition);
        Waiter raven1 = Queue(server, GameLevels.Raven, MagGameTypes.Acquisition);
        Queue(server, GameLevels.Raven, MagGameTypes.Acquisition);
        Assert.Empty(server.Games);                                 // each side needs 2

        Queue(server, GameLevels.Sver, MagGameTypes.Acquisition);        // SVER has 2, Raven has 2, Valor 1
        MagGame game = Claim(server, sver1).Game;
        Assert.Equal(GameLevels.Sver, game.AttackingFaction);        // SVER's first player waited longer than Raven's
        Assert.Equal(GameLevels.Raven, game.DefendingFaction);
        Assert.Equal("mag_panama_military_base_final", game.Level);  // Raven's Acquisition map
        Assert.True(raven1.Answered);
        Assert.False(valor1.Answered);
    }

    [Fact]
    public void Suppression_is_one_PMC_against_itself_on_its_own_map()
    {
        MagBattleServer server = new(RetailTable, matchmaking: Minimum(2));
        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Suppression);
        Waiter valor = Queue(server, GameLevels.Valor, MagGameTypes.Suppression);
        Assert.False(raven.Answered || valor.Answered);              // 1.00: Raven and Valor never share one

        Waiter raven2 = Queue(server, GameLevels.Raven, MagGameTypes.Suppression);
        MagReservation a = Claim(server, raven), b = Claim(server, raven2);
        Assert.Same(a.Game, b.Game);
        Assert.Equal("mag_raven_sup_final", a.Game.Level);
        Assert.Equal((GameLevels.Raven, GameLevels.Raven), (a.Game.AttackingFaction, a.Game.DefendingFaction));
        Assert.Equal([0, 1], new[] { a.Team, b.Team });
        Assert.False(valor.Answered);
    }

    /// <summary>A minimum of 1 lets a lone player start a Suppression game, e.g. to test on one machine.</summary>
    [Fact]
    public void A_minimum_of_one_starts_Suppression_alone()
    {
        MagBattleServer server = new(matchmaking: Minimum(1));
        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Suppression);
        Assert.Equal(0, Claim(server, raven).Team);
        Assert.False(Queue(server, GameLevels.Raven, MagGameTypes.Sabotage).Answered);  // battles still need two PMCs
    }

    /// <summary>Patch 1.07 and later (2.12's table): any two PMCs meet in Suppression, on any of its maps.</summary>
    [Fact]
    public void Neutral_maps_let_two_PMCs_share_Suppression()
    {
        MagBattleServer server = new(matchmaking: Minimum(2));
        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Suppression);
        Waiter valor = Queue(server, GameLevels.Valor, MagGameTypes.Suppression);
        MagReservation r = Claim(server, raven), v = Claim(server, valor);
        Assert.Same(r.Game, v.Game);
        Assert.Equal((GameLevels.Raven, GameLevels.Valor), (r.Game.AttackingFaction, r.Game.DefendingFaction));
        // 2.12 picks Suppression maps at random (m_mapSelectionType Random).
        Assert.Contains(r.Game.Level, server.GameTypes.Find(MagGameTypes.Suppression)!.Levels.Select(l => l.Level));
    }

    /// <summary>Once a game runs, a player of either of its PMCs joins it at once while their side has room.</summary>
    [Fact]
    public void Late_joiners_go_straight_into_a_running_game()
    {
        MagBattleServer server = new(matchmaking: Minimum(2));
        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Domination);
        Queue(server, GameLevels.Sver, MagGameTypes.Domination);
        MagGame game = Claim(server, raven).Game;

        Waiter late = Queue(server, GameLevels.Sver, MagGameTypes.Domination);
        Assert.Same(game, Claim(server, late).Game);
        Assert.Equal(1, Claim(server, late).Team);
        Assert.False(Queue(server, GameLevels.Valor, MagGameTypes.Domination).Answered);   // Valor isn't in it
    }

    /// <summary>A team holds m_maxPlayers / 2; a new game forms only from players still waiting.</summary>
    [Fact]
    public void A_full_side_leaves_the_rest_waiting()
    {
        MagBattleServer server = new(matchmaking: Minimum(2));
        GameTypeRules sabotage = server.GameTypes.Find(MagGameTypes.Sabotage)!;
        for (int i = 0; i < sabotage.MaxPlayersPerTeam + 1; i++)
            Queue(server, GameLevels.Raven, MagGameTypes.Sabotage);
        Queue(server, GameLevels.Valor, MagGameTypes.Sabotage);
        MagGame game = Assert.Single(server.Games);
        Assert.Equal(sabotage.MaxPlayersPerTeam, game.PlayersOn(0));
        Assert.Single(server.Waiting);                                // the 33rd Raven player
    }

    [Fact]
    public void Cancelling_leaves_the_queue()
    {
        MagBattleServer server = new(matchmaking: Minimum(2));
        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Sabotage);
        Assert.True(server.Cancel(raven.Request.AccountId));
        Assert.False(server.Cancel(raven.Request.AccountId));
        Queue(server, GameLevels.Valor, MagGameTypes.Sabotage);
        Assert.False(raven.Answered);
        Assert.Empty(server.Games);
    }

    /// <summary>Players whose lobby session has gone are dropped instead of being given a seat.</summary>
    [Fact]
    public void Players_who_left_the_lobby_are_dropped()
    {
        HashSet<int> gone = [];
        MagBattleServer server = new(matchmaking: Minimum(2), stillWaiting: r => !gone.Contains(r.AccountId));
        Waiter raven = Queue(server, GameLevels.Raven, MagGameTypes.Sabotage);
        gone.Add(raven.Request.AccountId);
        Waiter valor = Queue(server, GameLevels.Valor, MagGameTypes.Sabotage);
        Assert.False(raven.Answered || valor.Answered);
        Assert.Equal([valor.Request.AccountId], server.Waiting.Select(w => w.Request.AccountId));
    }

    /// <summary>Without an override a game waits for the table's m_minPlayers (52 for Sabotage).</summary>
    [Fact]
    public void The_game_data_minimum_applies_by_default()
    {
        MagBattleServer server = new();
        Assert.Equal(52, server.MinPlayers(server.GameTypes.Find(MagGameTypes.Sabotage)!));
        Queue(server, GameLevels.Raven, MagGameTypes.Sabotage);
        Queue(server, GameLevels.Valor, MagGameTypes.Sabotage);
        Assert.Empty(server.Games);
    }

    [Fact]
    public void Training_has_no_game()
    {
        Waiter trainee = Queue(new MagBattleServer(matchmaking: Minimum(1)), GameLevels.Raven, MagGameTypes.Training);
        Assert.True(trainee.Answered);
        Assert.Null(trainee.Ticket);
    }

    /// <summary>Queueing again replaces the player's earlier place instead of holding two.</summary>
    [Fact]
    public void Queueing_again_keeps_one_place()
    {
        MagBattleServer server = new(matchmaking: Minimum(2));
        MagJoinRequest request = Request(GameLevels.Raven, MagGameTypes.Sabotage);
        server.Queue(request, _ => { });
        server.Queue(request, _ => { });
        Assert.Single(server.Waiting);
    }

    private sealed class Waiter(MagJoinRequest request)
    {
        public MagJoinRequest Request { get; } = request;
        public bool Answered { get; private set; }
        public MagJoinTicket? Ticket { get; private set; }
        public void Answer(MagJoinTicket? ticket) { Assert.False(Answered); Answered = true; Ticket = ticket; }
    }

    private Waiter Queue(MagBattleServer server, int faction, string gameType)
    {
        Waiter waiter = new(Request(faction, gameType));
        server.Queue(waiter.Request, waiter.Answer);
        return waiter;
    }

    /// <summary>The seat the waiter was given (a reservation lookup that leaves the game's held seat alone).</summary>
    private static MagReservation Claim(MagBattleServer server, Waiter waiter)
    {
        Assert.NotNull(waiter.Ticket);
        MagGame game = server.Games.Single(g => g.Id == waiter.Ticket!.GameId);
        return game.Held.Single(r => r.AccessKey == waiter.Ticket!.AccessKey);
    }

    private MagJoinRequest Request(int faction, params string[] gameTypes)
    {
        int account = _nextAccount++;
        MagCharacter soldier = new() { Name = $"soldier{account}", Faction = (sbyte)faction };
        return new MagJoinRequest(account, $"player{account}", TransId: account, Lobby: null!, soldier, gameTypes);
    }
}

public sealed class ClientGameInfoTests
{
    /// <summary>The fields in the order the client's demarshal (0x175d10) reads them.</summary>
    [Fact]
    public void Client_game_info_is_written_in_demarshal_order()
    {
        ClientGameInfo info = new(3, "mag_kennicott_final", 0x01020304, GameLevels.Raven, GameLevels.Valor, [1200, 1000], [1100, 900], (byte)MagClientVersion.Retail.GameTypes.IdOf(MagGameTypes.Sabotage)!.Value);
        byte[] bytes = Assert.Single(info.Write(MagClientVersion.Retail));

        Plugin.Medius.Extensions.Zipper.ZipperBitReader reader = new(bytes);
        Assert.Equal(Plugin.Medius.Tests.MagIds.Retail.ClientGameInfo, reader.ReadU16());
        Assert.Equal(3, reader.ReadU16());
        Assert.Equal("mag_kennicott_final", reader.ReadString());
        Assert.Equal(0x01020304u, reader.ReadU32());
        Assert.Equal(GameLevels.Raven, reader.ReadU8());        // team 0's PMC (s8)
        Assert.Equal(GameLevels.Valor, reader.ReadU8());        // team 1's PMC (s8)
        Assert.Equal(1200, reader.ReadU16());                   // starting points, team 0
        Assert.Equal(1000, reader.ReadU16());                   // team 1
        Assert.Equal(1100, reader.ReadU16());                   // points, team 0
        Assert.Equal(900, reader.ReadU16());                    // team 1
        Assert.Equal(info.GameType, reader.ReadU8());
        Assert.True(reader.BitsLeft < 8);

        reader = new(bytes);
        reader.ReadU16();
        ClientGameInfo read = ClientGameInfo.Read(reader);
        Assert.Equal(info.Level, read.Level);
        Assert.Equal((info.AttackingFaction, info.DefendingFaction, info.GameType), (read.AttackingFaction, read.DefendingFaction, read.GameType));
        Assert.Equal(info.StartingPoints, read.StartingPoints);
        Assert.Equal(info.Points, read.Points);
    }

    /// <summary>A game state's wave times: two teams' in 1.00, three in 2.12 (0x3d058c), so that the flags land on their own field.</summary>
    [Theory]
    [InlineData(2, 4)]
    [InlineData(3, 6)]
    public void The_game_state_has_a_wave_time_per_team_of_the_build(int teams, int waveFields)
    {
        GameStateObject state = new() { TeamSlots = teams, GlobalFlags = 1 };
        Plugin.Medius.Extensions.Zipper.ZipperBitWriter writer = new();
        state.Write(new FieldWriter(writer), activate: false);
        Plugin.Medius.Extensions.Zipper.ZipperBitReader reader = new(writer.ToArray());
        Assert.False(reader.ReadBool());
        Assert.True(reader.ReadBool()); reader.ReadU16();              // owner
        Assert.False(reader.ReadBool()); Assert.False(reader.ReadBool());
        Assert.True(reader.ReadBool()); reader.ReadU16();              // phase
        for (int i = 0; i < waveFields; i++)
            Assert.False(reader.ReadBool());
        Assert.True(reader.ReadBool());
        Assert.Equal(1, reader.ReadU8());
    }

    [Fact]
    public void Game_info_carries_the_third_PMC()
    {
        ClientGameInfo info = new(0, "mag_3fsabotage_raven_final", 0, 1, 0, [800, 800, 800], [800, 800, 800], 1) { ThirdFaction = 2 };
        byte[] message = info.Write(MagClientVersion.Patch212)[0];
        Plugin.Medius.Extensions.Zipper.ZipperBitReader reader = new(message);
        reader.ReadU16();
        ClientGameInfo read = ClientGameInfo.ReadGameInfo(reader, 0);
        Assert.Equal(2, read.ThirdFaction);
    }

    /// <summary>"No faction" (the constructor's default) goes out as the signed byte -1.</summary>
    [Fact]
    public void No_faction_is_minus_one()
    {
        byte[] bytes = new ClientGameInfo(0, "", 0, ClientGameInfo.NoFaction, ClientGameInfo.NoFaction, [0, 0], [0, 0], (byte)MagClientVersion.Retail.GameTypes.IdOf(MagGameTypes.Domination)!.Value).Write(MagClientVersion.Retail)[0];
        Plugin.Medius.Extensions.Zipper.ZipperBitReader reader = new(bytes);
        reader.ReadU16();
        Assert.Equal(ClientGameInfo.NoFaction, ClientGameInfo.Read(reader).AttackingFaction);
    }
}

/// <summary>Patch 2.12 splits the claim's answer (type 5 = the client index, 0x16aa64; NetMessageGameInfo 0x20C, 0x3d845c).</summary>
public sealed class Patch212GameInfoTests
{
    private static readonly MagClientVersion Patch = MagClientVersion.Patch212;

    [Fact]
    public void Claim_answer_is_game_info_then_the_reservation_response()
    {
        byte escalation = (byte)Patch.GameTypes.IdOf(MagGameTypes.Escalation)!.Value;
        ClientGameInfo info = new(3, "mag_kennicott_final", 0x01020304, GameLevels.Raven, GameLevels.Valor, [1200, 1000], [1100, 900], escalation);
        IReadOnlyList<byte[]> messages = info.Write(Patch);
        Assert.Equal(2, messages.Count);

        Plugin.Medius.Extensions.Zipper.ZipperBitReader game = new(messages[0]);
        Assert.Equal((ushort)0x20C, game.ReadU16());
        ClientGameInfo read = ClientGameInfo.ReadGameInfo(game, clientIndex: 3);
        Assert.Equal((info.Level, info.StartTime, info.AttackingFaction, info.DefendingFaction, escalation),
            (read.Level, read.StartTime, read.AttackingFaction, read.DefendingFaction, read.GameType));
        Assert.Equal([1200, 1000, 0], read.StartingPoints.Select(p => (int)p));
        Assert.Equal([1100, 900, 0], read.Points.Select(p => (int)p));
        Assert.True(game.BitsLeft < 8);

        Plugin.Medius.Extensions.Zipper.ZipperBitReader claimed = new(messages[1]);
        Assert.Equal((ushort)0x05, claimed.ReadU16());
        Assert.Equal(3, claimed.ReadU16());
        Assert.True(claimed.BitsLeft < 8);
    }

    [Fact]
    public void Each_build_has_its_game_data()
    {
        GameData retail = GameData.For(MagClientVersion.Retail), patch = GameData.For(Patch);
        Assert.Null(retail.GameTypes.Find(MagGameTypes.Escalation));
        Assert.NotNull(patch.GameTypes.Find(MagGameTypes.Escalation));
        Assert.Equal(MapSelection.Owner, retail.GameTypes.Find(MagGameTypes.Sabotage)!.MapSelection);
        Assert.Equal(MapSelection.Random, patch.GameTypes.Find(MagGameTypes.Sabotage)!.MapSelection);
        // 2.x added items (1.00's skill table names light_ammo_pack, but its item list has none).
        Assert.DoesNotContain(retail.Items.All, i => i.Name == "light_ammo_pack");
        Assert.Contains(patch.Items.All, i => i.Name == "light_ammo_pack");
        Assert.NotNull(patch.CharacterClasses.Find(GameLevels.Raven, patch.CharacterClasses.Mag));
        Assert.NotNull(patch.Ammo.FindProjectile("grenade_frag_black_ammo"));
    }
}

/// <summary>Several players in one game: each gets their own client index and character slot.</summary>
public sealed class SeatingTests
{
    private static MagReservation Reservation(MagGame game, int account, int team) =>
        new($"key{account}", account, $"player{account}", game.Id, (uint)account, DateTime.UtcNow.AddMinutes(1), account) { Game = game, Team = team };

    [Fact]
    public void Seated_players_get_the_lowest_free_client_index()
    {
        GameTypes table = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).GameTypes;
        GameTypeRules rules = table.Find(Plugin.Medius.Extensions.Mag.MagGameTypes.Sabotage)!;
        MagGame game = new(1, rules, rules.Levels[0], GameLevels.Valor, GameLevels.Raven, 0);
        MagReservation a = Reservation(game, 1, 0), b = Reservation(game, 2, 1), c = Reservation(game, 3, 1);
        game.Seat(a);
        game.Seat(b);
        Assert.Equal((0, 1), (a.ClientIndex, b.ClientIndex));
        Assert.Equal((a.ClientIndex, b.ClientIndex), (a.CharacterIndex, b.CharacterIndex));

        game.Unseat(a);
        game.Seat(c);
        Assert.Equal(0, c.ClientIndex);                         // a's index is free again
    }

    /// <summary>A full Domination (256) seated from client 1 on: the last seat takes 0, not 256.</summary>
    [Fact]
    public void A_full_game_never_seats_a_client_past_its_player_count()
    {
        GameTypes table = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).GameTypes;
        GameTypeRules rules = table.Find(Plugin.Medius.Extensions.Mag.MagGameTypes.Domination)!;
        MagGame game = new(1, rules, rules.Levels[0], GameLevels.Valor, GameLevels.Raven, 0);
        int players = rules.MaxPlayersPerTeam * game.TeamCount;
        Assert.Equal(256, players);
        List<MagReservation> seats = [.. Enumerable.Range(1, players).Select(i => Reservation(game, i, i % 2))];
        foreach (MagReservation seat in seats)
            game.Seat(seat, firstIndex: 1);
        Assert.Equal(Enumerable.Range(0, players).Select(i => (ushort)i), seats.Select(s => s.ClientIndex).Order());
        Assert.Equal(0, seats[^1].ClientIndex);
    }

    /// <summary>A squad lists its members' character indexes in its member slots, after active and owner.</summary>
    [Fact]
    public void Squad_writes_one_slot_per_member()
    {
        Plugin.Medius.Extensions.Zipper.ZipperBitWriter writer = new();
        new SquadObject { Index = 1, Members = [2, 5] }.Write(new FieldWriter(writer));
        Plugin.Medius.Extensions.Zipper.ZipperBitReader reader = new(writer.ToArray());
        Assert.True(reader.ReadBool()); Assert.True(reader.ReadBool());                      // active
        Assert.True(reader.ReadBool()); Assert.Equal(FieldUpdateHeader.ServerPeer, reader.ReadU16());
        Assert.True(reader.ReadBool()); Assert.Equal(2, reader.ReadU16());
        Assert.True(reader.ReadBool()); Assert.Equal(5, reader.ReadU16());
        Assert.True(reader.BitsLeft < 8);
    }
}
