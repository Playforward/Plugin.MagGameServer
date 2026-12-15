using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Protocol;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// The brain's extra on-foot verbs in MAG's body: <c>aim</c>, <c>crouch</c>,
/// <c>prone</c>, <c>jump</c>, <c>melee</c> and <c>swap_weapon</c> (bits 6–11
/// of the foot_shooter actions).
///
/// <para>The numbers from MAG's character.zpr [data]: crouched 2.7 m/s forward
/// and 2.2 to the side, prone 1.0; turning 3 rad/s standing, 2.5 crouched, 1.5
/// prone; a jump at 3.5 m/s, at most every 0.5 s, and no shot for 0.9 s after
/// it. Its gun's cone is weapons.lua's crouch or prone cone, and aimed down the
/// sight is scaled by the gun's and its sight's aim scales; from the hip it is
/// not (<see cref="WeaponSpread"/>). The knife is the loadout's slot 2 and its
/// ammo's character damage (100) [data].</para>
///
/// <para>What the other consoles see: the posture rides in the top bits of
/// the character state (<see cref="NetCharacterState.Posture"/>: 1 crouched, 2
/// prone, state Prone with it), a jump or a fall is state Jumpfall, as
/// people's consoles send them [log]. Aiming down the sight is not replicated
/// by the game at all (journal, 2025: no field changes), so it only tightens
/// the bot's shots. The knife's swing animation is not sent: which state or
/// message a person's knife sends has not been seen yet [unknown], so a knife
/// kill shows no swing.</para>
/// </summary>
internal sealed partial class BotGame
{
    public const uint BitAim = 64, BitCrouch = 128, BitProne = 256, BitJump = 512, BitMelee = 1024, BitSwapWeapon = 2048;

    public const float CrouchSpeed = 2.7f, SideCrouchSpeed = 2.2f, ProneSpeed = 1.0f;
    private const float JumpVelocity = 3.5f;
    private const uint JumpDelayMs = 500, JumpFireDelayMs = 900;
    /// <summary>Walking slower aimed down the sight [guess: no number found in character.zpr].</summary>
    private const float AimWalkScale = 0.65f;
    /// <summary>The knife's reach, metres, and the half-width of the swing in front, as a cosine; time between swings [guess, all].</summary>
    private const float KnifeReach = 2.0f, KnifeCone = 0.65f;
    private const uint KnifeEveryMs = 900;
    /// <summary>Time to bring the other gun up and before another swap [guess].</summary>
    private const uint SwapBusyMs = 500, SwapEveryMs = 900;
    /// <summary>Body and eye heights crouched and prone, metres [guess: standing ones are BodyHeight and EyeHeight].</summary>
    public const float CrouchBodyHeight = 1.2f, ProneBodyHeight = 0.5f, CrouchEyeHeight = 1.1f, ProneEyeHeight = 0.35f;
    /// <summary>Falling faster than this, m/s, counts as in the air (smaller drops are steps).</summary>
    private const float FallingSpeed = 1.5f;
    /// <summary>The knife's place in a MAG loadout (items' defaultKitSlots [data]).</summary>
    public const int KnifeSlot = 2;

    private static readonly FootBodyMotor CrouchTurn = new(new FootMotorConfig { Look = new LookSpec { MaxTurnDegS = 143.2f, MaxPitchDegS = Look.MaxPitchDegS, Deadzone = Look.Deadzone, CurveExponent = Look.CurveExponent }, PitchMin = -1.2f, PitchMax = PitchUp });
    private static readonly FootBodyMotor ProneTurn = new(new FootMotorConfig { Look = new LookSpec { MaxTurnDegS = 85.9f, MaxPitchDegS = Look.MaxPitchDegS, Deadzone = Look.Deadzone, CurveExponent = Look.CurveExponent }, PitchMin = -0.6f, PitchMax = 0.8f });

    internal static BotStance StanceOf(Bot bot) => bot.Prone ? BotStance.Prone : bot.Crouched ? BotStance.Crouch : BotStance.Stand;

    internal static float EyeOf(Bot bot) => bot.Prone ? ProneEyeHeight : bot.Crouched ? CrouchEyeHeight : EyeHeight;

    /// <summary>How tall a character stands for a bullet: a bot's own stance, a person's from their posture bits.</summary>
    internal float HeightOf(MagReservation seat)
    {
        if (_bySeat.TryGetValue(seat, out Bot? bot))
            return bot.Prone ? ProneBodyHeight : bot.Crouched ? CrouchBodyHeight : BodyHeight;
        EntityFlags flags = (_data ?? _host.Data) is { } data ? HumanFlags(seat, data.PlayerStates, _host.Now) : EntityFlags.None;
        return (flags & EntityFlags.Prone) != 0 ? ProneBodyHeight : (flags & EntityFlags.Crouched) != 0 ? CrouchBodyHeight : BodyHeight;
    }

    /// <summary>In the air from a jump or a real fall (not a step down), or under a parachute.</summary>
    internal static bool InAir(Bot bot) => bot.Parachuting || bot.FallSpeed < 0 || bot.FallSpeed > FallingSpeed;

    /// <summary>Before the bot walks: its posture, its aim and a jump, from the held buttons.</summary>
    private void Stance(Bot bot, uint now)
    {
        bool onGround = !bot.Parachuting && bot.FallSpeed == 0;
        bool busy = unchecked((int)(now - bot.BusyUntil)) < 0;
        bot.Prone = onGround && (bot.Held & BitProne) != 0;
        bot.Crouched = onGround && !bot.Prone && (bot.Held & BitCrouch) != 0;
        bot.Aiming = (bot.Held & BitAim) != 0 && bot.ReloadTimer <= 0 && !busy;
        if ((bot.Held & BitJump) != 0 && onGround && !bot.Crouched && !bot.Prone && unchecked((int)(now - bot.NextJumpAt)) >= 0)
        {
            bot.FallSpeed = -JumpVelocity;
            bot.NextJumpAt = now + JumpDelayMs;
            bot.NoFireUntil = now + JumpFireDelayMs;
            bot.Jumps++;
        }
    }

    /// <summary>Turning, at the stance's own rate.</summary>
    private static void Turn(Bot bot) =>
        (bot.Prone ? ProneTurn : bot.Crouched ? CrouchTurn : Motor).StepLook(ref bot.Yaw, ref bot.Pitch, bot.LookX, bot.LookY, Dt);

    /// <summary>The walking speed of the stance, along the stick (MAG's forward and side rates).</summary>
    internal static float Speed(Vector2 stick, bool sprinting, BotStance stance = BotStance.Stand, bool aiming = false)
    {
        (float forward, float side) = sprinting ? (SprintSpeed, SideSprintSpeed) : stance switch
        {
            BotStance.Prone => (ProneSpeed, ProneSpeed),
            BotStance.Crouch => (CrouchSpeed, SideCrouchSpeed),
            _ => (RunSpeed, SideRunSpeed),
        };
        float scale = aiming && !sprinting ? AimWalkScale : 1f;
        float length = stick.Length();
        if (length < 1e-6f)
            return forward * scale;
        float x = stick.X / length / side, y = stick.Y / length / forward;
        return scale / MathF.Sqrt(x * x + y * y);
    }

    /// <summary>
    /// Changes the gun in hand, keeping what was left in the one put away:
    /// a gun taken out again comes back as it was put away, not refilled.
    /// </summary>
    internal void SwitchWeapon(Bot bot, int weaponSlot)
    {
        if (bot.ActiveWeaponSlot == weaponSlot && bot.GunKnown)
            return;
        if (bot.GunKnown)
            bot.SlotAmmo[bot.ActiveWeaponSlot] = (bot.Ammo, bot.AmmoReserve);
        LoadWeapon(bot, weaponSlot);
        if (bot.SlotAmmo.Remove(weaponSlot, out (int Ammo, int Reserve) kept))
            (bot.Ammo, bot.AmmoReserve) = (Math.Min(kept.Ammo, bot.MagCapacity), kept.Reserve);
    }

    /// <summary>The knife and the swap (Weapon): true when the bot did either this tick, so it does not shoot as well.</summary>
    private bool MeleeOrSwap(Bot bot, uint now)
    {
        if ((bot.Held & BitSwapWeapon) != 0 && unchecked((int)(now - bot.NextSwapAt)) >= 0)
        {
            int other = bot.ActiveWeaponSlot == BotGear.PrimarySlot ? BotGear.SecondarySlot : BotGear.PrimarySlot;
            if (other == BotGear.PrimarySlot || HasBackupSidearm(bot))
            {
                SwitchWeapon(bot, other);
                bot.NextSwapAt = now + SwapEveryMs;
                bot.BusyUntil = Math.Max(bot.BusyUntil, now + SwapBusyMs);
                bot.Swaps++;
                return true;
            }
        }
        if ((bot.Held & BitMelee) != 0 && unchecked((int)(now - bot.NextMeleeAt)) >= 0 && KnifeOf(bot) is int knife)
        {
            bot.NextMeleeAt = now + KnifeEveryMs;
            bot.Melees++;
            if (KnifeVictim(bot) is { } victim)
                _shots.Add((bot.Seat, victim, knife));
            return true;
        }
        return false;
    }

    /// <summary>The knife the bot carries (slot 2), if it has one.</summary>
    private static int? KnifeOf(Bot bot) =>
        bot.Seat.Carried is { } carried && carried.Items.Length > KnifeSlot && carried.Items[KnifeSlot] != MagLoadout.Empty ? carried.Items[KnifeSlot] : null;

    /// <summary>The nearest enemy on foot in front of the bot within the knife's reach.</summary>
    private MagReservation? KnifeVictim(Bot bot)
    {
        Vector2 facing = new(MathF.Cos(bot.Yaw), MathF.Sin(bot.Yaw));
        MagReservation? best = null;
        float bestDistance = KnifeReach;
        foreach (MagReservation other in _game.Seats)
        {
            if (ReferenceEquals(other, bot.Seat) || !other.Alive || other.Incapacitated || !other.CharacterCreated || other.Team == bot.Seat.Team
                || other.Position is not { } position || _riding.Contains(other.CharacterIndex))
                continue;
            Vector3 feet = BotMath.ToBrain(position);
            Vector2 to = new(feet.X - bot.Position.X, feet.Y - bot.Position.Y);
            float d = to.Length();
            if (d >= bestDistance || d < 1e-4f || Vector2.Dot(to / d, facing) < KnifeCone || MathF.Abs(feet.Z - bot.Height) > 1.8f)
                continue;
            best = other;
            bestDistance = d;
        }
        return best;
    }

    /// <summary>The state and posture the other consoles are told (Replicate).</summary>
    internal (int State, byte Posture) ReplicatedState(Bot bot)
    {
        int state = bot.Parachuting ? _host.BotStateParachuting
            : InAir(bot) ? _host.BotStateJumpfall
            : bot.Prone ? _host.BotStateProne
            : bot.Sprinting ? _host.BotStateSprint
            : _host.BotStateBasic;
        byte posture = bot.Prone ? NetCharacterState.Prone : bot.Crouched ? NetCharacterState.Crouched : NetCharacterState.Standing;
        return (state, posture);
    }
}
