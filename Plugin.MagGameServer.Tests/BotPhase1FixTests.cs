using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.Medius.Tests;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// Regression tests for WO-2026-12-09-body-phase1-fixes (Parts A, B, C):
/// vehicle snapshot &amp; occupancy lock ordering, safe teardown &amp; stale-control neutralization,
/// human stance flags, weapon magazine/reserve/sidearm swap, recoil scaling, and deployable mines.
/// </summary>
[Collection(GameServerCollection.Name)]
public sealed class BotPhase1FixTests(GameServerFixture fixture)
{
    private static GridMap FlatMap(string level, Vector2 center)
    {
        float x0 = center.X - 200, x1 = center.X + 200;
        float y0 = center.Y - 200, y1 = center.Y + 200;
        const float z = 10f;
        TriangleMesh mesh = new(
            [new(x0, y0, z), new(x1, y0, z), new(x1, y1, z), new(x0, y1, z)],
            [0, 1, 2, 0, 2, 3]);
        return MeshMapBuilder.Build(level, mesh, [new MapSeed(new(center.X, center.Y, z + 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
    }

    private (MagGame Game, BotGame Body, IReadOnlyList<VehicleRun> Vehicles) CreateGame(string level = "mag_canal_final", string gameType = MagGameTypes.Domination)
    {
        MagGameComponent host = fixture.Component!;
        GameData data = host.Data;
        GameTypeRules rules = data.GameTypes.Find(gameType)!;
        GameLevelData levelData = rules.Levels.Single(l => l.Level == level);
        MagGame game = new((uint)Random.Shared.Next(10000, 999999), rules, levelData, GameLevels.Valor, GameLevels.Sver, host.Now);
        IReadOnlyList<VehicleRun> vehicles = host.BotVehicles(game);
        Vector2 origin = vehicles.Count > 0 ? new Vector2(vehicles[0].Position.X, vehicles[0].Position.Z) : Vector2.Zero;
        BotGame body = new(host, game, FlatMap(level, origin));
        body.PrepareForTest();
        return (game, body, vehicles);
    }

    private MagReservation SeatBotSoldier(MagGame game, int team, int slot, Vector3 magPos, MagLoadout? carried = null)
    {
        MagGameComponent host = fixture.Component!;
        MagReservation seat = host.SeatBot(game, team, $"Phase1Bot{slot}", slot, $"bot-phase1-{slot}");
        seat.Alive = true;
        seat.Health = 120;
        seat.MaxHealth = 120;
        seat.SpawnCount = 1;
        seat.Position = magPos;
        seat.Yaw = 0;
        seat.Pitch = 128;
        seat.Carried = carried ?? new MagLoadout();
        return seat;
    }

    [Fact]
    public async Task PartA_64_bots_with_concurrent_vehicle_and_control_threads_never_deadlock()
    {
        (MagGame game, BotGame body, IReadOnlyList<VehicleRun> vehicles) = CreateGame("mag_canal_final", MagGameTypes.Domination);
        body.PrepareForTest(fillPerTeam: 2);
        Assert.NotEmpty(vehicles);

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(25));
        List<Bot> bots = [];
        for (int i = 0; i < 64; i++)
        {
            MagReservation seat = SeatBotSoldier(game, i % 2, i, vehicles[0].Position.ToVector() + new Vector3(i * 0.5f, 0, 5));
            Bot bot = body.RegisterBotForTest(seat, i);
            bot.SpawnSeen = seat.SpawnCount;
            Vector3 brain = BotMath.ToBrain(seat.Position!.Value);
            bot.Position = new Vector2(brain.X, brain.Y);
            bot.Height = seat.Position.Value.Y;
            bots.Add(bot);
        }

        // Seat a couple of bots in a vehicle on the vehicle's team to exercise mounted + driver snapshot paths.
        VehicleRun apc = vehicles.First(v => !v.Model.Data.IsStationary && v.Model.Data.Seats.Count > 1);
        Bot apcDriver = bots.First(b => b.Seat.Team == apc.Team);
        Bot apcPassenger = bots.First(b => b.Seat.Team == apc.Team && !ReferenceEquals(b, apcDriver));
        lock (apc)
            Assert.Null(apc.Mount(apcDriver.Seat.CharacterIndex, apc.Team, 0));

        Exception? controlError = null;
        Exception? vehicleError = null;
        int controlUpdates = 0;

        Task controlWriter = Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested && Volatile.Read(ref controlUpdates) < 2000)
                {
                    uint now = fixture.Component!.Now;
                    foreach (Bot bot in bots)
                    {
                        ActRecord act = new()
                        {
                            Slot = (ushort)bot.Slot,
                            Axis0 = 16000,
                            Axis1 = 32000,
                            Axis2 = 4000,
                            Axis3 = 0,
                            Held = BotGame.BitFire,
                        };
                        body.ApplyControl(in act, now);
                        Interlocked.Increment(ref controlUpdates);
                    }
                }
            }
            catch (Exception e) { controlError = e; }
        }, TestContext.Current.CancellationToken);

        Task vehicleMutator = Task.Run(() =>
        {
            try
            {
                int flip = 0;
                while (!cts.IsCancellationRequested && Volatile.Read(ref controlUpdates) < 2000)
                {
                    foreach (VehicleRun v in vehicles)
                    {
                        lock (v)
                        {
                            v.Position = new SpawnPosition(v.Position.X + ((flip & 1) == 0 ? 0.01f : -0.01f), v.Position.Y, v.Position.Z);
                            if (ReferenceEquals(v, apc) && v.Model.Data.Seats.Count > 1)
                            {
                                ushort ch = apcPassenger.Seat.CharacterIndex;
                                if (v.SeatOf(ch) is null)
                                    v.Mount(ch, apc.Team, 1);
                                else
                                    v.Leave(ch);
                            }
                        }
                    }
                    flip++;
                }
            }
            catch (Exception e) { vehicleError = e; }
        }, TestContext.Current.CancellationToken);

        ObserveFrame observe = new();
        EventBatch batch = new();
        try
        {
            for (int tick = 0; tick < 120; tick++)
            {
                body.SnapshotVehicles();
                body.RefreshOccupancyFromSnapshot();
                body.Step();
                body.Fill(observe, batch);
                body.DoVehicleMoves();
                body.DoShots();
            }
            cts.Cancel();
            await Task.WhenAll(controlWriter, vehicleMutator).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally
        {
            cts.Cancel();
            body.Dispose();
        }

        Assert.Null(controlError);
        Assert.Null(vehicleError);
        Assert.True(observe.EntityCount >= 64);
    }

    [Fact]
    public void PartA_occupancy_refresh_before_step_shields_newly_boarded_player_on_that_tick()
    {
        (MagGame game, BotGame body, IReadOnlyList<VehicleRun> vehicles) = CreateGame("mag_canal_final", MagGameTypes.Domination);
        body.PrepareForTest(fillPerTeam: 2);
        VehicleRun apc = vehicles.First(v => !v.Model.Data.IsStationary && v.Model.Data.Seats.Count > 1);
        Vector3 apcPos = apc.Position.ToVector();
        int shooterTeam = apc.Team == 0 ? 1 : 0;

        // Place shooter on the opposing team 10 m away aiming directly at the enclosed passenger's torso height.
        Vector3 shooterMag = apcPos + new Vector3(0, 0, -10f);
        MagReservation shooterSeat = SeatBotSoldier(game, team: shooterTeam, slot: 0, shooterMag);
        Bot shooter = body.RegisterBotForTest(shooterSeat, 0);
        shooter.SpawnSeen = shooterSeat.SpawnCount;
        Vector3 shooterBrain = BotMath.ToBrain(shooterMag);
        shooter.Position = new Vector2(shooterBrain.X, shooterBrain.Y);
        shooter.Height = shooterBrain.Z;
        shooter.Yaw = MathF.PI / 2f; // facing +Y (which is MAG +Z toward apcPos)
        shooter.Pitch = 0f;

        // Player on vehicle's team sits inside an enclosed vehicle seat (passenger seat, not exposed gunner).
        MagReservation passenger = SeatBotSoldier(game, team: apc.Team, slot: 1, apcPos);
        passenger.Health = 120;
        lock (apc)
        {
            int passengerSeat = Enumerable.Range(0, apc.Model.Data.Seats.Count).First(s => !apc.Model.Data.Seats[s].IsGunner);
            Assert.Null(apc.Mount(passenger.CharacterIndex, apc.Team, passengerSeat));
        }

        try
        {
            ActRecord fire = new() { Slot = (ushort)shooter.Slot, Held = BotGame.BitFire };
            body.ApplyControl(in fire, fixture.Component!.Now);
            body.SnapshotVehicles();
            body.RefreshOccupancyFromSnapshot();
            body.Step();
            body.DoShots();

            Assert.Equal(120, passenger.Health);
        }
        finally
        {
            body.Dispose();
        }
    }

    [Fact]
    public void PartB_stale_control_neutralizer_zeros_inputs_after_250ms_and_resumes_on_next_act()
    {
        (MagGame game, BotGame body, _) = CreateGame();
        MagReservation seat = SeatBotSoldier(game, team: 0, slot: 0, Vector3.Zero);
        Bot bot = body.RegisterBotForTest(seat, 0);

        ActRecord active = new()
        {
            Slot = 0,
            Axis0 = 16384,
            Axis1 = 32767,
            Axis2 = -8192,
            Axis3 = 4096,
            Held = BotGame.BitFire | BotGame.BitSprint,
        };
        body.ApplyControl(in active, 1000);
        Assert.True(bot.HasControl);
        Assert.NotEqual(0f, bot.MoveY);
        Assert.Equal(BotGame.BitFire | BotGame.BitSprint, bot.Held);

        // Exactly at 250 ms boundary -> still live.
        BotGame.NeutralizeIfStale(bot, 1250);
        Assert.NotEqual(0f, bot.MoveY);
        Assert.Equal(BotGame.BitFire | BotGame.BitSprint, bot.Held);

        // Past 250 ms -> sticks and buttons cleared.
        BotGame.NeutralizeIfStale(bot, 1251);
        Assert.Equal(0f, bot.MoveX);
        Assert.Equal(0f, bot.MoveY);
        Assert.Equal(0f, bot.LookX);
        Assert.Equal(0f, bot.LookY);
        Assert.Equal(0u, bot.Held);
        Assert.False(bot.Sprinting);

        // Fresh Act packet restores control cleanly.
        ActRecord resumed = new() { Slot = 0, Axis1 = 16000, Held = BotGame.BitReload };
        body.ApplyControl(in resumed, 1300);
        BotGame.NeutralizeIfStale(bot, 1400);
        Assert.True(bot.MoveY > 0.4f);
        Assert.Equal(BotGame.BitReload, bot.Held);
    }

    [Fact]
    public void PartB_seat_leave_and_dispose_release_objectives_and_dismount_vehicles()
    {
        (MagGame game, BotGame body, IReadOnlyList<VehicleRun> vehicles) = CreateGame("mag_canal_final", MagGameTypes.Domination);
        body.PrepareForTest(fillPerTeam: 2);
        MagGameComponent host = fixture.Component!;
        IReadOnlyList<ObjectiveRun> runs = game.ObjectivesWith(host.Data.ObjectiveStates);
        VehicleRun vehicle = vehicles.First(v => v.Model.Data.Seats.Count >= 2);
        ObjectiveRun[] workable = [.. runs.Where(r => r.StartTarget(true, host.Data.ObjectiveStates) is not null).Take(2)];
        Assert.Equal(2, workable.Length);

        MagReservation s0 = SeatBotSoldier(game, vehicle.Team, 0, vehicle.Position.ToVector());
        MagReservation s1 = SeatBotSoldier(game, vehicle.Team, 1, vehicle.Position.ToVector());
        Bot b0 = body.RegisterBotForTest(s0, 0);
        Bot b1 = body.RegisterBotForTest(s1, 1);

        int[] nonGunnerOrAny = Enumerable.Range(0, vehicle.Model.Data.Seats.Count)
            .OrderBy(s => vehicle.Model.Data.Seats[s].IsGunner ? 1 : 0)
            .Take(2)
            .ToArray();
        lock (vehicle)
        {
            Assert.Null(vehicle.Mount(s0.CharacterIndex, vehicle.Team, nonGunnerOrAny[0]));
            Assert.Null(vehicle.Mount(s1.CharacterIndex, vehicle.Team, nonGunnerOrAny[1]));
        }
        b0.Vehicle = vehicle;
        b0.VehicleSeat = nonGunnerOrAny[0];
        b1.Vehicle = vehicle;
        b1.VehicleSeat = nonGunnerOrAny[1];

        ObjectiveRun r0 = workable[0];
        ObjectiveRun r1 = workable[1];
        Assert.True(r0.Start(activate: true, host.Data.ObjectiveStates, s0.CharacterIndex, host.Now, timeScale: 1f));
        Assert.True(r1.Start(activate: true, host.Data.ObjectiveStates, s1.CharacterIndex, host.Now, timeScale: 1f));
        b0.Working = new BotObjectives.Entry(r0, 0);
        b1.Working = new BotObjectives.Entry(r1, 1);

        // 1. Brain-requested SeatLeave on slot 0 -> Rebalance releases r0 and dismounts s0.
        body.EnqueueBrainLeaveForTest(0, "test churn");
        body.Rebalance();

        Assert.Equal(1, body.Count);
        Assert.Equal(ObjectiveState.NoActor, r0.Actor);
        lock (vehicle)
            Assert.Null(vehicle.SeatOf(s0.CharacterIndex));
        Assert.Equal(s1.CharacterIndex, r1.Actor); // bot 1 untouched until Dispose

        // 2. Dispose cleans up remaining bot 1 (r1 released, vehicle dismounted, Count == 0).
        body.Dispose();
        Assert.Equal(0, body.Count);
        Assert.Equal(ObjectiveState.NoActor, r1.Actor);
        lock (vehicle)
            Assert.Empty(vehicle.Occupants);
    }

    [Fact]
    public void PartC_human_flags_map_player_states_and_recent_firing()
    {
        PlayerStates states = fixture.Component!.Data.PlayerStates;
        MagGame game = CreateGame().Game;
        MagReservation human = new("human-1", 1, "Human", game.Id, 0, DateTime.MaxValue, 0) { Game = game };

        human.LastState = NetCharacterState.Of(states.Prone);
        Assert.True(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Prone));

        human.LastState = NetCharacterState.Of(states.DeployedProne);
        EntityFlags deployedProne = BotGame.HumanFlags(human, states, 1000);
        Assert.True(deployedProne.HasFlag(EntityFlags.Prone | EntityFlags.Aiming));

        human.LastState = NetCharacterState.Of(states.Sprint);
        Assert.True(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Sprinting));

        human.LastState = NetCharacterState.Of(states.Jumpfall);
        Assert.True(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Airborne));

        human.LastState = NetCharacterState.Of(states.Parachuting);
        Assert.True(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Airborne));

        human.LastState = NetCharacterState.Of(states.Cover);
        Assert.True(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Crouched));

        // Posture bits as people's consoles send them [log]: 1 crouched, 2 prone; Arg1 left over from an objective is not a crouch.
        human.LastState = new NetCharacterState(NetCharacterState.Crouched, (byte)states.Basic, 0, 0, 0);
        Assert.True(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Crouched));
        human.LastState = new NetCharacterState(NetCharacterState.Prone, (byte)states.Prone, 0, 0, 0);
        Assert.True(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Prone));
        Assert.False(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Crouched));
        human.LastState = new NetCharacterState(NetCharacterState.Standing, (byte)states.Basic, 1, 13, 0);
        Assert.False(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Crouched));

        human.LastState = NetCharacterState.Of(states.DeployedWeapon);
        Assert.True(BotGame.HumanFlags(human, states, 1000).HasFlag(EntityFlags.Aiming));

        human.LastFiredAt = 900;
        Assert.True(BotGame.HumanFlags(human, states, 1150).HasFlag(EntityFlags.Firing));  // 250 ms window
        Assert.False(BotGame.HumanFlags(human, states, 1151).HasFlag(EntityFlags.Firing)); // >250 ms expires
    }

    [Fact]
    public void PartC_weapon_ammo_loads_real_capacities_and_extended_magazine()
    {
        Items items = fixture.Component!.Data.Items;
        ItemData m4a1 = items.FindByName("m4a1")!;
        ItemData p90 = items.FindByName("p90")!;
        ItemData mk46 = items.FindByName("mk46_mod0")!;

        int m4Cap = m4a1.Details!.MagazineCapacity!.Value;
        int m4Init = m4a1.Details.InitialMagazineCount!.Value;
        int m4Ext = m4a1.Details.ExtendedMagazineCapacity!.Value;
        MagLoadout loadout = new();
        loadout.Items[BotGear.PrimarySlot] = (ushort)m4a1.Id;
        Assert.Equal((m4Cap, m4Cap * (m4Init - 1)), BotGear.WeaponAmmo(loadout, BotGear.PrimarySlot, items));

        int p90Cap = p90.Details!.MagazineCapacity!.Value;
        int p90Init = p90.Details.InitialMagazineCount!.Value;
        loadout.Items[BotGear.PrimarySlot] = (ushort)p90.Id;
        Assert.Equal((p90Cap, p90Cap * (p90Init - 1)), BotGear.WeaponAmmo(loadout, BotGear.PrimarySlot, items));

        int mkCap = mk46.Details!.MagazineCapacity!.Value;
        int mkInit = mk46.Details.InitialMagazineCount!.Value;
        loadout.Items[BotGear.PrimarySlot] = (ushort)mk46.Id;
        Assert.Equal((mkCap, mkCap * (mkInit - 1)), BotGear.WeaponAmmo(loadout, BotGear.PrimarySlot, items));

        // Verify AttachType == 7 (kAttachTypeExtendedMagazine) uses ExtendedMagazineCapacity in slot 15.
        Items withExt = new()
        {
            Enums = items.Enums,
            All =
            [
                m4a1,
                new ItemData
                {
                    Id = 9901,
                    Name = "test_extended_mag",
                    Details = new ItemDetails { AttachType = 7 },
                },
            ],
        };
        loadout.Items[BotGear.PrimarySlot] = (ushort)m4a1.Id;
        loadout.Items[BotGear.PrimaryMagSlot] = 9901;
        Assert.Equal((m4Ext, m4Ext * (m4Init - 1)), BotGear.WeaponAmmo(loadout, BotGear.PrimarySlot, withExt));
    }

    [Fact]
    public void PartC_reload_depletes_reserve_then_swaps_to_sidearm_and_recoil_scales_by_category()
    {
        GameData data = fixture.Component!.Data;
        ItemData m4a1 = data.Items.FindByName("m4a1")!;
        ItemData pistol = data.Items.All.First(i => data.Items.CategoryOf(i.Id) == "SideArm"
            && i.Details?.Ammo is { } a && data.Ammo.FindHitscan(a) is not null);

        MagLoadout carried = new();
        carried.Items[BotGear.PrimarySlot] = (ushort)m4a1.Id;
        carried.Items[BotGear.SecondarySlot] = (ushort)pistol.Id;

        (MagGame game, BotGame body, _) = CreateGame();
        MagReservation seat = SeatBotSoldier(game, 0, 0, Vector3.Zero, carried);
        Bot bot = body.RegisterBotForTest(seat, 0);
        bot.SpawnSeen = seat.SpawnCount;
        body.LoadWeapon(bot, BotGear.PrimarySlot);

        Assert.Equal(m4a1.Details!.MagazineCapacity!.Value, bot.Ammo);
        Assert.Equal(m4a1.Details.MagazineCapacity.Value * (m4a1.Details.InitialMagazineCount!.Value - 1), bot.AmmoReserve);
        Assert.Equal(BotGear.PrimarySlot, bot.ActiveWeaponSlot);

        // Drain primary to 0 rounds and leave 15 rounds in reserve, then trigger reload via Step().
        bot.Ammo = 0;
        bot.AmmoReserve = 15;
        ActRecord holdFire = new() { Slot = 0, Held = BotGame.BitFire };
        uint now = fixture.Component.Now;
        body.ApplyControl(in holdFire, now);
        body.Step(); // starts reload timer
        Assert.True(bot.ReloadTimer > 0f);

        // Step until reload completes cleanly without firing off the newly loaded rounds.
        ActRecord holdReload = new() { Slot = 0, Held = BotGame.BitReload };
        for (int t = 0; t < 120 && bot.ReloadTimer > 0f; t++)
        {
            body.ApplyControl(in holdReload, now);
            body.Step();
        }
        Assert.Equal(BotGear.PrimarySlot, bot.ActiveWeaponSlot);
        Assert.Equal(0, bot.AmmoReserve);
        Assert.Equal(15, bot.Ammo);

        // Drain remaining 15 rounds; with reserve == 0, Step() swaps to sidearm in SecondarySlot.
        bot.Ammo = 0;
        body.ApplyControl(in holdFire, now);
        body.Step();

        Assert.Equal(BotGear.SecondarySlot, bot.ActiveWeaponSlot);
        Assert.Equal(pistol.Id, bot.ActiveWeaponItemId);
        Assert.True(bot.Ammo > 0);

        // Verify recoil pitch kick ordering by weapon category.
        (float shotgun, _) = BotGame.RecoilFor("Shotgun", WeaponSpread.Rifle);
        (float sniper, _) = BotGame.RecoilFor("SniperRifle", WeaponSpread.Rifle);
        (float lmg, _) = BotGame.RecoilFor("MachineGun", WeaponSpread.Rifle);
        (float ar, _) = BotGame.RecoilFor("AssaultRifle", WeaponSpread.Rifle);
        (float smg, _) = BotGame.RecoilFor("SubMachineGun", WeaponSpread.Rifle);
        Assert.True(shotgun > sniper && sniper > lmg && lmg > ar && ar > smg);

        body.Dispose();
    }

    [Fact]
    public void PartC_deployable_mines_enforce_limits_emit_deployables_and_detonate_on_trigger()
    {
        MagGameComponent host = fixture.Component!;
        Items items = host.Data.Items;
        ItemData claymore = items.FindByName("claymore_mine_green")!;
        ItemData atMine = items.FindByName("anti_tank_mine_green")!;

        MagLoadout carried = new();
        carried.Items[3] = (ushort)claymore.Id;
        carried.Items[4] = (ushort)atMine.Id;

        (MagGame game, BotGame body, IReadOnlyList<VehicleRun> vehicles) = CreateGame("mag_canal_final", MagGameTypes.Domination);
        body.PrepareForTest(fillPerTeam: 2);
        Vector3 baseMag = vehicles[0].Position.ToVector() + new Vector3(10f, 0f, 10f);
        MagReservation botSeat = SeatBotSoldier(game, 0, 0, baseMag, carried);
        Bot bot = body.RegisterBotForTest(botSeat, 0);
        bot.SpawnSeen = botSeat.SpawnCount;
        Vector3 botBrain = BotMath.ToBrain(baseMag);
        bot.Position = new Vector2(botBrain.X, botBrain.Y);
        bot.Height = botBrain.Z;
        body.Equip(bot);

        // 1. Out-of-reach place is refused (Count stays full).
        int claymoreBefore = bot.Gear.Single(g => g.Id == BotGear.Claymore).Left;
        Assert.Equal(2, claymoreBefore);
        body.EnqueueUseForTest(bot, new CommandRecord
        {
            Slot = 0,
            Kind = CommandKind.UseItem,
            Id = BotGear.Claymore,
            X = botBrain.X + 10f,
            Y = botBrain.Y,
            Z = botBrain.Z,
        });
        body.DoGear();
        Assert.Equal(2, bot.Gear.Single(g => g.Id == BotGear.Claymore).Left);
        Assert.Empty(game.Mines);

        // 2. Valid place within reach consumes 1 Claymore, sets BusyUntil, creates PendingMine & emits Deployable.
        body.EnqueueUseForTest(bot, new CommandRecord
        {
            Slot = 0,
            Kind = CommandKind.UseItem,
            Id = BotGear.Claymore,
            X = botBrain.X + 0.5f,
            Y = botBrain.Y,
            Z = botBrain.Z,
        });
        body.DoGear();
        Assert.Equal(1, bot.Gear.Single(g => g.Id == BotGear.Claymore).Left);
        Assert.Single(game.Mines);
        Assert.True(unchecked((int)(bot.BusyUntil - host.Now)) > 0);

        ObserveFrame frame = new();
        EventBatch batch = new();
        body.Fill(frame, batch);
        Assert.Contains(frame.Entities.Take(frame.EntityCount),
            e => e.Kind == EntityKind.Deployable && e.HeldItem == BotGear.Claymore && e.Team == 0);

        // 3. Attempting another place while BusyUntil hasn't elapsed is refused ("hands busy").
        body.EnqueueUseForTest(bot, new CommandRecord
        {
            Slot = 0,
            Kind = CommandKind.UseItem,
            Id = BotGear.AntiTankMine,
            X = botBrain.X + 0.5f,
            Y = botBrain.Y,
            Z = botBrain.Z,
        });
        body.DoGear();
        Assert.Equal(3, bot.Gear.Single(g => g.Id == BotGear.AntiTankMine).Left);

        // 4. MaxPlaced eviction on MagGame.PlaceMine (e.g. MaxPlaced = 2 evicts oldest when 3rd is placed).
        PendingMine m1 = game.Mines[0];
        ProjectileAmmo clayAmmo = host.Data.Ammo.FindProjectile(claymore.Details!.Ammo!)!;
        game.PlaceMine(baseMag + new Vector3(1, 0, 0), Quaternion.Identity, clayAmmo, botSeat, host.Now, BotGear.Claymore, maxPlaced: 2, out PendingMine? evicted0);
        Assert.Null(evicted0);
        game.PlaceMine(baseMag + new Vector3(2, 0, 0), Quaternion.Identity, clayAmmo, botSeat, host.Now, BotGear.Claymore, maxPlaced: 2, out PendingMine? evicted1);
        Assert.Same(m1, evicted1);
        Assert.Equal(2, game.Mines.Count);

        // 5. Detonation when armed and enemy enters trigger radius.
        game.PlaceMine(baseMag + new Vector3(50, 0, 0), Quaternion.Identity, clayAmmo, botSeat, host.Now - 5000u, BotGear.Claymore, maxPlaced: 10, out _);
        MagReservation enemy = SeatBotSoldier(game, 1, 9, baseMag + new Vector3(50.5f, 0, 0));
        enemy.Health = 120;

        host.RunMines(game);
        Assert.True(enemy.Health < 120f, $"expected claymore detonation to damage enemy, health={enemy.Health}");

        body.Dispose();
    }
}
