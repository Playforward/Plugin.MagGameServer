using System.Numerics;
using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

internal sealed partial class BotGame
{
    private const float VehicleHullMiddle = 1.4f, VehicleHullRadius = 2.2f;
    public const float GunnerExposed = 0.6f;

    private readonly List<(MagReservation Shooter, MagReservation Victim, int? WeaponItem)> _shots = [];
    private readonly List<(MagReservation Shooter, VehicleRun Vehicle, int? WeaponItem)> _vehicleShots = [];

    internal void LoadWeapon(Bot bot, int weaponSlot)
    {
        GameData? data = _data ?? _host.Data;
        bot.ActiveWeaponSlot = weaponSlot;
        bot.ReloadTimer = 0;
        bot.FireCooldown = 0;
        bot.Spread = 0;
        if (bot.Seat.Carried is not { } carried || data is null || (uint)weaponSlot >= (uint)carried.Items.Length
            || carried.Items[weaponSlot] == MagLoadout.Empty)
        {
            bot.ActiveWeaponItemId = -1;
            bot.WeaponCategory = null;
            bot.MagCapacity = Magazine;
            bot.Ammo = Magazine;
            bot.AmmoReserve = Magazine * 5;
            bot.Gun = WeaponSpread.Rifle;
            bot.GunKnown = false;
            return;
        }
        int itemId = carried.Items[weaponSlot];
        (int mag, int reserve) = BotGear.WeaponAmmo(carried, weaponSlot, data.Items);
        bot.ActiveWeaponItemId = itemId;
        bot.WeaponCategory = data.Items.CategoryOf(itemId);
        bot.MagCapacity = mag;
        bot.Ammo = mag;
        bot.AmmoReserve = reserve;
        bot.Gun = _host.BotGun(bot.Seat, weaponSlot);
        bot.GunKnown = true;
    }

    private bool HasBackupSidearm(Bot bot)
    {
        GameData? data = _data ?? _host.Data;
        if (data is null || bot.Seat.Carried is not { } carried || carried.Items.Length <= BotGear.SecondarySlot)
            return false;
        int sidearmId = carried.Items[BotGear.SecondarySlot];
        if (sidearmId == MagLoadout.Empty)
            return false;
        return data.Items.Find(sidearmId)?.Details?.Ammo is { } ammoId && data.Ammo.FindHitscan(ammoId) is not null;
    }

    private void Weapon(Bot bot)
    {
        if (!bot.GunKnown && bot.Seat.Carried is not null)
            LoadWeapon(bot, bot.ActiveWeaponSlot);
        bot.FireCooldown -= Dt;
        bot.Spread = bot.Gun.Settle(bot.Spread, bot.Velocity.Length() / RunSpeed, Dt, StanceOf(bot));
        if (Launcher(bot))
            return;
        if (unchecked((int)(_host.Now - bot.BusyUntil)) < 0)
            return;
        if (MeleeOrSwap(bot, _host.Now)) // BotStance.cs
            return;
        if (bot.ReloadTimer > 0)
        {
            bot.ReloadTimer -= Dt;
            if (bot.ReloadTimer <= 0)
            {
                int load = Math.Min(bot.MagCapacity - bot.Ammo, bot.AmmoReserve);
                bot.Ammo += load;
                bot.AmmoReserve -= load;
            }
            return;
        }
        bool wantReload = ((bot.Held & BitReload) != 0 && bot.Ammo < bot.MagCapacity)
            || (bot.Ammo == 0 && (bot.Held & BitFire) != 0);
        if (wantReload)
        {
            if (bot.AmmoReserve > 0)
            {
                bot.ReloadTimer = 2.4f * MathF.Max(0.5f, 1 + bot.Seat.Perk("kCharModReloadTime"));
                return;
            }
            if (bot.Ammo == 0 && bot.ActiveWeaponSlot == BotGear.PrimarySlot && HasBackupSidearm(bot))
            {
                SwitchWeapon(bot, BotGear.SecondarySlot);
                bot.BusyUntil = Math.Max(bot.BusyUntil, _host.Now + 500);
                return;
            }
        }
        if ((bot.Held & BitFire) != 0 && bot.FireCooldown <= 0 && bot.Ammo > 0 && !bot.Sprinting && unchecked((int)(_host.Now - bot.NoFireUntil)) >= 0)
            Fire(bot);
    }

    internal static (float PitchKickRad, float YawSigmaRad) RecoilFor(string? weaponCategory, WeaponSpread gun) => weaponCategory switch
    {
        "Shotgun" => (0.028f, 0.008f),
        "SniperRifle" => (0.022f, 0.005f),
        "MachineGun" => (0.009f, 0.0055f),
        "SideArm" => (0.008f, 0.003f),
        "SubMachineGun" => (0.004f, 0.0035f),
        _ => (0.006f, 0.003f),
    };

    private void Fire(Bot bot)
    {
        if (!bot.GunKnown)
            LoadWeapon(bot, bot.ActiveWeaponSlot);
        bot.Ammo--;
        bot.LastFiredAt = _host.Now;
        bot.FireCooldown = bot.Gun.RefireTime;
        BotStance stance = StanceOf(bot);
        Vector2 off = bot.Gun.Scatter(bot.Spread, (float)_random.NextDouble(), (float)_random.NextDouble(), stance, bot.Aiming);
        bot.Spread = bot.Gun.Fired(bot.Spread, stance);
        float yaw = bot.Yaw + off.X, pitch = bot.Pitch + off.Y;
        int? weaponItem = bot.ActiveWeaponSlot != BotGear.PrimarySlot && bot.ActiveWeaponItemId > 0 ? bot.ActiveWeaponItemId : null;
        Shoot(bot, yaw, pitch, 200f, weaponItem);
        (float pitchKick, float yawSigma) = RecoilFor(bot.WeaponCategory, bot.Gun);
        bot.Pitch = Math.Clamp(bot.Pitch + pitchKick, PitchDown, PitchUp);
        bot.Yaw = BotMath.Wrap(bot.Yaw + Gaussian() * yawSigma);
    }

    private void Shoot(Bot bot, float yaw, float pitch, float range, int? turretItem)
    {
        Vector3 aim = new(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch));
        Vector3 eye = new(bot.Position, bot.Height + (bot.Vehicle is null ? EyeOf(bot) : EyeHeight));
        float reach = _map.Mesh?.Raycast(eye, aim, range) ?? range;
        long nowMs = _host.Now;

        MagReservation? hit = null;
        foreach (MagReservation other in _game.Seats)
        {
            // Teammates too (2026-12-15): a bullet hits whoever is first in the line, and MAG's
            // FriendlyFireDamageMultiplier (0.5 in every rule set) decides what a friend takes (BotShot).
            if (ReferenceEquals(other, bot.Seat) || !other.Alive || !other.CharacterCreated || other.Position is not { } position)
                continue;
            if (_riding.Contains(other.CharacterIndex))
                continue;
            Vector3 feet = BotMath.ToBrain(position);
            if (!other.IsBot && _humanMotion.TryGetLatest(other.CharacterIndex, out _, out Vector2 vel, out long atMs, out bool wasAlive) && wasAlive)
            {
                float age = Math.Min(0.25f, unchecked(nowMs - atMs) / 1000f);
                if (age >= 0)
                    feet += new Vector3(vel * age, 0);
            }
            Vector2 d = new(feet.X - eye.X, feet.Y - eye.Y), flat = new(aim.X, aim.Y);
            float flatLength = flat.Length();
            if (flatLength < 1e-4f)
                continue;
            float along = Vector2.Dot(d, flat / flatLength);
            if (along <= 0 || d.LengthSquared() - along * along > BodyRadius * BodyRadius)
                continue;
            float distance = along / flatLength;
            float height = eye.Z + aim.Z * distance - feet.Z;
            float tall = _atGuns.Contains(other.CharacterIndex) ? BodyHeight : HeightOf(other);
            if (distance >= reach || height < (_atGuns.Contains(other.CharacterIndex) ? BodyHeight - GunnerExposed : 0) || height > tall)
                continue;
            reach = distance;
            hit = other;
        }
        VehicleRun? struck = null;
        foreach (VehicleSnapshot vehicle in _vehicleSnapshots)
        {
            if (vehicle.Destroyed || vehicle.TurretDestroyed || vehicle.Team == bot.Seat.Team || ReferenceEquals(vehicle.Vehicle, bot.Vehicle))
                continue;
            Vector3 centre = vehicle.BrainPosition + new Vector3(0, 0, VehicleHullMiddle);
            float radius = vehicle.IsStationary ? vehicle.HitRadius : VehicleHullRadius;
            Vector3 toCentre = centre - eye;
            float along = Vector3.Dot(toCentre, aim);
            if (along <= 0 || along >= reach)
                continue;
            float miss = (toCentre - aim * along).LengthSquared();
            if (miss > radius * radius)
                continue;
            float entry = along - MathF.Sqrt(radius * radius - miss);
            if (entry >= reach)
                continue;
            reach = MathF.Max(0, entry);
            struck = vehicle.Vehicle;
            hit = null;
        }
        // A suppressed gun carries less far (BotGear.Loudness): the event's Value says how much less.
        float loudness = turretItem is null ? BotGear.Loudness(bot.Seat.Carried, bot.ActiveWeaponSlot, _data!.Items, bot.Seat.Modifier("kCharModSuppressorSoundSignature")) : 0;
        _events.Add(new EventRecord { Kind = EventKind.Shot, A = EntityId(bot.Seat), X = bot.Position.X, Y = bot.Position.Y, Z = eye.Z, Value = loudness });
        if (struck is not null)
            _vehicleShots.Add((bot.Seat, struck, turretItem));
        else if (hit is not null)
            _shots.Add((bot.Seat, hit, turretItem));
    }

    internal void DoShots()
    {
        (MagReservation Shooter, MagReservation Victim, int? WeaponItem)[] shots;
        (MagReservation Shooter, VehicleRun Vehicle, int? WeaponItem)[] vehicleShots;
        lock (_gate)
        {
            if (_shots.Count == 0 && _vehicleShots.Count == 0)
                return;
            shots = [.. _shots];
            _shots.Clear();
            vehicleShots = [.. _vehicleShots];
            _vehicleShots.Clear();
        }
        foreach ((MagReservation shooter, VehicleRun vehicle, int? turretItem) in vehicleShots)
            _host.BotShotVehicle(shooter, vehicle, turretItem);
        foreach ((MagReservation shooter, MagReservation victim, int? turretItem) in shots)
            _host.BotShot(shooter, victim, turretItem);
    }

    private float Gaussian()
    {
        double u = Math.Max(_random.NextDouble(), 1e-9), v = _random.NextDouble();
        return (float)(Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * v));
    }
}
