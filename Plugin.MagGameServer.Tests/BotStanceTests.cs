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
/// The brain's extra on-foot verbs in MAG's body (BotStance.cs): aim, crouch,
/// prone, jump, melee and swap_weapon change the bot's speed, cone, height,
/// what the other consoles are told, and what the brain sees.
/// </summary>
[Collection(GameServerCollection.Name)]
public sealed class BotStanceTests(GameServerFixture fixture)
{
    private static GridMap FlatMap(string level)
    {
        const float z = 10f;
        TriangleMesh mesh = new(
            [new(-200, -200, z), new(200, -200, z), new(200, 200, z), new(-200, 200, z)],
            [0, 1, 2, 0, 2, 3]);
        return MeshMapBuilder.Build(level, mesh, [new MapSeed(new(0, 0, z + 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
    }

    private (MagGame Game, BotGame Body) CreateGame()
    {
        MagGameComponent host = fixture.Component!;
        GameTypeRules rules = host.Data.GameTypes.Find(MagGameTypes.Domination)!;
        GameLevelData levelData = rules.Levels.Single(l => l.Level == "mag_canal_final");
        MagGame game = new((uint)Random.Shared.Next(10000, 999999), rules, levelData, GameLevels.Valor, GameLevels.Sver, host.Now);
        BotGame body = new(host, game, FlatMap("mag_canal_final"));
        body.PrepareForTest();
        return (game, body);
    }

    private MagLoadout Kit()
    {
        GameData data = fixture.Component!.Data;
        MagLoadout carried = new();
        carried.Items[BotGear.PrimarySlot] = (ushort)data.Items.FindByName("m4a1")!.Id;
        carried.Items[BotGear.SecondarySlot] = (ushort)data.Items.All.First(i => data.Items.CategoryOf(i.Id) == "SideArm"
            && i.Details?.Ammo is { } a && data.Ammo.FindHitscan(a) is not null).Id;
        carried.Items[BotGame.KnifeSlot] = (ushort)data.Items.FindByName("knife_green")!.Id;
        return carried;
    }

    private Bot Seat(MagGame game, BotGame body, int team, int slot, Vector2 at, float yaw = 0)
    {
        MagReservation seat = fixture.Component!.SeatBot(game, team, $"StanceBot{slot}", slot, $"bot-stance-{slot}");
        seat.Alive = true;
        seat.Health = seat.MaxHealth = 120;
        seat.SpawnCount = 1;
        seat.Position = BotMath.ToMag(at, 10f);
        seat.Carried = Kit();
        Bot bot = body.RegisterBotForTest(seat, slot);
        bot.SpawnSeen = seat.SpawnCount;
        bot.Position = at;
        bot.Height = 10f;
        bot.Yaw = yaw;
        body.LoadWeapon(bot, BotGear.PrimarySlot);
        return bot;
    }

    private void Hold(BotGame body, Bot bot, uint held, short forward = 0, int ticks = 1)
    {
        for (int i = 0; i < ticks; i++)
        {
            ActRecord act = new() { Slot = (ushort)bot.Slot, Axis1 = forward, Held = held };
            body.ApplyControl(in act, fixture.Component!.Now);
            body.Step();
        }
    }

    [Fact]
    public void The_manifest_declares_the_six_verbs_in_bit_order()
    {
        (_, BotGame body) = CreateGame();
        try
        {
            List<string> actions = body.Manifest(MagClientVersion.Patch212).ControlModes["foot_shooter"].Actions;
            Assert.Equal(BotGame.BitAim, 1u << actions.IndexOf("aim"));
            Assert.Equal(BotGame.BitCrouch, 1u << actions.IndexOf("crouch"));
            Assert.Equal(BotGame.BitProne, 1u << actions.IndexOf("prone"));
            Assert.Equal(BotGame.BitJump, 1u << actions.IndexOf("jump"));
            Assert.Equal(BotGame.BitMelee, 1u << actions.IndexOf("melee"));
            Assert.Equal(BotGame.BitSwapWeapon, 1u << actions.IndexOf("swap_weapon"));
        }
        finally
        {
            body.Dispose();
        }
    }

    [Fact]
    public void Stances_walk_at_MAGs_rates_and_aiming_tightens_the_cone()
    {
        Vector2 forward = new(0, 1), side = new(1, 0);
        Assert.Equal(2.7f, BotGame.Speed(forward, false, BotStance.Crouch), 3);
        Assert.Equal(2.2f, BotGame.Speed(side, false, BotStance.Crouch), 3);
        Assert.Equal(1.0f, BotGame.Speed(forward, false, BotStance.Prone), 3);
        Assert.True(BotGame.Speed(forward, false, BotStance.Stand, aiming: true) < 4.5f);

        WeaponSpread m4 = WeaponSpread.Rifle;
        Assert.True(m4.HalfAngle(0, BotStance.Stand, aimed: true) < m4.HalfAngle(0, BotStance.Stand, aimed: false));
        WeaponSpreadTable table = WeaponSpreadTable.For(MagClientVersion.Patch212);
        WeaponSpread real = table.Find("m4a1")!;
        Assert.True(real.HalfAngle(0, BotStance.Prone) < real.HalfAngle(0, BotStance.Crouch));
        Assert.True(real.HalfAngle(0, BotStance.Crouch) < real.HalfAngle(0, BotStance.Stand));
    }

    [Fact]
    public void Crouching_and_going_prone_slow_the_bot_lower_it_and_reach_the_other_consoles()
    {
        (MagGame game, BotGame body) = CreateGame();
        try
        {
            Bot bot = Seat(game, body, 0, 0, Vector2.Zero);
            PlayerStates states = fixture.Component!.Data.PlayerStates;

            Hold(body, bot, BotGame.BitCrouch, forward: 32767, ticks: 20);
            Assert.True(bot.Crouched);
            Assert.InRange(bot.Velocity.Length(), 2.5f, 2.8f);
            Assert.Equal((states.Basic, NetCharacterState.Crouched), body.ReplicatedState(bot));
            Assert.Equal(BotGame.CrouchBodyHeight, body.HeightOf(bot.Seat));

            Hold(body, bot, BotGame.BitProne | BotGame.BitCrouch, forward: 32767, ticks: 20);
            Assert.True(bot.Prone);
            Assert.False(bot.Crouched);
            Assert.InRange(bot.Velocity.Length(), 0.9f, 1.05f);
            Assert.Equal((states.Prone, NetCharacterState.Prone), body.ReplicatedState(bot));
            Assert.Equal(BotGame.ProneBodyHeight, body.HeightOf(bot.Seat));

            // Sprint does not work crouched: the stick at full forward with sprint stays at the crouch rate.
            Hold(body, bot, BotGame.BitCrouch | BotGame.BitSprint, forward: 32767, ticks: 20);
            Assert.False(bot.Sprinting);
            Assert.InRange(bot.Velocity.Length(), 2.5f, 2.8f);

            Hold(body, bot, 0, ticks: 2);
            Assert.False(bot.Crouched || bot.Prone);
            Assert.Equal((states.Basic, NetCharacterState.Standing), body.ReplicatedState(bot));
        }
        finally
        {
            body.Dispose();
        }
    }

    [Fact]
    public void A_jump_rises_shows_as_Jumpfall_holds_fire_and_needs_the_bot_on_its_feet()
    {
        (MagGame game, BotGame body) = CreateGame();
        try
        {
            Bot bot = Seat(game, body, 0, 0, Vector2.Zero);
            PlayerStates states = fixture.Component!.Data.PlayerStates;

            Hold(body, bot, BotGame.BitCrouch | BotGame.BitJump);
            Assert.Equal(0, bot.Jumps); // crouched: no jump

            Hold(body, bot, BotGame.BitJump, ticks: 3);
            Assert.Equal(1, bot.Jumps);
            Assert.True(bot.Height > 10.05f, $"height {bot.Height}");
            Assert.Equal(states.Jumpfall, body.ReplicatedState(bot).State);
            int ammo = bot.Ammo;
            Hold(body, bot, BotGame.BitFire);
            Assert.Equal(ammo, bot.Ammo); // no shot for 0.9 s after a jump

            Hold(body, bot, 0, ticks: 60);
            Assert.Equal(10f, bot.Height, 2);
            Assert.Equal(states.Basic, body.ReplicatedState(bot).State);
        }
        finally
        {
            body.Dispose();
        }
    }

    [Fact]
    public void The_knife_hurts_an_enemy_in_front_within_reach_and_no_one_further()
    {
        (MagGame game, BotGame body) = CreateGame();
        try
        {
            Bot attacker = Seat(game, body, 0, 0, Vector2.Zero, yaw: 0);
            Bot near = Seat(game, body, 1, 1, new Vector2(1.5f, 0));
            Bot far = Seat(game, body, 1, 2, new Vector2(-4f, 0));

            Hold(body, attacker, BotGame.BitMelee);
            body.DoShots();
            Assert.Equal(1, attacker.Melees);
            Assert.True(near.Seat.Health < 120 || near.Seat.Incapacitated || !near.Seat.Alive, $"health {near.Seat.Health}");
            Assert.Equal(120, far.Seat.Health);
            Assert.Equal(BotGear.PrimarySlot, attacker.ActiveWeaponSlot); // the gun stays in hand
        }
        finally
        {
            body.Dispose();
        }
    }

    [Fact]
    public void Swapping_keeps_what_was_left_in_each_gun()
    {
        (MagGame game, BotGame body) = CreateGame();
        try
        {
            Bot bot = Seat(game, body, 0, 0, Vector2.Zero);
            bot.Ammo = 7;
            bot.AmmoReserve = 30;

            Hold(body, bot, BotGame.BitSwapWeapon);
            Assert.Equal(BotGear.SecondarySlot, bot.ActiveWeaponSlot);
            int pistolAmmo = bot.Ammo;

            bot.NextSwapAt = bot.BusyUntil = 0;
            Hold(body, bot, BotGame.BitSwapWeapon);
            Assert.Equal(BotGear.PrimarySlot, bot.ActiveWeaponSlot);
            Assert.Equal((7, 30), (bot.Ammo, bot.AmmoReserve));
            Assert.Equal(2, bot.Swaps);
            Assert.True(pistolAmmo > 0);
        }
        finally
        {
            body.Dispose();
        }
    }

    [Fact]
    public void A_persons_posture_bits_set_their_height_for_a_bots_bullets()
    {
        (MagGame game, BotGame body) = CreateGame();
        try
        {
            PlayerStates states = fixture.Component!.Data.PlayerStates;
            MagReservation person = fixture.Component.SeatBot(game, 1, "StancePerson", 9, "stance-person");
            person.LastState = new NetCharacterState(NetCharacterState.Crouched, (byte)states.Basic, 0, 0, 0);
            Assert.Equal(BotGame.CrouchBodyHeight, body.HeightOf(person));
            person.LastState = new NetCharacterState(NetCharacterState.Prone, (byte)states.Prone, 0, 0, 0);
            Assert.Equal(BotGame.ProneBodyHeight, body.HeightOf(person));
            person.LastState = new NetCharacterState(NetCharacterState.Standing, (byte)states.Basic, 1, 13, 0);
            Assert.Equal(BotGame.BodyHeight, body.HeightOf(person));
        }
        finally
        {
            body.Dispose();
        }
    }
}
