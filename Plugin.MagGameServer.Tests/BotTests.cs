using System.Numerics;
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
        bots.RecordDirectory = recordings;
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
            await Task.Delay(1500);
            Assert.All(seated, b => Assert.NotNull(b.Position));
            int walked = seated.Count(b => Vector3.Distance(b.Position!.Value, b.LastSpawn!.Value.Position.ToVector()) > 3f);
            Assert.True(walked >= 3, $"only {walked} of 5 bots moved more than 3 m from their spawn point: "
                + string.Join("; ", seated.Select(b => $"{b.AccountName} at {b.Position} from {b.LastSpawn!.Value.Position.ToVector()} yaw {b.Yaw}")));
            Assert.All(seated, b => Assert.InRange(b.Position!.Value.Y, 122.5f, 124.5f));
            Assert.True(moved.IsSubsetOf(botCharacters), "an update moved a character that is not a bot");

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
        Assert.Equal(6, blocks[1]); // the five, and the one seated to refill the team
        Assert.True(blocks[3] > 300, $"only {blocks[3]} frames recorded");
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
