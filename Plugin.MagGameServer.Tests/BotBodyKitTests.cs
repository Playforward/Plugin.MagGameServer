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
        });

        using BotGame body = new(host, game, FlatMap(levelData.Level));
        try
        {
            // Start() returns true immediately without blocking on SeatTake.
            Assert.True(body.Start("127.0.0.1", port, fillPerTeam: 1, fixture.Settings!.Version));
            await seatsRequested.Task.WaitAsync(TimeSpan.FromSeconds(3));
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
            await brainTask.WaitAsync(TimeSpan.FromSeconds(3));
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
