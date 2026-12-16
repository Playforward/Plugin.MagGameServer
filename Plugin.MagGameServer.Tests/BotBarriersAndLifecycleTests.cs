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
public sealed class BotBarriersAndLifecycleTests(GameServerFixture fixture)
{
    private static GridMap FlatMap(string level)
    {
        TriangleMesh mesh = new(
            [new(-500, -500, 10), new(500, -500, 10), new(500, 500, 10), new(-500, 500, 10)],
            [0, 1, 2, 0, 2, 3]);
        return MeshMapBuilder.Build(level, mesh, [new MapSeed(new(0, 0, 10.5f), 0, 1)], new MeshMapOptions { CellSize = 4f }, out _);
    }

    [Fact]
    public void BotBarriers_maps_gate_and_bridge_polarity_deltas_and_wrecked_vehicles()
    {
        MagGameComponent host = fixture.Component!;
        GameTypeRules dom = host.Data.GameTypes.Find(MagGameTypes.Domination)!;
        GameLevelData level = dom.Levels.First(l => l.Level == "mag_unalaska_final");
        MagGame game = new((uint)Random.Shared.Next(10000, 999999), dom, level, GameLevels.Valor, GameLevels.Sver, host.Now);

        BotObjectives objectives = host.BotObjectivesFor(game);
        BotBarriers barriers = new(objectives, objectives.States);
        List<BarrierSpec>? specs = barriers.BuildManifestBarriers();
        Assert.NotNull(specs);
        Assert.NotEmpty(specs!);

        BotObjectives.Entry? gateEntry = objectives.Repairs.FirstOrDefault(r => r.Run.Info.SubType is "Gate" or "Fortification");
        BotObjectives.Entry? bridgeEntry = objectives.Repairs.FirstOrDefault(r => r.Run.Info.SubType == "Bridge");
        Assert.NotNull(gateEntry);
        Assert.NotNull(bridgeEntry);

        BarrierSpec gateSpec = specs!.Single(s => s.Id == gateEntry!.Index);
        BarrierSpec bridgeSpec = specs!.Single(s => s.Id == bridgeEntry!.Index);
        // Intact Gate blocks; intact Bridge is open.
        Assert.True(gateSpec.InitiallyBlocked);
        Assert.False(bridgeSpec.InitiallyBlocked);
        Assert.Equal(gateEntry!.Index, gateSpec.ObjectiveId);
        Assert.Equal(bridgeEntry!.Index, bridgeSpec.ObjectiveId);

        // No changes initially.
        Assert.Null(barriers.PollChanges([]));

        // Destroy both the gate and the bridge: Gate opens (false), Bridge blocks (true).
        byte completed = objectives.States.Completed;
        lock (gateEntry.Run)
            gateEntry.Run.Set(completed, 0, host.Now, objectives.States);
        lock (bridgeEntry.Run)
            bridgeEntry.Run.Set(completed, 0, host.Now, objectives.States);

        NavBarriersMessage? delta = barriers.PollChanges([]);
        Assert.NotNull(delta);
        Assert.NotNull(delta!.States);
        Assert.False(delta.States![gateEntry.Index]);
        Assert.True(delta.States![bridgeEntry.Index]);
        Assert.Null(barriers.PollChanges([]));

        // Add a wrecked moving vehicle -> dynamic obstacle emitted; restore vehicle -> obstacle cleared.
        BotGame.VehicleSnapshot wreckedApc = new()
        {
            EntityId = 0x50000001u,
            Destroyed = true,
            IsStationary = false,
            BrainPosition = new Vector3(120, 240, 10),
            Drive = new DriveSpec { LengthM = 6.5f, WidthM = 3.0f },
        };
        NavBarriersMessage? wreckMsg = barriers.PollChanges([wreckedApc]);
        Assert.NotNull(wreckMsg);
        DynamicObstacleSpec obs = Assert.Single(wreckMsg!.Obstacles!);
        Assert.Equal(0x50000001u, obs.Id);
        Assert.Equal(3.25f, obs.RadiusM);

        NavBarriersMessage? clearedMsg = barriers.PollChanges([]);
        Assert.NotNull(clearedMsg);
        Assert.Empty(clearedMsg!.Obstacles!);
    }

    [Fact]
    public void OfferSpawns_populates_spatial_kind_contested_and_delay_metadata()
    {
        MagGameComponent host = fixture.Component!;
        GameTypeRules rules = host.Data.GameTypes.Find(MagGameTypes.Sabotage)!;
        GameLevelData levelData = rules.Levels.First(l => l.Level == "mag_cosmodrome_final");
        MagGame game = new((uint)Random.Shared.Next(10000, 999999), rules, levelData, GameLevels.Valor, GameLevels.Sver, host.Now);

        using BotGame body = new(host, game, FlatMap(levelData.Level));
        body.PrepareForTest();

        // Open attacker forward parachute drop zones (team 0).
        foreach ((ushort idx, SpawnPointInfo info) in SpawnPoints.All(levelData.Level))
        {
            if (info.Team == 0 && info.IsParachuteDrop)
                game.SetSpawnPointActive(idx, true);
        }

        // Put a living enemy right on top of the first active team-0 parachute spawn point to mark it contested.
        (ushort contestedIdx, SpawnPointInfo contestedInfo) = SpawnPoints.All(levelData.Level).First(p => p.Info.Team == 0 && p.Info.IsParachuteDrop);
        MagReservation enemy = host.SeatBot(game, 1, "EnemyWatcher", 99, "enemy-watch");
        enemy.Alive = true;
        enemy.Position = contestedInfo.Position.ToVector();

        MagReservation seat = host.SeatBot(game, 0, "SpawnTester", 0, "spawn-test");
        Bot bot = body.RegisterBotForTest(seat, 0);

        ChoiceMessage? choice = body.OfferSpawnsForTest(bot);
        Assert.NotNull(choice);
        Assert.Equal("spawn_point", choice!.Kind);
        Assert.True(choice.Options.Count >= 2);
        Assert.All(choice.Options, o =>
        {
            Assert.NotNull(o.X);
            Assert.NotNull(o.Y);
            Assert.NotNull(o.Z);
            Assert.False(string.IsNullOrEmpty(o.Kind));
            Assert.NotNull(o.Contested);
            Assert.NotNull(o.DelayS);
        });
        Assert.Contains(choice.Options, o => o.Kind == "parachute");
        Assert.Contains(choice.Options, o => o.Contested == false);
        Assert.Contains(choice.Options, o => o.Label == $"spawn {contestedIdx}" && o.Contested == true);
    }

    [Fact]
    public async Task BotGame_sends_scoreboard_phase_when_match_ends()
    {
        MagGameComponent host = fixture.Component!;
        GameTypeRules rules = host.Data.GameTypes.Find(MagGameTypes.Suppression)!;
        GameLevelData levelData = rules.Levels.First();
        MagGame game = new((uint)Random.Shared.Next(10000, 999999), rules, levelData, GameLevels.Valor, GameLevels.Sver, host.Now);

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        TaskCompletionSource sawScoreboard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stop = false;
        Task brainTask = Task.Run(() =>
        {
            using TcpClient client = listener.AcceptTcpClient();
            client.NoDelay = true;
            using FrameStream frames = new(client.GetStream());
            while (!Volatile.Read(ref stop) && frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
            {
                if (type == MessageType.Bye)
                    break;
                if (type == MessageType.Hello)
                    frames.WriteJson(MessageType.Welcome, new Welcome { WorldId = 7, MapLoaded = true });
                else if (type == MessageType.Phase)
                {
                    PhaseMessage p = Json.Decode<PhaseMessage>(payload.Span);
                    if (p.Phase == "scoreboard")
                        sawScoreboard.TrySetResult();
                }
            }
        }, TestContext.Current.CancellationToken);

        using BotGame body = new(host, game, FlatMap(levelData.Level));
        try
        {
            Assert.True(body.Start("127.0.0.1", port, fillPerTeam: 0, fixture.Settings!.Version));
            game.Score.Change(1, -game.Score.Points[1], 0);
            game.Score.Advance(host.Now);
            Assert.True(game.Ended);
            await sawScoreboard.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            Volatile.Write(ref stop, true);
            body.Dispose();
            await brainTask;
        }
    }
}
