using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Maps;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.Medius.RT.Models;
using Plugin.Medius.Tests;
using static Plugin.Medius.Tests.MagClientSteps;
using static Plugin.MagGameServer.Tests.TestTypes;

namespace Plugin.MagGameServer.Tests;

public sealed class BotMathTests
{
    [Theory]
    [InlineData(0, 0f, 1f)]       // MAG yaw 0 faces +Z, which is the brain's +y
    [InlineData(256, 1f, 0f)]     // a quarter turn on is +X
    [InlineData(512, 0f, -1f)]
    [InlineData(768, -1f, 0f)]
    public void Mag_yaw_faces_the_way_logged_players_ran(int magYaw, float x, float z)
    {
        float yaw = BotMath.BrainYaw((ushort)magYaw);
        Assert.Equal(x, MathF.Cos(yaw), 3);   // brain x = MAG X
        Assert.Equal(z, MathF.Sin(yaw), 3);   // brain y = MAG Z
        Assert.Equal(magYaw, BotMath.MagYaw(yaw));
    }

    [Fact]
    public void Positions_swap_the_up_axis()
    {
        Vector3 brain = BotMath.ToBrain(new Vector3(182.9f, 124.0f, 391.2f));
        Assert.Equal(new Vector3(182.9f, 391.2f, 124.0f), brain);
        Assert.Equal(new Vector3(182.9f, 124.0f, 391.2f), BotMath.ToMag(new Vector2(brain.X, brain.Y), brain.Z));
    }

    [Fact]
    public void Level_pitch_is_128_and_the_stick_has_a_dead_zone()
    {
        Assert.Equal(128, BotMath.MagPitch(0));
        Assert.Equal(0f, BotMath.BrainPitch(128));
        Assert.Equal(0.3f, BotMath.BrainPitch(BotMath.MagPitch(0.3f)), 2);
        Assert.Equal(0f, BotMath.StickCurve(0.09f, 0.1f, 2));
        Assert.Equal(1f, BotMath.StickCurve(1f, 0.1f, 2));
        Assert.Equal(-0.25f, BotMath.StickCurve(-0.55f, 0.1f, 2), 3);
    }
}

/// <summary>
/// A lone player's Suppression game with bots on: the bots are seated,
/// created on the player's client like other players, spawn with the wave,
/// move, and take the player's hits.
/// </summary>
[Collection(GameServerCollection.Name)]
public sealed class BotTests(GameServerFixture fixture)
{
    private const string Level = "mag_sver_sup_final";
    private static readonly MagMessageIds Ids = MagIds.Retail;

    /// <summary>Flat ground under the level's spawn points: enough of a map for bots to walk on.</summary>
    private static GridMap FlatMap()
    {
        const float floor = 123.2f;
        Vector3[] vertices = [new(120, 80, floor), new(300, 80, floor), new(300, 440, floor), new(120, 440, floor)];
        TriangleMesh mesh = new(vertices, [0, 1, 2, 0, 2, 3]);
        List<MapSeed> seeds = [.. SpawnPoints.All(Level)
            .Where(p => p.Info.Team is not null)
            .Select(p => new MapSeed(new Vector3(p.Info.Position.X, p.Info.Position.Z, floor + 0.4f), (byte)p.Info.Team!.Value, p.Index))];
        return MeshMapBuilder.Build(Level, mesh, seeds, new MeshMapOptions { CellSize = 1f }, out _);
    }

    /// <summary>
    /// The body on the navigation mesh (M11 stage 3): a bot running off a
    /// 2.5 m platform, where the mesh has a drop link, steps off and falls to
    /// the ground over several ticks (people watching see it drop, not jump
    /// in place), and lands on the ground beyond the edge.
    /// </summary>
    [Fact]
    public void A_bot_runs_off_a_ledge_and_falls_to_the_floor_below()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Flat(float x0, float y0, float x1, float y1, float z)
        {
            int i = v.Count;
            v.AddRange([new(x0, y0, z), new(x1, y0, z), new(x1, y1, z), new(x0, y1, z)]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        Flat(0, 0, 40, 40, 0);
        Flat(10, 10, 20, 20, 2.5f);   // the platform's top
        Flat(10, 10, 20, 20, 2.3f);   // and underside
        BotBrain.Maps.NavMap nav = BotBrain.MapTool.NavMeshBuild.Build(new TriangleMesh([.. v], [.. t]), BotBrain.MapTool.NavMeshBuild.Default, out _);

        nav.KeepReachable([new Vector3(15, 15, 2.5f)]); // as every map build does: floors in use from the platform
        MagReservation seat = new("bot-ledge", 1, "Ledge", 1, 0, DateTime.MaxValue, 0) { Game = null! }; // walking never looks at the game
        Bot bot = new(seat, 0) { Position = new Vector2(15, 18.5f), Height = 2.5f, Velocity = new Vector2(0, BotGame.RunSpeed) };
        float biggestStep = 0;
        for (int tick = 0; tick < 2 * BotGame.TickHz; tick++)
        {
            float before = bot.Height;
            BotGame.WalkOnMesh(bot, nav, bot.Position + bot.Velocity * BotGame.Dt);
            biggestStep = MathF.Max(biggestStep, before - bot.Height);
        }
        Assert.InRange(bot.Height, -0.2f, 0.2f);
        Assert.True(bot.Position.Y > 20f, $"it should be past the edge, at {bot.Position}");
        Assert.True(biggestStep < 0.6f, $"it fell {biggestStep:F2} m in one tick: a jump, not a fall");
    }

    /// <summary>
    /// A bot climbing a ramp whose side drops to the ground, pressing a little
    /// into that side as it goes, climbs to the top: sliding along an edge
    /// lined with drop links is not stepping off one. (Seven defenders on
    /// cosmodrome looped off a staircase's side and back for minutes before
    /// this, sandbox, 2026-11-17.)
    /// </summary>
    [Fact]
    public void A_bot_sliding_along_a_ramp_edge_does_not_step_off_it()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        Quad(new(0, 0, 0), new(40, 0, 0), new(40, 40, 0), new(0, 40, 0));                 // ground
        Quad(new(10, 10, 3), new(20, 10, 3), new(20, 20, 3), new(10, 20, 3));             // a deck 3 m up
        Quad(new(10, 10, 2.8f), new(20, 10, 2.8f), new(20, 20, 2.8f), new(10, 20, 2.8f));
        Quad(new(20, 14, 3), new(32, 14, 0), new(32, 17, 0), new(20, 17, 3));             // a ramp up to it, open at both sides
        BotBrain.Maps.NavMap nav = BotBrain.MapTool.NavMeshBuild.Build(new TriangleMesh([.. v], [.. t]), BotBrain.MapTool.NavMeshBuild.Default, out _);
        nav.KeepReachable([new Vector3(5, 5, 0)]);
        Assert.True(nav.Count().Links > 0, "the ramp's sides are drops");

        MagReservation seat = new("bot-ramp", 1, "Ramp", 1, 0, DateTime.MaxValue, 0) { Game = null! };
        // Halfway up, where the side is a drop of more than a metre.
        Bot bot = new(seat, 0) { Position = new Vector2(27f, 14.6f), Height = 1.25f };
        for (int tick = 0; tick < 4 * BotGame.TickHz; tick++)
        {
            // Up the ramp, leaning hard into its south side (the old rule stepped off here).
            Vector2 heading = Vector2.Normalize(new Vector2(-1f, -0.5f));
            bot.Velocity += Vector2.Clamp(heading * BotGame.RunSpeed - bot.Velocity, new Vector2(-40f * BotGame.Dt), new Vector2(40f * BotGame.Dt));
            BotGame.WalkOnMesh(bot, nav, bot.Position + bot.Velocity * BotGame.Dt);
        }
        Assert.True(bot.Height > 2.5f && bot.Position.X < 21f, $"it should be up on the deck, at {bot.Position} height {bot.Height:F1}");
    }

    /// <summary>
    /// Rule 9 (2026-12-15): the game server runs on its own. With bots on but no brain
    /// set, a person joins, is placed and spawns, no bot ever sits, and nothing fails;
    /// and the game server's assembly does not reference BotBrain.Core at all.
    /// </summary>
    [Fact]
    public async Task A_person_plays_with_no_brain_and_no_bots()
    {
        Assert.DoesNotContain(typeof(MagGameComponent).Assembly.GetReferencedAssemblies(), a => a.Name == "BotBrain.Core");

        string maps = Directory.CreateTempSubdirectory("mag-nobrain-maps").FullName;
        new DirectoryMapStore(maps).Save(FlatMap());
        MagBotSettings bots = fixture.Settings!.Bots;
        string oldHost = bots.BrainHost;
        bots.MapDirectory = maps;
        bots.BrainHost = "";
        bots.FillPerTeam = 3;
        bots.Enabled = true;
        try
        {
            await using MediusTestClient lobby = new(113);
            await LoginAsync(lobby, fixture.MapsPort, "MagNoBrainFriend", 96UL);
            SendPlugin(lobby, w =>
            {
                w.WriteU16(Ids.JoinGameRequest);
                new MapsEnvelope { TransId = 29 }.Write(w);
                new MagJoinGameRequest(1, MagClientVersion.Retail.GameTypes.IdOf(MagGameTypes.Suppression)!.Value, 0, 0, 0).Write(w);
            });
            ZipperBitReader join = await ExpectPluginAsync(lobby, Ids.JoinGameResponse);
            MapsEnvelope.Read(join);
            Assert.Equal(0, join.ReadU8());
            uint gameId = join.ReadU32();
            join.ReadU16(); join.ReadU16(); ReadFixed(join, 16); join.ReadU16(); join.ReadU32();
            string accessKey = ReadFixed(join, 17);

            await using MediusTestClient game = new(113);
            await game.ConnectAsync(fixture.MagGamePort);
            await game.HandshakeAsync(LobbyFlowFixture.MagAppId, accessToken: accessKey, worldId: gameId);
            await ExpectPluginAsync(game, Ids.PluginId);
            await ExpectPluginAsync(game, Ids.ProtocolInfo);
            SendPlugin(game, w => { w.WriteU16(Ids.ClientClaimReservation); for (int i = 0; i < 48; i++) w.WriteU8(0); });
            ClientGameInfo.Read(await ExpectPluginAsync(game, Ids.ClientGameInfo));
            SendPlugin(game, w => { w.WriteU16(Ids.ClientReady); w.WriteBool(true); });
            SendPlugin(game, w => w.WriteU16(Ids.ClientEnterGame));
            SendPlugin(game, w => w.WriteU16(Ids.ConfirmRespawn));

            MagGame match = await Until(() => fixture.Server!.Games.FirstOrDefault(g => g.Id == gameId), "the game");
            MagReservation me = await Until(() => match.Seats.FirstOrDefault(s => !s.IsBot && s.Alive), "the person to spawn", seconds: 40);
            await Task.Delay(3000, TestContext.Current.CancellationToken); // a few bot passes with no brain to ask
            Assert.DoesNotContain(match.Seats, s => s.IsBot);
            Assert.Null(fixture.Component!.BotWorldId(match));
            Assert.True(me.Alive);
            match.Release(me);
        }
        finally
        {
            bots.Enabled = false;
            bots.BrainHost = oldHost;
            try { Directory.Delete(maps, recursive: true); } catch { }
        }
    }

    /// <summary>On the grid, and on the same ground with a navigation mesh (M11 stage 3: the body walks bots on the mesh).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bots_fill_the_game_spawn_move_and_can_be_shot(bool navigationMesh)
    {
        string maps = Directory.CreateTempSubdirectory("mag-bot-maps").FullName;
        GridMap ground = FlatMap();
        if (navigationMesh)
        {
            BotBrain.Maps.NavMap nav = BotBrain.MapTool.NavMeshBuild.Build(ground.Mesh!, BotBrain.MapTool.NavMeshBuild.Default, out _);
            nav.KeepReachable(ground.PointsOf(MapPointKind.Spawn).Select(p => new Vector3(p.Position, 123.6f)));
            ground = ground.WithNav(nav);
            Assert.True(ground.OnMesh);
        }
        new DirectoryMapStore(maps).Save(ground);
        MagBotSettings bots = fixture.Settings!.Bots;
        bots.MapDirectory = maps;
        string recordings = Directory.CreateTempSubdirectory("mag-bot-recordings").FullName;
        using TestBrain brain = TestBrain.Attach(bots, maps, record: recordings); // the brain is its own process now (Rule 9)
        bots.FillPerTeam = 3;
        bots.Enabled = true;
        try
        {
            await using MediusTestClient lobby = new(113);
            // Each case its own player: the same one would rejoin the game the other case left behind.
            await LoginAsync(lobby, fixture.MapsPort, navigationMesh ? "MagBotMeshFriend" : "MagBotFriend", navigationMesh ? 98UL : 97UL);
            SendPlugin(lobby, w =>
            {
                w.WriteU16(Ids.JoinGameRequest);
                new MapsEnvelope { TransId = 9 }.Write(w);
                new MagJoinGameRequest(1, MagClientVersion.Retail.GameTypes.IdOf(MagGameTypes.Suppression)!.Value, 0, 0, 0).Write(w);
            });
            ZipperBitReader join = await ExpectPluginAsync(lobby, Ids.JoinGameResponse);
            MapsEnvelope.Read(join);
            Assert.Equal(0, join.ReadU8());
            uint gameId = join.ReadU32();
            join.ReadU16(); join.ReadU16(); ReadFixed(join, 16); join.ReadU16(); join.ReadU32();
            string accessKey = ReadFixed(join, 17);

            await using MediusTestClient game = new(113);
            await game.ConnectAsync(fixture.MagGamePort);
            await game.HandshakeAsync(LobbyFlowFixture.MagAppId, accessToken: accessKey, worldId: gameId);
            await ExpectPluginAsync(game, Ids.PluginId);
            await ExpectPluginAsync(game, Ids.ProtocolInfo);
            SendPlugin(game, w => { w.WriteU16(Ids.ClientClaimReservation); for (int i = 0; i < 48; i++) w.WriteU8(0); });
            ClientGameInfo info = ClientGameInfo.Read(await ExpectPluginAsync(game, Ids.ClientGameInfo));
            Assert.Equal(Level, info.Level);
            SendPlugin(game, w => { w.WriteU16(Ids.ClientReady); w.WriteBool(true); });
            SendPlugin(game, w => w.WriteU16(Ids.ClientEnterGame));
            SendPlugin(game, w => w.WriteU16(Ids.ConfirmRespawn));

            MagGame match = await Until(() => fixture.Server!.Games.FirstOrDefault(g => g.Id == gameId), "the game");
            List<MagReservation> seated = await Until(() => match.Seats.Where(s => s.IsBot).ToList() is { Count: 5 } five ? five : null, "five bots seated");

            // Parties (BotBrain phase 4a): the link is open, so the
            // in-process brain has the world and answers the body's roster
            // query over no wire — and nothing for a world it never opened.
            // The squad check below is honest plumbing, not the homing rule:
            // with a fill of 3 SeatBot already puts a team's every bot in its
            // first squad (a party always fits there), so the assertion could
            // not catch a homing bug — that is BotPartyTests's job, on
            // fabricated rosters, deterministically and without a server. A
            // party of two or more is drawn here only about one run in three
            // (PartyStartChance 0.18, an opener needs a joiner among the
            // team's next seats), and two teams of three make it about two
            // runs in three over the test's two cases.
            // Parties (BotBrain phase 4a): carried over the wire on SeatTake.PartyId.
            IReadOnlyList<MagGameComponent.BotReservationParty> parties = fixture.Component!.BotPartiesOf(match);
            foreach (var party in parties.GroupBy(p => p.PartyId))
            {
                List<MagReservation> members = [.. party.Select(p => p.Seat)];
                if (members.Count < 2)
                    continue;
                HashSet<int> teams = [.. members.Select(m => m.Team)];
                Assert.True(teams.Count == 1, $"party {party.Key} spans teams {string.Join(",", teams)}");
                HashSet<ushort> squads = [.. members.Select(m => m.SquadIndex)];
                Assert.True(squads.Count == 1, $"party {party.Key} sits in squads {string.Join(",", squads)}");
            }

            // Three a side, the player included; named; in squads of at most eight.
            MagReservation me = Assert.Single(match.Seats, s => !s.IsBot);
            Assert.Equal(3, match.PlayersOn(0));
            Assert.Equal(3, match.PlayersOn(1));
            Assert.All(seated, b => Assert.False(string.IsNullOrWhiteSpace(b.AccountName)));
            Assert.All(seated, b => Assert.Equal(b.AccountName, b.Character!.Name));
            Assert.All(seated, b => Assert.Equal(b.Team * RetailTypes.SquadsPerCompany, b.SquadIndex));
            Assert.Equal(6, match.Seats.Select(s => s.CharacterIndex).Distinct().Count());

            // The player's client is told about each: created active, like another player's character.
            HashSet<ushort> created = [], moved = [];
            Dictionary<ushort, SpawnPosition> lastPosition = [];
            while (moved.Count < 3)
            {
                RtServerPluginToApp message;
                try
                {
                    message = await game.ExpectAsync<RtServerPluginToApp>(40000);
                }
                catch (InvalidOperationException)
                {
                    continue; // something that isn't a plugin message
                }
                foreach (PluginRecord record in message.Records)
                    Read(record.Data, me.CharacterIndex, created, moved, lastPosition);
            }
            HashSet<ushort> botCharacters = [.. seated.Select(b => b.CharacterIndex)];
            Assert.True(created.SetEquals(botCharacters), $"created {string.Join(",", created)}, bots are {string.Join(",", botCharacters)}");

            // By now the wave has come: they are alive, away from where they spawned, and facing somewhere.
            await Until(() => seated.Count(b => b.Alive) == 5 ? seated : null, "every bot alive");
            // Every life starts with a 0.4-2.5 s beat of getting oriented (BotBrain cycle 04,
            // 2026-11-18), then 3 m takes under a second: 4 s leaves room for the longest beat.
            await Task.Delay(4000, TestContext.Current.CancellationToken);
            Assert.All(seated, b => Assert.NotNull(b.Position));
            int walked = seated.Count(b => Vector3.Distance(b.Position!.Value, b.LastSpawn!.Value.Position.ToVector()) > 3f);
            Assert.True(walked >= 3, $"only {walked} of 5 bots moved more than 3 m from their spawn point: "
                + string.Join("; ", seated.Select(b => $"{b.AccountName} at {b.Position} from {b.LastSpawn!.Value.Position.ToVector()} yaw {b.Yaw}")));
            Assert.All(seated, b => Assert.InRange(b.Position!.Value.Y, 122.5f, 124.5f));
            Assert.True(moved.IsSubsetOf(botCharacters), "an update moved a character that is not a bot");

            // Since the custom-loadouts work order (2026-12-11) a bot's five loadouts are its own soldier's,
            // built by the brain and kept only when MAG's judge accepts them (MagLoadoutValidator); the brain
            // picks one at every spawn. A bot carries one of its own legal loadouts, with a gun.
            Items items = GameData.For(fixture.Settings!.Version).Items;
            int maxLevel = MagSkillTable.Embedded(fixture.Settings!.Version).MaxLevel;
            MagLoadoutValidator judge = new(GameData.For(fixture.Settings.Version), MagSkillTable.Embedded(fixture.Settings.Version));
            // Each bot's soldier was told to the brain and its answer applied (the face it picked marks it).
            await Until(() => seated.All(b => fixture.Component!.BotCharacters.Find(b.AccessKey, b.Character!.Faction, fixture.Settings.Version.Protocol)?.ProfilePicked == true) ? fixture : null,
                "every bot's loadout answer applied");
            foreach (MagReservation bot in seated)
            {
                Assert.Contains(items.CategoryOf(bot.Carried!.Items[0]), new[] { "SniperRifle", "MachineGun", "AssaultRifle", "SubMachineGun", "Shotgun" });
                IReadOnlyList<ushort[]> kits = GameData.For(fixture.Settings.Version).CharacterClasses.Find(bot.Character!.Faction, GameData.For(fixture.Settings.Version).CharacterClasses.Mag)!.DefaultLoadouts;
                foreach (MagLoadout own in bot.Character.Loadouts)
                    Assert.Empty(judge.Validate(own, bot.Character, kits));
                Assert.InRange(bot.Character!.Level, 1, maxLevel);
            }

            // A bot's heal goes the person's way (BotHeal → the Heal handler):
            // one carrying a first aid pack, hurt, heals over the pack's time.
            if (seated.FirstOrDefault(b => b.Alive && b.Carried!.Items.Skip(4).Take(2).Any(i => items.Find(i)?.Name == "first_aid_pack")) is { } patient)
            {
                byte slot = (byte)Array.FindIndex(patient.Carried!.Items, i => items.Find(i)?.Name == "first_aid_pack");
                patient.Health = patient.MaxHealth * 0.3f;
                float hurt = patient.Health;
                fixture.Component!.BotHeal(patient, patient, slot);
                await Until(() => patient.Health > hurt + 5 || !patient.Alive ? patient : null, "the bot's first aid to heal it");
            }

            // A bot's throw (items 4, 6, 8) goes the person's way, aimed by the
            // server's own flight to land near the point the brain chose.
            if (seated.FirstOrDefault(b => b.Alive && b.Position is not null && items.Find(b.Carried!.Items[4])?.Name?.StartsWith("grenade_frag") == true) is { } thrower)
            {
                System.Numerics.Vector3 feet = thrower.Position!.Value;
                System.Numerics.Vector3 hand = feet + new System.Numerics.Vector3(0, 1.5f, 0);
                System.Numerics.Vector3 aim = feet + new System.Numerics.Vector3(12, 0, 5); // 13 m off, on the same floor
                int grenadesBefore = match.Grenades.Count;
                fixture.Component!.BotThrow(thrower, 4, hand, aim);
                PendingGrenade grenade = Assert.Single(match.Grenades.Skip(grenadesBefore));
                Assert.True(System.Numerics.Vector2.Distance(new(grenade.Position.X, grenade.Position.Z), new(aim.X, aim.Z)) < 2.5f,
                    $"meant for {aim}, lands at {grenade.Position}");
            }

            // A bot's rocket (item 5) goes the person's way: a rocket in the server's flight.
            if (seated.FirstOrDefault(b => b.Alive && b.Position is not null && items.CategoryOf(b.Carried!.Items[3]) == "RocketLauncher") is { } gunner)
            {
                System.Numerics.Vector3 eye = gunner.Position!.Value + new System.Numerics.Vector3(0, 1.6f, 0);
                int rocketsBefore = match.Rockets.Count;
                fixture.Component!.BotLaunch(gunner, 3, eye, eye + new System.Numerics.Vector3(10, 0, 0));
                Assert.Equal(rocketsBefore + 1, match.Rockets.Count);
            }

            // A bot's revive goes the person's way too (BotRevive → the Resuscitate
            // handler): a downed teammate stands up with the doctor's share.
            if (seated.Where(b => b.Alive).GroupBy(b => b.Team).FirstOrDefault(t => t.Count() >= 2) is { } pair)
            {
                MagReservation doctor = pair.First(), downed = pair.Skip(1).First();
                doctor.Modifiers = new Dictionary<string, double> { ["kCharModResuscitatePercent"] = 0.5 };
                downed.Health = 0;
                downed.BleedsOutAt = fixture.Server!.Now + 30_000;
                fixture.Component!.BotRevive(doctor, downed);
                Assert.False(downed.Incapacitated);
                Assert.Equal(downed.MaxHealth * 0.5f, downed.Health, 0.5f);

                // And a downed bot's give_up: it dies now, as a person's press to respawn early.
                downed.Health = 0;
                downed.BleedsOutAt = fixture.Server!.Now + 30_000;
                fixture.Component!.BotGiveUp(downed);
                Assert.False(downed.Alive);
                Assert.False(downed.Incapacitated);
            }

            // The player's own hit on a bot hurts it.
            await Until(() => me.Alive ? me : null, "the player spawned");
            MagReservation target = seated.First(b => b.Team != me.Team);
            float before = target.Health;
            SendPlugin(game, w =>
            {
                w.WriteU16(Ids.Hit);
                w.WriteU8(0); w.WriteU8(0); w.WriteU8(3);
                w.WriteU32(1000);
                w.WriteU32((uint)RetailTypes.Character << 24 | NetHit.HandleFlag | target.CharacterIndex);
                for (int i = 0; i < 6; i++)
                    w.WriteU32(BitConverter.SingleToUInt32Bits(100f + i));
                w.WriteU16(1000);
            });
            await Until(() => target.Health < before || !target.Alive ? target : null, "the bot to be hurt");

            // A person placed on a team full of bots takes a bot's seat; when they never come, the team is refilled.
            int other = 1 - me.Team;
            // Bots don't count against room for people: the bots' team still takes a person.
            Assert.Equal(other, match.TeamFor(match.FactionOf(other)));
            MagReservation visitor = new("person-visitor", 4242, "Visitor", match.Id, 0, DateTime.MaxValue, 0) { Game = match, Team = other };
            match.Hold(visitor);
            await Until(() => match.Seats.Count(s => s.IsBot && s.Team == other) == 2 ? match : null, "a bot to make room");
            Assert.Equal(3, match.PlayersOn(other));
            match.Release(visitor);
            await Until(() => match.Seats.Count(s => s.IsBot && s.Team == other) == 3 ? match : null, "the team to be refilled");
        }
        finally
        {
            bots.Enabled = false;
        }

        // With bots off again and the player gone, the bots leave too.
        await Until(() => fixture.Server!.Games.All(g => !g.Seats.Any(s => s.IsBot)) ? fixture : null, "the bots to leave");

        // The match was recorded for the replay viewer: every bot seated, and a frame for every tick they were in it.
        byte[] recording = await Until(() => Recording(recordings), "the match's recording to be finished");
        Assert.Equal("BBRC"u8.ToArray(), recording[..4]);
        int header = BitConverter.ToInt32(recording, 8);
        using System.Text.Json.JsonDocument described = System.Text.Json.JsonDocument.Parse(recording.AsMemory(12, header));
        System.Text.Json.JsonElement map = described.RootElement.GetProperty("map");
        Assert.Equal(Level, map.GetProperty("id").GetString());
        int at = 12 + header + map.GetProperty("width").GetInt32() * map.GetProperty("height").GetInt32();
        int[] blocks = new int[256]; // by block kind; the brain adds kinds over time
        while (at + 5 <= recording.Length)
        {
            blocks[recording[at]]++;
            at += 5 + BitConverter.ToInt32(recording, at + 1);
        }
        Assert.Equal(recording.Length, at);
        // The five, and the one seated to refill the team; plus one more
        // write per party of two: a party's opener's agent block is written
        // again when its first joiner confirms it, party id now set
        // (World.Parties.DrawParty; readers take the last block per slot).
        Assert.InRange(blocks[1], 6, 9);
        Assert.True(blocks[3] > 300, $"only {blocks[3]} frames recorded");
    }

    [Fact]
    public async Task Bots_play_as_the_soldiers_this_server_saved_for_them()
    {
        string maps = Directory.CreateTempSubdirectory("mag-bot-roster-maps").FullName;
        string dbDir = Directory.CreateTempSubdirectory("mag-bot-roster-db").FullName;
        string dbPath = Path.Combine(dbDir, "roster.db");
        new DirectoryMapStore(maps).Save(FlatMap());

        // The roster (the brain's) only names the regulars; their soldiers are the game server's, saved
        // from earlier matches (Rule 10): level 20 with what they bought, in whichever PMC they are seated.
        MagSkillTable table = MagSkillTable.Embedded(fixture.Settings!.Version);
        MagRules rules = new(fixture.Settings, table);
        HashSet<string> regulars = new(StringComparer.Ordinal);
        using (RosterStore store = new(dbPath, poolSize: 32, seed: 2010))
            foreach (RosterEntry p in store.AllPersonas())
            {
                regulars.Add(p.AccountId);
                for (int faction = 0; faction < 3; faction++)
                    fixture.Component!.BotCharacters.GetOrCreate(p.AccountId, faction, fixture.Settings.Version.Protocol, () =>
                    {
                        MagCharacter soldier = new() { Name = p.Name, Faction = (sbyte)faction };
                        soldier.GrantStartingSkills(rules);
                        soldier.RaiseToLevel(20, rules);
                        soldier.CareerStats["GameType64"] = new Dictionary<string, long> { ["EnemiesKilled"] = 400 };
                        return new BotCharacterRecord { Character = soldier, ProfilePicked = true, Matches = 7 };
                    }, out _);
            }

        MagBotSettings bots = fixture.Settings!.Bots;
        bots.MapDirectory = maps;
        TestBrain brain = TestBrain.Attach(bots, maps, roster: dbPath); // the brain is its own process now (Rule 9)
        bots.FillPerTeam = 3;
        bots.Enabled = true;
        try
        {
            await using MediusTestClient lobby = new(113);
            await LoginAsync(lobby, fixture.MapsPort, "MagRosterFriend", 99UL);
            SendPlugin(lobby, w =>
            {
                w.WriteU16(Ids.JoinGameRequest);
                new MapsEnvelope { TransId = 19 }.Write(w);
                new MagJoinGameRequest(1, MagClientVersion.Retail.GameTypes.IdOf(MagGameTypes.Suppression)!.Value, 0, 0, 0).Write(w);
            });
            ZipperBitReader join = await ExpectPluginAsync(lobby, Ids.JoinGameResponse);
            MapsEnvelope.Read(join);
            Assert.Equal(0, join.ReadU8());
            uint gameId = join.ReadU32();
            join.ReadU16(); join.ReadU16(); ReadFixed(join, 16); join.ReadU16(); join.ReadU32();
            string accessKey = ReadFixed(join, 17);

            await using MediusTestClient game = new(113);
            await game.ConnectAsync(fixture.MagGamePort);
            await game.HandshakeAsync(LobbyFlowFixture.MagAppId, accessToken: accessKey, worldId: gameId);
            await ExpectPluginAsync(game, Ids.PluginId);
            await ExpectPluginAsync(game, Ids.ProtocolInfo);
            SendPlugin(game, w => { w.WriteU16(Ids.ClientClaimReservation); for (int i = 0; i < 48; i++) w.WriteU8(0); });
            ClientGameInfo.Read(await ExpectPluginAsync(game, Ids.ClientGameInfo));
            SendPlugin(game, w => { w.WriteU16(Ids.ClientReady); w.WriteBool(true); });
            SendPlugin(game, w => { w.WriteU16(Ids.ClientEnterGame); });
            SendPlugin(game, w => { w.WriteU16(Ids.ConfirmRespawn); });

            MagGame match = await Until(() => fixture.Server!.Games.FirstOrDefault(g => g.Id == gameId), "the roster game");
            List<MagReservation> seated = await Until(() => match.Seats.Where(s => s.IsBot).ToList() is { Count: 5 } five ? five : null, "five bots seated from roster");

            foreach (MagReservation bot in seated)
            {
                Assert.Contains(bot.AccessKey, regulars);
                BotCharacterRecord? saved = fixture.Component!.BotCharacters.Find(bot.AccessKey, bot.Character!.Faction, fixture.Settings.Version.Protocol);
                Assert.NotNull(saved);
                Assert.Same(saved!.Character, bot.Character);  // the very soldier the server keeps, not a copy
                Assert.True(bot.Character.Level >= 20, $"a saved level-20 soldier came back at {bot.Character.Level}");
                Assert.Equal(400, bot.Character.CareerStats["GameType64"]["EnemiesKilled"]);
                Assert.True(bot.Character.Skills.Any(word => word != 0), "the saved soldier keeps its skills");
            }
        }
        finally
        {
            bots.Enabled = false;
            await Until(() => fixture.Server!.Games.All(g => !g.Seats.Any(s => s.IsBot)) ? fixture : null, "roster test bots to leave");
            brain.Dispose();
            try { Directory.Delete(maps, recursive: true); } catch { }
            try { Directory.Delete(dbDir, recursive: true); } catch { }
        }
    }

    /// <summary>The one recording in a folder, unpacked, once the brain has finished writing it.</summary>
    private static byte[]? Recording(string folder)
    {
        string? file = Directory.GetFiles(folder, "*.bbrec").FirstOrDefault();
        if (file is null)
            return null;
        try
        {
            using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.None);
            using System.IO.Compression.GZipStream unpack = new(stream, System.IO.Compression.CompressionMode.Decompress);
            using MemoryStream all = new();
            unpack.CopyTo(all);
            return all.ToArray();
        }
        catch (IOException)
        {
            return null; // still being written
        }
    }

    /// <summary>Notes which characters an update creates and which it moves (the fields a bot's body sends).</summary>
    private static void Read(byte[] data, ushort own, HashSet<ushort> created, HashSet<ushort> moved, Dictionary<ushort, SpawnPosition> last)
    {
        ZipperBitReader reader = new(data);
        if (reader.ReadU16() != Ids.FieldUpdate)
            return;
        FieldUpdateHeader header = FieldUpdateHeader.Read(reader, RetailTypes);
        if (header.TypeMask != 1u << RetailTypes.Character)
            return;
        CharacterFields layout = RetailFields;
        while (reader.ReadBool())
        {
            ushort index = reader.ReadU16();
            for (int field = 0; field < layout.Count; field++)
            {
                if (!reader.ReadBool())
                    continue;
                if (field == 0)
                {
                    if (reader.ReadBool() && index != own)
                        created.Add(index);
                    return; // a create: the rest of it isn't read here
                }
                if (field == layout.State) NetCharacterState.Read(reader);
                else if (field == layout.Position)
                {
                    SpawnPosition position = SpawnPosition.Read(reader);
                    if (last.TryGetValue(index, out SpawnPosition before) && before != position && index != own)
                        moved.Add(index);
                    last[index] = position;
                }
                else if (field == layout.Pitch) reader.ReadU8();
                else if (field == layout.Yaw) reader.ReadBits(CharacterSpawn.YawBits);
                else if (layout.Items.Contains(field))
                {
                    NetInventoryItem item = NetInventoryItem.Read(reader);
                    Assert.InRange(item.Unknown0, 1, 3);        // the inventory id a respawn gives
                    Assert.Contains(item.Unknown1, new byte[] { 0, 4 });
                }
                else if (field == layout.Items[^1] + 1) reader.ReadBool();
                else return; // some other update (a respawn, damage): not what this looks for
            }
        }
    }

    private static async Task<T> Until<T>(Func<T?> get, string what, int seconds = 30) where T : class
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (get() is { } value)
                return value;
            await Task.Delay(50);
        }
        throw new TimeoutException($"waited {seconds} s for {what}");
    }
}

/// <summary>
/// The game's translation of a bot into a soldier (<see cref="WireBotPersonaSource"/>):
/// the level lobby's shape, the skill-buying rule and the kit, from the seat's
/// account id and the hints the brain sends on SEAT_TAKE. Pure unit tests, no
/// fixture server. (2026-12-15: ported from the half of <c>BotPersona</c> that
/// rebuilt the brain's persona from BotBrain.Core, now gone, Rule 9.)
/// </summary>
public sealed class BotPersonaTests
{
    /// <summary>The table the fixture server plays with (1.00's, max level 60).</summary>
    private static readonly MagSkillTable Table = MagSkillTable.Embedded(MagClientVersion.Retail);
    private static readonly WireBotPersonaSource Wire = WireBotPersonaSource.Instance;

    private static BotProfile Profile(int i, SeatTake? hint = null, int? level = null, sbyte faction = 0) =>
        Wire.BuildProfile($"bot-acct-{31000 + i}", faction, Table, hint, level)!.Value;

    [Fact]
    public void Levels_form_a_mixed_lobby()
    {
        const int n = 500;
        int[] levels = [.. Enumerable.Range(0, n).Select(i => Profile(i).Level)];
        Assert.All(levels, level => Assert.InRange(level, 1, Table.MaxLevel));
        // The curve is a [guess]: mostly mid levels, a visible minority of rookies, a few veterans.
        Assert.True(levels.Count(l => l < 16) >= n / 20, $"only {levels.Count(l => l < 16)} of {n} below level 16");
        Assert.True(levels.Count(l => l > 55) >= n / 100, $"only {levels.Count(l => l > 55)} of {n} above level 55");
        Assert.True(levels.Count(l => l is >= 16 and <= 55) > n / 2,
            $"only {levels.Count(l => l is >= 16 and <= 55)} of {n} in the middle of the lobby");
        // The brain's skill hint moves the level: a -2 bot well below a +2 one.
        double low = Enumerable.Range(0, 200).Average(i => Profile(i, new SeatTake { Skill = -2f }).Level);
        double high = Enumerable.Range(0, 200).Average(i => Profile(i, new SeatTake { Skill = 2f }).Level);
        Assert.True(high > low + 30, $"skill +2 averages level {high:F1}, skill -2 {low:F1}");
    }

    [Fact]
    public void Bought_skills_cost_no_more_than_the_points_given()
    {
        foreach (int i in Enumerable.Range(0, 200))
        {
            BotProfile p = Profile(i, faction: (sbyte)(i % 3));
            int spent = Table.Skills
                .Where(s => s.Id is >= 0 and < MagCharacter.SkillCount && (p.Skills[s.Id >> 5] & (1u << (s.Id & 31))) != 0)
                .Sum(s => s.Cost);
            Assert.True(spent <= BotPersona.PointsOf(p.Level), $"bot {i}: spent {spent} of {BotPersona.PointsOf(p.Level)} points");
            Assert.Equal(BotPersona.PointsOf(p.Level) - spent, p.UnspentSkillPoints);
        }
    }

    [Fact]
    public void High_level_bots_have_more_skills_than_a_level_1_bot()
    {
        const int n = 200;
        int low = 0, high = 0;
        foreach (int i in Enumerable.Range(0, n))
        {
            low += Purchased(Profile(i, level: 1, faction: (sbyte)(i % 3)).Skills);
            high += Purchased(Profile(i, level: Table.MaxLevel, faction: (sbyte)(i % 3)).Skills);
        }
        Assert.True(high > low, $"a level-{Table.MaxLevel} bot bought {high / (float)n:F1} skills on average, a level-1 bot {low / (float)n:F1}");
    }

    [Fact]
    public void The_kit_follows_the_style()
    {
        int Kit(string archetype) => Profile(1, new SeatTake { Archetype = archetype }).Kit;
        Assert.Equal(1, Kit("camper"));     // the marksman's kit
        Assert.Equal(2, Kit("menace"));     // the machine-gunner's
        Assert.Equal(2, Kit("gearhead"));   // the machine-gunner's
        foreach (string style in new[] { "rusher", "duelist", "flanker", "medic", "breacher", "casual", "wildcard" })
            Assert.Equal(0, Kit(style));
    }

    [Fact]
    public void A_bot_is_the_same_soldier_every_time_and_a_blank_id_is_none()
    {
        Assert.Null(Wire.BuildProfile(null, 0, Table));
        Assert.Null(Wire.BuildProfile(" ", 0, Table));
        BotProfile a = Profile(7), b = Profile(7);
        Assert.Equal((a.Kit, a.Level, a.UnspentSkillPoints), (b.Kit, b.Level, b.UnspentSkillPoints));
        Assert.Equal(a.Skills, b.Skills);
    }

    private static int Purchased(uint[] bits) => bits.Sum(word => System.Numerics.BitOperations.PopCount(word));
}
