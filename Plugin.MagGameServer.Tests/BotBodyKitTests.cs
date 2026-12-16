using System.Net;
using System.Net.Sockets;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Tests;

namespace Plugin.MagGameServer.Tests;

[Collection(GameServerCollection.Name)]
public sealed class BotBodyKitTests(GameServerFixture fixture)
{
    private static GridMap FlatMap(string level)
    {
        TriangleMesh mesh = new(
            [new(-200, -200, 10), new(200, -200, 10), new(200, 200, 10), new(-200, 200, 10)],
            [0, 1, 2, 0, 2, 3]);
        return MeshMapBuilder.Build(level, mesh, [new MapSeed(new(0, 0, 10.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
    }

    [Fact]
    public async Task Mag_BotGame_start_does_not_block_and_handles_staggered_seat_take_and_leave()
    {
        MagGameComponent host = fixture.Component!;
        GameTypeRules rules = host.Data.GameTypes.Find(MagGameTypes.Suppression)!;
        GameLevelData levelData = rules.Levels.First();
        MagGame game = new((uint)Random.Shared.Next(10000, 999999), rules, levelData, GameLevels.Valor, GameLevels.Sver, host.Now);

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        TaskCompletionSource seatsRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ManualResetEventSlim allowFirstSeat = new(false);
        FrameStream? serverFrames = null;
        bool stop = false;
        Task brainTask = Task.Run(() =>
        {
            using TcpClient client = listener.AcceptTcpClient();
            client.NoDelay = true;
            using FrameStream frames = new(client.GetStream());
            serverFrames = frames;
            while (!Volatile.Read(ref stop) && frames.Read(out MessageType type, out _))
            {
                if (type == MessageType.Bye)
                    break;
                if (type == MessageType.Hello)
                    frames.WriteJson(MessageType.Welcome, new Welcome { WorldId = 42, MapLoaded = true });
                else if (type == MessageType.Seats)
                {
                    seatsRequested.TrySetResult();
                    allowFirstSeat.Wait(2000);
                    frames.WriteJson(MessageType.SeatTake, new SeatTake
                    {
                        Slot = 0,
                        Name = "StaggerOne",
                        AccountId = "bot-s1",
                        Archetype = "camper",
                        Skill = 1.5f,
                    });
                    Thread.Sleep(50);
                    frames.WriteJson(MessageType.SeatTake, new SeatTake { Slot = 1, Name = "StaggerTwo", AccountId = "bot-s2" });
                }
            }
        }, TestContext.Current.CancellationToken);

        using BotGame body = new(host, game, FlatMap(levelData.Level));
        try
        {
            // Start() returns true immediately without blocking on SeatTake.
            Assert.True(body.Start("127.0.0.1", port, fillPerTeam: 1, fixture.Settings!.Version));
            await seatsRequested.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(0, body.Count);
            Assert.Equal(42, body.WorldId);

            // Release staggered SeatTake frames: TickLoop picks them up automatically.
            allowFirstSeat.Set();
            SpinWait.SpinUntil(() => body.Count == 2, TimeSpan.FromSeconds(5));
            Assert.Equal(2, body.Count);
            MagReservation camperSeat = Assert.Single(game.Seats, s => s.AccountName == "StaggerOne");
            Assert.Equal((byte)1, camperSeat.Character!.LastUsedLoadout);

            // Mid-match SeatLeave drops the slot cleanly.
            serverFrames!.WriteJson(MessageType.SeatLeave, new SeatLeave { Slot = 1, Reason = "churn" });
            SpinWait.SpinUntil(() => body.Count == 1, TimeSpan.FromSeconds(5));
            Assert.Equal(1, body.Count);
        }
        finally
        {
            Volatile.Write(ref stop, true);
            allowFirstSeat.Set();
            body.Dispose();
            await brainTask.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// WO-2026-12-14 A.4: attached to an external brain, a body whose brain
    /// restarts mid-match gets the link back by itself, tells the new world
    /// the game again and offers the same seats; a bot the new world gives
    /// back to the same person keeps its soldier, the other is swapped.
    /// </summary>
    [Fact]
    public async Task Mag_BotGame_gets_its_link_back_after_an_external_brain_restarts_mid_match()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        MagGameComponent host = fixture.Component!;
        GameTypeRules rules = host.Data.GameTypes.Find(MagGameTypes.Suppression)!;
        GameLevelData levelData = rules.Levels.First();
        MagGame game = new((uint)Random.Shared.Next(10000, 999999), rules, levelData, GameLevels.Valor, GameLevels.Sver, host.Now);

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        ManualResetEventSlim dropFirst = new(false);
        List<int> reofferedSlots = [];
        List<MessageType> secondLink = [];
        bool stop = false;
        Task brainTask = Task.Run(() =>
        {
            // The first brain: seats two bots, then dies without a BYE.
            using (TcpClient first = listener.AcceptTcpClient())
            {
                FrameStream frames = new(first.GetStream());
                while (frames.Read(out MessageType type, out ReadOnlyMemory<byte> _))
                {
                    if (type == MessageType.Hello)
                        frames.WriteJson(MessageType.Welcome, new Welcome { WorldId = 42, MapLoaded = true });
                    else if (type == MessageType.Seats)
                    {
                        frames.WriteJson(MessageType.SeatTake, new SeatTake { Slot = 0, Name = "KeepMe", AccountId = "bot-keep" });
                        frames.WriteJson(MessageType.SeatTake, new SeatTake { Slot = 1, Name = "SwapMe", AccountId = "bot-swap-a" });
                        break;
                    }
                }
                dropFirst.Wait(5000);
                first.Client.Close(); // the brain process is gone
            }
            // The restarted brain on the same port: a new world, the same seats offered.
            using TcpClient second = listener.AcceptTcpClient();
            using FrameStream again = new(second.GetStream());
            while (!Volatile.Read(ref stop) && again.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
            {
                lock (secondLink)
                    secondLink.Add(type);
                if (type == MessageType.Bye)
                    break;
                if (type == MessageType.Hello)
                    again.WriteJson(MessageType.Welcome, new Welcome { WorldId = 43, MapLoaded = true });
                else if (type == MessageType.Seats)
                {
                    SeatsMessage seats = System.Text.Json.JsonSerializer.Deserialize<SeatsMessage>(payload.Span, BotBrain.Protocol.Json.Options)!;
                    lock (secondLink)
                        reofferedSlots.AddRange(seats.Slots.Select(x => x.Slot));
                    again.WriteJson(MessageType.SeatTake, new SeatTake { Slot = 0, Name = "KeepMe", AccountId = "bot-keep" });
                    again.WriteJson(MessageType.SeatTake, new SeatTake { Slot = 1, Name = "Swapped", AccountId = "bot-swap-b" });
                }
            }
        }, ct);

        using BotGame body = new(host, game, FlatMap(levelData.Level));
        try
        {
            Assert.True(body.Start("127.0.0.1", port, fillPerTeam: 1, fixture.Settings!.Version, reconnect: true));
            Assert.True(SpinWait.SpinUntil(() => body.Count == 2, TimeSpan.FromSeconds(5)), "the first brain's bots never sat");
            MagReservation kept = Assert.Single(game.Seats, s => s.AccountName == "KeepMe");

            dropFirst.Set();
            Assert.True(SpinWait.SpinUntil(() => body.WorldId == 43, TimeSpan.FromSeconds(10)), "the link did not come back");
            Assert.True(SpinWait.SpinUntil(() => game.Seats.Any(s => s.AccountName == "Swapped") && !game.Seats.Any(s => s.AccountName == "SwapMe"),
                TimeSpan.FromSeconds(5)), "the seat given to someone else was not swapped");
            Assert.True(body.Running);
            Assert.Equal(2, body.Count);
            Assert.Same(kept, Assert.Single(game.Seats, s => s.AccountName == "KeepMe")); // the same soldier, never taken out
            lock (secondLink)
            {
                Assert.Equal([0, 1], reofferedSlots.Order());
                Assert.Contains(MessageType.Objectives, secondLink);
                Assert.Contains(MessageType.Phase, secondLink);
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            dropFirst.Set();
            body.Dispose();
            await brainTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    [Fact]
    public void WireBotPersonaSource_honors_wire_hints_and_decouples_host_from_brain()
    {
        MagGameComponent host = fixture.Component!;
        MagSkillTable table = MagSkillTable.Embedded(fixture.Settings!.Version);
        WireBotPersonaSource src = WireBotPersonaSource.Instance;

        Assert.Null(src.BuildProfile(null, 0, table));
        Assert.Null(src.BuildProfile(" ", 0, table));

        BotProfile? a1 = src.BuildProfile("external-bot-alpha", 0, table);
        BotProfile? a2 = src.BuildProfile("external-bot-alpha", 0, table);
        Assert.NotNull(a1);
        Assert.Equal(a1.Value.Kit, a2!.Value.Kit);
        Assert.Equal(a1.Value.Level, a2.Value.Level);
        Assert.Equal(a1.Value.Skills, a2.Value.Skills);
        Assert.InRange(a1.Value.Level, 1, table.MaxLevel);
        Assert.InRange(a1.Value.Kit, 0, 2);

        BotProfile? overridden = src.BuildProfile("external-bot-alpha", 0, table, levelOverride: 25);
        Assert.Equal(25, overridden!.Value.Level);

        SeatTake camperHint = new() { Slot = 0, Name = "C", AccountId = "bot-c1", Archetype = "camper", Skill = 2.0f };
        SeatTake rookieHint = new() { Slot = 1, Name = "R", AccountId = "bot-c1", Archetype = "menace", Skill = -2.0f };
        BotProfile? camper = src.BuildProfile("bot-c1", 0, table, camperHint);
        BotProfile? menace = src.BuildProfile("bot-c1", 0, table, rookieHint);
        Assert.Equal(1, camper!.Value.Kit);
        Assert.Equal(2, menace!.Value.Kit);
        Assert.True(camper.Value.Level > menace.Value.Level);

        SeatTake medicHint = new()
        {
            Slot = 2,
            Name = "M",
            AccountId = "bot-m1",
            Archetype = "medic",
            Skill = 2.0f,
            Affinities = new Dictionary<string, float> { ["medic"] = 0.95f, ["engineer"] = 0f },
        };
        MagSkillTable table212 = MagSkillTable.Embedded(MagClientVersion.Patch212);
        BotProfile? medic = src.BuildProfile("bot-m1", 0, table212, medicHint);
        Assert.Equal(0, medic!.Value.Kit);
        int reviveSkill = table212.Skills.First(s =>
            s.Factions.FirstOrDefault(f => f.Available)?.Modifiers.ContainsKey("kCharModResuscitatePercent") == true).Id;
        Assert.True((medic.Value.Skills[reviveSkill >> 5] & (1u << (reviveSkill & 31))) != 0,
            "medic wire hint should buy revive skill");

        string oldHost = fixture.Settings.Bots.BrainHost;
        try
        {
            fixture.Settings.Bots.BrainHost = "127.0.0.1";
            Assert.IsType<WireBotPersonaSource>(host.PersonaSource);
            fixture.Settings.Bots.BrainHost = "";
            Assert.IsType<WireBotPersonaSource>(host.PersonaSource);
        }
        finally
        {
            fixture.Settings.Bots.BrainHost = oldHost;
        }
    }
}
