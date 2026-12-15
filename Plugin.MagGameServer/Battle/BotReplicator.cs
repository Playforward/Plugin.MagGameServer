using BotBrain.Protocol;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

internal sealed partial class BotGame
{
    private void Replicate()
    {
        List<(ushort Character, Dictionary<int, Action<FieldWriter>> Fields)> changes = [];
        CharacterFields layout = _host.BotFieldLayout;
        lock (_gate)
        {
            foreach (Bot bot in _bots)
            {
                MagReservation seat = bot.Seat;
                if (!seat.Alive || seat.Incapacitated || seat.Position is not { } position)
                    continue;
                Dictionary<int, Action<FieldWriter>> fields = [];
                if (bot.Vehicle is not null)
                {
                    if (bot.Mode == ControlMode.Turret && bot.Turret is { } run && GunFields(bot) is { Count: > 0 } aim)
                        _aims.Add((run, aim));
                    continue;
                }
                (int state, byte posture) = ReplicatedState(bot); // BotStance.cs
                if (state != bot.SentState || posture != bot.SentPosture)
                {
                    bot.SentState = state;
                    bot.SentPosture = posture;
                    NetCharacterState value = NetCharacterState.Of(state, posture);
                    fields[layout.State] = f => f.Value(value.Write);
                }
                SpawnPosition at = new(position.X, position.Y, position.Z);
                if (MathF.Abs(at.X - bot.SentPosition.X) > 0.03f || MathF.Abs(at.Y - bot.SentPosition.Y) > 0.03f || MathF.Abs(at.Z - bot.SentPosition.Z) > 0.03f)
                {
                    bot.SentPosition = at;
                    fields[layout.Position] = f => f.Value(at.Write);
                }
                byte pitch = seat.Pitch ?? 128;
                if (pitch != bot.SentPitch)
                {
                    bot.SentPitch = pitch;
                    fields[layout.Pitch] = f => f.U8(pitch);
                }
                ushort yaw = seat.Yaw ?? 0;
                if (yaw != bot.SentYaw)
                {
                    bot.SentYaw = yaw;
                    fields[layout.Yaw] = f => f.Value(w => w.WriteBits(yaw, CharacterSpawn.YawBits));
                }
                if (_host.BotShowWeapons)
                    Weapon(bot, layout, fields);
                if (fields.Count > 0)
                    changes.Add((seat.CharacterIndex, fields));
            }
        }
        if (changes.Count > 0)
            _host.ReplicateBots(_game, changes);
        (TurretRun Run, Dictionary<int, Action<FieldWriter>> Values)[] aims;
        lock (_gate)
        {
            aims = [.. _aims];
            _aims.Clear();
        }
        foreach ((TurretRun run, Dictionary<int, Action<FieldWriter>> values) in aims)
            _host.BotAimTurret(_game, run, values);
    }

    private Dictionary<int, Action<FieldWriter>>? GunFields(Bot bot)
    {
        if (_host.BotTurretLayout is not { } layout || bot.Vehicle is not { } vehicle || !_vehicleIndex.TryGetValue(vehicle, out int idx))
            return null;
        Dictionary<int, Action<FieldWriter>> values = [];
        float yaw = BotTurret.MagYaw(bot.GunYaw, _vehicleSnapshots[idx].BrainYaw, SeatFacing(bot)), pitch = BotTurret.MagPitch(bot.GunPitch);
        if (float.IsNaN(bot.SentGunYaw) || MathF.Abs(BotMath.Wrap(yaw - bot.SentGunYaw)) > 0.005f)
        {
            bot.SentGunYaw = yaw;
            values[layout.Yaw] = f => f.Value(w => BotTurret.WriteSigned(w, yaw, 3, 7));
        }
        if (float.IsNaN(bot.SentGunPitch) || MathF.Abs(pitch - bot.SentGunPitch) > 0.005f)
        {
            bot.SentGunPitch = pitch;
            values[layout.Pitch] = f => f.Value(w => BotTurret.WriteSigned(w, pitch, 1, 8));
        }
        int held = layout.Fields.FirstOrDefault(f => f.Type == "NetInventoryItem")?.Index ?? -1;
        if (held >= 0 && bot.GunRounds != bot.SentGunRounds)
        {
            bot.SentGunRounds = bot.GunRounds;
            NetInventoryItem rounds = new(1, 0, 0, (byte)Math.Min(255, bot.GunRounds), false);
            values[held] = f => f.Value(rounds.Write);
        }
        return values;
    }

    private static void Weapon(Bot bot, CharacterFields layout, Dictionary<int, Action<FieldWriter>> fields)
    {
        if (layout.Items is not [int first, int second, ..] || bot.Seat.Carried is not { Items.Length: > 0 } carried || carried.Items[0] == MagLoadout.Empty)
            return;
        byte inventory = bot.Seat.InventoryRevision;
        bool reloading = bot.ReloadTimer > 0;
        if (bot.Ammo != bot.SentAmmo || reloading != bot.SentReloading || bot.ActiveWeaponSlot != bot.SentWeaponSlot)
        {
            bot.SentAmmo = bot.Ammo;
            bot.SentReloading = reloading;
            bot.SentWeaponSlot = bot.ActiveWeaponSlot;
            NetInventoryItem gun = new(inventory, (byte)bot.ActiveWeaponSlot, 0, (byte)Math.Min(255, bot.Ammo), reloading);
            fields[first] = f => f.Value(gun.Write);
        }
        if (!bot.SentKit)
        {
            bot.SentKit = true;
            bot.SentHandSlot = -1;
            if (carried.Items.Length > 4 && carried.Items[4] != MagLoadout.Empty)
            {
                NetInventoryItem gear = new(inventory, 4, 0, 1, false);
                fields[second] = f => f.Value(gear.Write);
            }
            if (second + 1 < layout.Count && layout.TypeOf(second + 1) == "bool")
                fields[second + 1] = f => f.Bool(true);
        }
        if (bot.HandSlot != bot.SentHandSlot && second + 1 < layout.Count && layout.TypeOf(second + 1) == "bool")
        {
            bot.SentHandSlot = bot.HandSlot;
            if (bot.HandSlot >= 0)
            {
                int left = bot.Gear.FirstOrDefault(g => g.ItemSlot == bot.HandSlot).Left;
                NetInventoryItem gear = new(inventory, (byte)bot.HandSlot, 0, (byte)Math.Clamp(left < 0 ? 1 : left, 0, 255), false);
                fields[second] = f => f.Value(gear.Write);
            }
            bool gun = bot.HandSlot < 0;
            fields[second + 1] = f => f.Bool(gun);
        }
    }
}
