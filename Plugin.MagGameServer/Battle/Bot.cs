using System.Numerics;
using BotBrain.Protocol;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>One bot: its seat in the game and the body the game server moves for it.</summary>
internal sealed class Bot(MagReservation seat, int slot)
{
    public readonly MagReservation Seat = seat;
    public readonly int Slot = slot;

    // In the brain's space: ground position, height of the feet, yaw and pitch in radians.
    public Vector2 Position, Velocity;
    public float Height, FallSpeed, Yaw, Pitch;
    public bool Sprinting;
    /// <summary>Stance and aim from the extra verbs (BotStance.cs), and their timers and counts.</summary>
    public bool Crouched, Prone, Aiming;
    public uint NextJumpAt, NoFireUntil, NextMeleeAt, NextSwapAt;
    public int Jumps, Melees, Swaps;
    /// <summary>What was left in a gun put away, by loadout slot (BotStance.SwitchWeapon); cleared each life.</summary>
    public readonly Dictionary<int, (int Ammo, int Reserve)> SlotAmmo = [];
    public int SpawnSeen = -1;
    public uint RespawnAt;
    /// <summary>The armed structure of its side its next spawn was last chosen for (MAG space; default for none): a new one makes it choose again.</summary>
    public System.Numerics.Vector3 RushedFor;

    // Controls, as the brain last set them.
    public float MoveX, MoveY, LookX, LookY;
    public uint Held;
    public uint LastControlMs;
    public bool HasControl;

    public int Ammo = BotGame.Magazine;
    public int MagCapacity = BotGame.Magazine;
    public int AmmoReserve = BotGame.Magazine * 5;
    public int ActiveWeaponSlot = BotGear.PrimarySlot;
    public int ActiveWeaponItemId = -1;
    public int SentWeaponSlot = -1;
    public string? WeaponCategory;
    public uint? LastFiredAt;
    public float ReloadTimer, FireCooldown;
    /// <summary>The gun in hand (refreshed each life) and how spread it is, 0..1; see <see cref="WeaponSpread"/>.</summary>
    public WeaponSpread Gun = WeaponSpread.Rifle;
    public float Spread;
    public bool GunKnown;

    /// <summary>The objective it is working (holding interact at), and until when not to ask again after a refusal.</summary>
    public BotObjectives.Entry? Working;
    public uint WorkRefusedUntil;

    /// <summary>On a map with a navigation mesh, the polygon of the floor it is on (0: look it up).</summary>
    public long Polygon;

    /// <summary>Coming down from a drop zone by parachute, and the floor it lands on (height, mesh polygon).</summary>
    public bool Parachuting;
    /// <summary>Resupply (BotSupply.cs): when it next takes a share at a supply point, and how many shares it has taken.</summary>
    public uint NextSupplyAt;
    public int Refills;
    /// <summary>Spawn choice (BotSupply.cs): the spawn points offered (index of the option to point), and the brain's pick (-1 none).</summary>
    public int[] OfferedSpawns = [];
    public int SpawnPick = -1;
    public float LandHeight;
    public long LandPolygon;

    // What the clients were last told.
    public SpawnPosition SentPosition;
    public ushort SentYaw = ushort.MaxValue;
    public byte SentPitch;
    public int SentState = -1, SentPosture = -1;
    public int SentAmmo = -1;
    public bool SentReloading, SentKit;

    // Gear (Heavy, Gear1, Gear2 slots), hand state, launcher and downed/loadout tracking.
    public readonly List<BotGearItem> Gear = [];
    public uint BusyUntil;
    public int HandSlot = -1, SentHandSlot = -1;
    public int LauncherSlot = -1;
    public uint LauncherRaisedAt, LauncherUntil;
    public bool LauncherFired;
    public bool WasDown, GiveUpSent;
    public int[] OfferedLoadouts = [];

    // Guns and seats (BotTurret; BotBrain's turret and ride modes).
    public VehicleRun? Vehicle;
    public int VehicleSeat = -1;
    public ControlMode Mode = ControlMode.FootShooter, SentMode = ControlMode.FootShooter;
    public TurretRun? Turret;
    public VehicleTurretData? TurretData;
    public float GunYaw, GunPitch, Heat, LockedFor, SinceGunShot = 100f, GunSpreadNow;
    public WeaponSpread GunSpread = WeaponSpread.Rifle;
    public int GunRounds = 250, SentGunRounds = -1;
    public float SentGunYaw = float.NaN, SentGunPitch = float.NaN;

    // At the wheel (BotDrive, BotGame.Drive.cs).
    public BotBrain.Maps.GroundVehicle? Motion;
    public Vector3 SentVehicleAt;
    public Quaternion SentVehicleRotation;
    public float SentThrottle = float.NaN;
    public readonly Dictionary<ushort, uint> StruckAt = [];
}
