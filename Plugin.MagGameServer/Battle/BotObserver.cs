using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Protocol;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

internal sealed partial class BotGame
{
    private readonly VelocityEstimator _humanMotion = new()
    {
        TeleportThresholdM = 12f,
        MaxSpeedMs = 12f,
        MinDtS = 0.02f,
        MaxDtS = 0.6f,
        HoldVelocityMs = 300,
    };

    private readonly VelocityEstimator _vehicleMotion = new()
    {
        TeleportThresholdM = 20f,
        MaxSpeedMs = 40f,
        MinDtS = 0.02f,
        MaxDtS = 1f,
        HoldVelocityMs = 399,
    };

    private readonly List<(uint Id, Vector3 At, int Item, int Team, uint Until)> _clouds = [];
    private uint _nextCloudId = 0x50000000;

    private static uint EntityId(MagReservation seat) => seat.CharacterIndex + 1u;

    internal static EntityFlags HumanFlags(MagReservation seat, PlayerStates states, uint now)
    {
        EntityFlags flags = EntityFlags.Human;
        if (seat.LastState is { } st)
        {
            // The posture bits (NetCharacterState.Posture) [log]: 1 crouched, 2 prone; the Prone states as well.
            if (st.Posture == NetCharacterState.Prone || st.State == states.Prone || st.State == states.DeployedProne)
                flags |= EntityFlags.Prone;
            else if (st.Posture == NetCharacterState.Crouched || st.State == states.Cover)
                flags |= EntityFlags.Crouched;
            if (st.State == states.Sprint)
                flags |= EntityFlags.Sprinting;
            if (st.State == states.Jumpfall || st.State == states.Parachuting)
                flags |= EntityFlags.Airborne;
            if (st.State == states.Parachuting)
                flags |= EntityFlags.Parachuting; // under a canopy (agreed 2026-12-16): the brain steers to a landing zone
            if (st.State == states.DeployedWeapon || st.State == states.DeployedProne)
                flags |= EntityFlags.Aiming;
        }
        if (seat.LastFiredAt is { } firedAt && unchecked((int)(now - firedAt)) is >= 0 and <= 250)
            flags |= EntityFlags.Firing;
        return flags;
    }

    internal void Fill(ObserveFrame frame, EventBatch batch)
    {
        uint now = _host.Now;
        GameData? data = _data ?? _host.Data;
        IReadOnlyList<MagReservation> seats = _game.Seats;
        if (frame.Entities.Length < seats.Count)
            frame.Entities = new EntityRecord[seats.Count * 2];
        if (frame.Agents.Length < _bots.Count)
            frame.Agents = new AgentRecord[_bots.Count];
        if (frame.Observers.Length < seats.Count)
            frame.Observers = new ObserverRecord[seats.Count * 2];
        frame.Tick = _tick;
        frame.TimeMs = now;
        frame.EntityCount = frame.AgentCount = frame.ObserverCount = 0;
        FillVehicles(frame);

        foreach (MagReservation seat in seats)
        {
            if (!seat.CharacterCreated)
                continue;
            bool alive = seat.Alive && !seat.Incapacitated;
            EntityFlags flags = alive ? EntityFlags.Alive : EntityFlags.None;
            if (seat.Incapacitated)
                flags |= EntityFlags.Downed;
            ushort heldItem = BotGear.Rifle;
            if (data is not null && seat.Carried is { } carried && BotGear.PrimarySlot < carried.Items.Length)
            {
                int slot = _bySeat.TryGetValue(seat, out Bot? b) ? b.ActiveWeaponSlot : BotGear.PrimarySlot;
                if ((uint)slot < (uint)carried.Items.Length && BotGear.ManifestId(data.Items.Find(carried.Items[slot]), data.Items) is { } mid)
                    heldItem = (ushort)mid;
            }
            EntityRecord record = new() { Id = EntityId(seat), Kind = EntityKind.Player, Team = (byte)seat.Team, HeldItem = heldItem, Seat = 255 };
            if (_aboardSnapshot.TryGetValue(seat.CharacterIndex, out var place))
            {
                flags |= EntityFlags.InSeat;
                record.Parent = place.VehicleId;
                record.Seat = (byte)place.Seat;
            }
            SeatEvent(seat, record.Parent, record.Seat);
            if (_bySeat.TryGetValue(seat, out Bot? bot))
            {
                record.X = bot.Position.X;
                record.Y = bot.Position.Y;
                record.Z = bot.Height;
                record.Vx = bot.Velocity.X;
                record.Vy = bot.Velocity.Y;
                record.Yaw = bot.Yaw;
                record.Pitch = bot.Pitch;
                if (bot.Sprinting)
                    flags |= EntityFlags.Sprinting;
                if (bot.Parachuting || bot.FallSpeed > 0.1f || bot.FallSpeed < 0)
                    flags |= EntityFlags.Airborne;
                if (bot.Parachuting)
                    flags |= EntityFlags.Parachuting;
                if (bot.Prone)
                    flags |= EntityFlags.Prone;
                else if (bot.Crouched)
                    flags |= EntityFlags.Crouched;
                if (bot.Aiming)
                    flags |= EntityFlags.Aiming;
                if (bot.LastFiredAt is { } botFiredAt && unchecked((int)(now - botFiredAt)) is >= 0 and <= 250)
                    flags |= EntityFlags.Firing;
                bool gun = bot.Vehicle is not null && bot.Mode == ControlMode.Turret;
                ControlMode mode = bot.Vehicle is null ? ControlMode.FootShooter : bot.Mode;
                frame.Agents[frame.AgentCount++] = new AgentRecord
                {
                    Slot = (ushort)bot.Slot,
                    Entity = record.Id,
                    ControlMode = mode,
                    AmmoInMag = gun ? TurretHeat.Unlimited : (ushort)Math.Clamp(bot.Ammo, 0, ushort.MaxValue),
                    AmmoReserve = gun ? TurretHeat.Unlimited : (ushort)Math.Clamp(bot.AmmoReserve, 0, ushort.MaxValue),
                    Cooldowns = gun ? BotTurret.HeatByte(bot.Heat, bot.LockedFor) : Cooldowns(bot, now),
                };
                if (mode != bot.SentMode)
                {
                    bot.SentMode = mode;
                    _events.Add(new EventRecord { Kind = EventKind.ControlMode, A = record.Id, B = (uint)mode, C = mode == ControlMode.FootShooter ? record.Id : record.Parent });
                }
            }
            else
            {
                flags |= data is not null ? HumanFlags(seat, data.PlayerStates, now) : EntityFlags.Human;
                uint eid = record.Id;
                string accountId = seat.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var humanInfo = (seat.AccountName, accountId, seat.Team);
                if (!_humansSent.TryGetValue(eid, out var sent) || sent != humanInfo)
                {
                    _humansSent[eid] = humanInfo;
                    _pendingPlayers.Add(new PlayerInfo { Entity = eid, Name = seat.AccountName, AccountId = accountId, Team = seat.Team });
                }
                if (seat.Position is not { } position)
                    continue;
                Vector3 at = BotMath.ToBrain(position);
                if (record.Parent != 0)
                {
                    int vIndex = (int)(record.Parent - BotTurret.VehicleIdBase);
                    if ((uint)vIndex < (uint)_vehicleSnapshots.Count)
                        at = _vehicleSnapshots[vIndex].BrainPosition;
                }
                Vector2 velocity = _humanMotion.Update(seat.CharacterIndex, at, now, alive: true);
                record.X = at.X;
                record.Y = at.Y;
                record.Z = at.Z;
                record.Vx = velocity.X;
                record.Vy = velocity.Y;
                record.Yaw = BotMath.BrainYaw(seat.Yaw ?? 0);
                record.Pitch = BotMath.BrainPitch(seat.Pitch ?? 128);
                frame.Observers[frame.ObserverCount++] = new ObserverRecord
                {
                    Entity = record.Id,
                    X = at.X,
                    Y = at.Y,
                    Z = at.Z + ((flags & EntityFlags.Prone) != 0 ? ProneEyeHeight : (flags & EntityFlags.Crouched) != 0 ? CrouchEyeHeight : EyeHeight),
                    Yaw = record.Yaw,
                    Pitch = record.Pitch,
                    Fov = 1.4f,
                };
            }
            record.Flags = flags;
            record.Health = (byte)Math.Clamp(seat.MaxHealth > 0 ? seat.Health / seat.MaxHealth * 254 : 0, 0, 254);
            if (frame.EntityCount == frame.Entities.Length)
                Array.Resize(ref frame.Entities, frame.EntityCount * 2);
            frame.Entities[frame.EntityCount++] = record;
        }

        if (data is not null)
        {
            foreach (PendingGrenade grenade in _game.Grenades)
            {
                if (BotGear.ManifestIdOfAmmo(grenade.Ammo.Id, data.Items) is not { } item)
                    continue;
                Vector3 at = BotMath.ToBrain(grenade.Position);
                if (frame.EntityCount == frame.Entities.Length)
                    Array.Resize(ref frame.Entities, frame.EntityCount * 2);
                frame.Entities[frame.EntityCount++] = new EntityRecord
                {
                    Id = 0x40000000u | (grenade.ThrownAt & 0xFFFFF) << 8 | (uint)(grenade.Thrower.CharacterIndex & 0xFF), Kind = EntityKind.Projectile,
                    Team = (byte)grenade.Thrower.Team, Flags = EntityFlags.Alive, X = at.X, Y = at.Y, Z = at.Z, HeldItem = (ushort)item,
                    Parent = EntityId(grenade.Thrower), Health = 255,
                };
            }
            foreach (PendingMine mine in _game.Mines)
            {
                int item = mine.ItemId > 0 ? mine.ItemId : BotGear.ManifestIdOfAmmo(mine.Ammo.Id, data.Items) ?? 0;
                if (item <= 0)
                    continue;
                Vector3 at = BotMath.ToBrain(mine.Position);
                if (frame.EntityCount == frame.Entities.Length)
                    Array.Resize(ref frame.Entities, frame.EntityCount * 2);
                frame.Entities[frame.EntityCount++] = new EntityRecord
                {
                    Id = mine.Id, Kind = EntityKind.Deployable, Team = (byte)mine.Owner.Team, Flags = EntityFlags.Alive,
                    X = at.X, Y = at.Y, Z = at.Z, HeldItem = (ushort)item, Parent = EntityId(mine.Owner), Health = 255,
                };
            }
            _clouds.RemoveAll(c => unchecked((int)(now - c.Until)) >= 0);
            foreach ((uint id, Vector3 at, int item, int team, _) in _clouds)
            {
                if (frame.EntityCount == frame.Entities.Length)
                    Array.Resize(ref frame.Entities, frame.EntityCount * 2);
                frame.Entities[frame.EntityCount++] = new EntityRecord
                {
                    Id = id, Kind = EntityKind.Deployable, Team = (byte)team, Flags = EntityFlags.Alive,
                    X = at.X, Y = at.Y, Z = at.Z, HeldItem = (ushort)item, Health = 255
                };
            }
        }
        FillSupplies(frame); // resupply points (BotSupply.cs)
        _objectives?.Poll(now, _events);
        batch.Tick = _tick;
        batch.Count = 0;
        foreach (EventRecord e in _events)
            batch.Add(e);
        _events.Clear();
    }

    private void FillVehicles(ObserveFrame frame)
    {
        uint now = _host.Now;
        for (int i = 0; i < _vehicleSnapshots.Count; i++)
        {
            VehicleSnapshot v = _vehicleSnapshots[i];
            if (v.Kind < 0)
                continue;
            bool alive = !v.Destroyed && !v.Returning;
            Vector3 p = v.BrainPosition;
            Vector2 velocity = _vehicleMotion.Update(v.EntityId, p, now, alive: true);
            float max = v.MaxHealth;
            if (frame.EntityCount == frame.Entities.Length)
                Array.Resize(ref frame.Entities, frame.EntityCount * 2);
            frame.Entities[frame.EntityCount++] = new EntityRecord
            {
                Id = v.EntityId, Kind = EntityKind.Vehicle, Team = (byte)v.Team, Flags = alive ? EntityFlags.Alive : EntityFlags.None,
                X = p.X, Y = p.Y, Z = p.Z, Vx = velocity.X, Vy = velocity.Y, Yaw = v.BrainYaw,
                Appearance = (ushort)v.Kind, Health = (byte)(max > 0 ? Math.Clamp(v.Health / max * 254, 0, 254) : 255), Seat = 255,
            };
        }
    }

    private void SeatEvent(MagReservation seat, uint vehicle, byte place)
    {
        (uint, byte) now = (vehicle, place);
        if (_seatsSeen.TryGetValue(seat.CharacterIndex, out var before) ? before == now : vehicle == 0)
            return;
        _seatsSeen[seat.CharacterIndex] = now;
        _events.Add(new EventRecord { Kind = EventKind.SeatChange, A = EntityId(seat), B = vehicle, C = place });
    }

    public void OnExplosion(Vector3 magAt, ProjectileAmmo ammo, MagReservation thrower)
    {
        if (_data is null || BotGear.ManifestIdOfAmmo(ammo.Id, _data.Items) is not { } item)
            return;
        Vector3 at = BotMath.ToBrain(magAt);
        lock (_gate)
        {
            _events.Add(new EventRecord
            {
                Kind = EventKind.Explosion, A = EntityId(thrower), C = (uint)item, X = at.X, Y = at.Y, Z = at.Z,
                Value = MathF.Max(ammo.FullDamageRadius, 1f)
            });
            if (item is BotGear.Smoke or BotGear.Gas)
                _clouds.Add((_nextCloudId++, at, item, thrower.Team, _host.Now + (uint)((ammo.Duration ?? 30) * 1000)));
        }
    }

    public void OnRevived(MagReservation patient, MagReservation doctor)
    {
        lock (_gate)
            _events.Add(new EventRecord { Kind = EventKind.Revive, A = EntityId(patient), B = EntityId(doctor) });
    }

    public void OnDeath(MagReservation victim, MagReservation killer)
    {
        lock (_gate)
            _events.Add(new EventRecord { Kind = EventKind.Death, A = EntityId(victim), B = EntityId(killer), C = 1 });
    }

    public void OnGameEnd(int winner, int teamCount)
    {
        lock (_gate)
            for (int t = 0; t < teamCount; t++)
                _events.Add(new EventRecord { Kind = EventKind.Score, A = (uint)t, Value = t == winner ? 1f : 0f });
    }

    public void OnHurt(MagReservation victim, MagReservation? attacker, float damage)
    {
        Vector3 toward = default;
        if (attacker?.Position is { } from && victim.Position is { } at)
        {
            Vector3 d = BotMath.ToBrain(from) - BotMath.ToBrain(at);
            d.Z = 0;
            if (d.LengthSquared() > 1e-6f)
                toward = Vector3.Normalize(d);
        }
        lock (_gate)
            _events.Add(new EventRecord
            {
                Kind = EventKind.Damage,
                A = EntityId(victim),
                B = attacker is null ? 0 : EntityId(attacker),
                X = toward.X,
                Y = toward.Y,
                Value = damage,
            });
    }

    public void OnVehicleHurt(VehicleRun vehicle, MagReservation attacker, float damage)
    {
        int index = -1;
        IReadOnlyList<VehicleRun> vehicles = _host.BotVehicles(_game);
        for (int i = 0; i < vehicles.Count && index < 0; i++)
            if (ReferenceEquals(vehicles[i], vehicle))
                index = i;
        if (index < 0)
            return;
        lock (_gate)
            _events.Add(new EventRecord { Kind = EventKind.Damage, A = BotTurret.VehicleIdBase + (uint)index, B = EntityId(attacker), Value = damage });
    }

    public void OnHumanShot(MagReservation shooter)
    {
        if (shooter.Position is not { } position)
            return;
        Vector3 at = BotMath.ToBrain(position);
        lock (_gate)
            _events.Add(new EventRecord
            {
                Kind = EventKind.Shot, A = EntityId(shooter), X = at.X, Y = at.Y, Z = at.Z + EyeHeight,
                // A person's suppressor quietens their shots to the bots too [guess: the primary is in hand].
                Value = _data is null || _atGuns.Contains(shooter.CharacterIndex) || _riding.Contains(shooter.CharacterIndex) ? 0 : BotGear.Loudness(shooter.Carried, BotGear.PrimarySlot, _data.Items, shooter.Modifier("kCharModSuppressorSoundSignature")),
            });
    }
}
