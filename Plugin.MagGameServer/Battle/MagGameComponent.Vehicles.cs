using Plugin.Medius.Transport;
using System.Numerics;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// The levels' vehicles (<see cref="Vehicles"/>): made with the game, sent
/// to each player as they enter it.
/// </summary>
public sealed partial class MagGameComponent
{
    /// <summary>The game's vehicles, none when <see cref="Plugin.Medius.Extensions.Mag.MagSettings.CreateVehicles"/> is off.</summary>
    private IReadOnlyList<VehicleRun> VehiclesOf(MagGame game) => !settings.CreateVehicles ? [] : game.VehiclesWith(data.Vehicles, CanPlace,
        why => Log.Information("{Tag} {Level}: no vehicle at {Why}", Tag, game.Level, why), TurretPlanOf());

    /// <summary>How to make the build's turrets, null if it has none. A vehicle names as many as its turret fields, the same in every class.</summary>
    private TurretPlan? TurretPlanOf() => data.NetFields.Turret is null || types.TryIdOf(NetObjectTypes.TurretClass) is null ? null
        : _turretPlan ??= new TurretPlan(types.SlotsOf(NetObjectTypes.TurretClass), VehicleClasses.Values.Min(v => v.Turrets.Count),
            name => data.Items.FindByName(name) is { } item ? (ushort)item.Id : null);
    private TurretPlan? _turretPlan;

    /// <summary>The build's NetObjectTurret and its type, to read what a gunner's client sends.</summary>
    private (int Type, TurretFields Layout)? TurretClass =>
        data.NetFields.Turret is { } layout && types.TryIdOf(NetObjectTypes.TurretClass) is { } type ? (type, layout) : null;

    /// <summary>A vehicle whose class the build registers and whose place is known (<see cref="Vehicles.ForLevel"/>).</summary>
    private bool CanPlace(VehicleData vehicle) =>
        vehicle.NetClass is { } netClass && types.TryIdOf(netClass) is not null
        && data.NetFields.Vehicle(netClass) is { } layout && (layout is { Position: not null, Rotation: not null } || vehicle.IsStationary);

    /// <summary>The build's vehicle classes by object type, to read what a driver's client sends.</summary>
    private IReadOnlyDictionary<int, VehicleFields> VehicleClasses => _vehicleClasses ??= BuildVehicleClasses();
    private IReadOnlyDictionary<int, VehicleFields>? _vehicleClasses;

    private Dictionary<int, VehicleFields> BuildVehicleClasses()
    {
        Dictionary<int, VehicleFields> classes = [];
        foreach (string netClass in data.Vehicles.Types.SelectMany(t => t.Factions.Values).SelectMany(m => m).Select(m => m.NetClass).OfType<string>().Distinct())
            if (types.TryIdOf(netClass) is { } type && data.NetFields.Vehicle(netClass) is { } layout)
                classes[type] = layout;
        return classes;
    }

    private VehicleRun? VehicleAt(MagGame game, int type, ushort index) =>
        VehiclesOf(game).FirstOrDefault(v => v.Index == index && types.TryIdOf(v.NetClass) == type);

    /// <summary>The vehicle a character is in.</summary>
    private VehicleRun? VehicleOf(MagReservation seat) =>
        VehiclesOf(seat.Game).FirstOrDefault(v => { lock (v) return v.SeatOf(seat.CharacterIndex) is not null; });

    /// <summary>
    /// Every vehicle of the game, for a player who has just entered it, in an
    /// update of its own (a vehicle the client can't make shouldn't take the
    /// objectives with it).
    /// </summary>
    private void SendVehicles(MagReservation seat) => SendVehicles(seat, VehiclesOf(seat.Game));

    /// <summary>Makes vehicles and their turrets on a client.</summary>
    private void SendVehicles(MagReservation seat, IReadOnlyList<VehicleRun> vehicles)
    {
        if (seat.Connection is not { } connection || vehicles.Count == 0)
            return;
        FieldUpdateBuilder builder = new(types);
        foreach (VehicleRun vehicle in vehicles)
        {
            VehicleFields layout = data.NetFields.Vehicle(vehicle.NetClass)!;
            VehicleSpawn spawn;
            lock (vehicle)
                spawn = new VehicleSpawn(vehicle.Model.Token, vehicle.Model.Faction, vehicle.Model.Variant, vehicle.Health, vehicle.Team, vehicle.Position, vehicle.Rotation,
                    vehicle.SpawnPoint, HolderForClients(seat.Game, vehicle.Owner), vehicle.State, [.. vehicle.Turrets.Select(t => t.Index)]);
            builder.Object(types.IdOf(vehicle.NetClass), vehicle.Index, fields => VehicleObject.WriteCreate(fields, layout, spawn));
        }
        byte[] update = BuildUpdate(seat, builder);
        Log.Information("{Tag} {Connection}: sending {Level}'s {Count} vehicles to {Account} ({List}): {Bytes}",
            Tag, connection, seat.Game.Level, vehicles.Count, seat.AccountName,
            string.Join(", ", vehicles.Select(v => $"{v.Model.TypeName}/{v.Model.Data.Zrb} #{v.Index} team {v.Team} at spawn {v.SpawnPoint}")),
            Convert.ToHexString(update));
        Reply(connection, update);
        SendTurrets(seat, connection, vehicles);
    }

    /// <summary>
    /// The vehicles' turrets, in an update of their own. The client binds a
    /// vehicle to its turrets each frame until it has them (0x5ddefc, 0x5ff810),
    /// so they can come after it [C].
    /// </summary>
    private void SendTurrets(MagReservation seat, ScertConnection connection, IReadOnlyList<VehicleRun> vehicles)
    {
        if (TurretClass is not { } turret)
            return;
        FieldUpdateBuilder builder = new(types);
        int count = 0;
        foreach (VehicleRun vehicle in vehicles)
            foreach (TurretRun run in vehicle.Turrets)
            {
                ushort @operator;
                lock (vehicle)
                    @operator = HolderForClients(seat.Game, run.Operator);
                builder.Object(turret.Type, run.Index, fields => TurretObject.WriteCreate(fields, turret.Layout, run.Items, @operator));
                count++;
            }
        if (count == 0)
            return;
        byte[] update = BuildUpdate(seat, builder);
        Log.Information("{Tag} {Connection}: sending {Count} turrets to {Account}: {Bytes}", Tag, connection, count, seat.AccountName, Convert.ToHexString(update));
        Reply(connection, update);
    }

    /// <summary>
    /// Who holds a vehicle or gun, as the clients are told it: the holder's
    /// client index, or the server's peer when a bot holds it. A bot's
    /// character index names a client that doesn't exist.
    /// <list type="bullet">
    /// <item>In a create, it froze the entering client right after "entered
    /// the game", twice on 2026-12-01 (09:07 and 09:30), each time with bots
    /// already driving and at the guns.</item>
    /// <item>As a change in play, the client took it without freezing, but
    /// once bots drove the APCs (their mobile spawn points), the deploy
    /// screen's spawn options read "Undefined" (live, 2026-12-01 23:24,
    /// screenshots) and only the squad's default point could be picked.</item>
    /// </list>
    /// A bot's vehicle and gun are the server's to simulate anyway. [Logs;
    /// that the unknown holder causes both is the [guess] this tests.]
    /// </summary>
    private static ushort HolderForClients(MagGame game, ushort holder) =>
        holder != FieldUpdateHeader.ServerPeer && game.Seats.Any(s => s.IsBot && s.CharacterIndex == holder) ? FieldUpdateHeader.ServerPeer : holder;

    /// <summary>Sends a turret update to everyone who has been sent the turrets.</summary>
    private void ToEveryoneTurret(MagGame game, int type, TurretRun turret, Action<FieldWriter> fields, string what, MagReservation? except = null)
    {
        foreach (MagReservation seat in game.Seats)
        {
            if (seat == except || seat.Connection is not { } connection || !seat.EnteredGame)
                continue;
            byte[] update = BuildUpdate(seat, new FieldUpdateBuilder(types).Object(type, turret.Index, fields));
            Log.Debug("{Tag} {Connection}: {What} for turret #{Turret}: {Bytes}", Tag, connection, what, turret.Index, Convert.ToHexString(update));
            Reply(connection, update);
        }
    }

    /// <summary>Tells everyone who now works each of a vehicle's guns, for those that changed.</summary>
    private void SendGunners(MagGame game, VehicleRun vehicle, IReadOnlyList<ushort> before)
    {
        if (TurretClass is not { } turret)
            return;
        for (int i = 0; i < vehicle.Turrets.Count; i++)
        {
            TurretRun run = vehicle.Turrets[i];
            ushort now;
            lock (vehicle)
                now = run.Operator;
            ushort shown = HolderForClients(game, now);
            if (shown != HolderForClients(game, before[i]))
                ToEveryoneTurret(game, turret.Type, run, fields => TurretObject.WriteOperator(fields, turret.Layout, shown), "gunner");
        }
    }

    /// <summary>A gunner's client says where the gun points: passed on to the others. Anyone else's is ignored.</summary>
    private void TurretMoved(MagReservation seat, ClientObjectUpdate moved)
    {
        if (TurretClass is not { } turret)
            return;
        VehicleRun? vehicle = VehiclesOf(seat.Game).FirstOrDefault(v => v.Turrets.Any(t => t.Index == moved.Index));
        if (vehicle?.Turrets.First(t => t.Index == moved.Index) is not { } run)
            return;
        lock (vehicle)
            if (run.Operator != seat.ClientIndex)
                return;
        Dictionary<int, Action<FieldWriter>> values = [];
        if (moved.TurretYaw is { } yaw)
            values[turret.Layout.Yaw] = f => f.Value(w => w.WriteBits(yaw, TurretObject.YawBits));
        if (moved.TurretPitch is { } pitch)
            values[turret.Layout.Pitch] = f => f.Value(w => w.WriteBits(pitch, TurretObject.PitchBits));
        foreach ((int field, NetInventoryItem item) in moved.Held)
            values[field] = f => f.Value(item.Write);
        foreach ((int field, byte value) in moved.Bytes)
            values[field] = f => f.U8(value);
        if (values.Count > 0)
            ToEveryoneTurret(seat.Game, turret.Type, run, fields => TurretObject.Write(fields, turret.Layout, values), "aimed", except: seat);
    }

    /// <summary>
    /// The item a gunner fires from an inventory slot, or null for someone not
    /// at a gun: their hits are their turret's weapon, not what they carry.
    /// </summary>
    private ushort? GunnerItem(MagReservation shooter, int slot)
    {
        if (VehicleOf(shooter) is not { } vehicle)
            return null;
        lock (vehicle)
            return vehicle.SeatOf(shooter.CharacterIndex) is { } seat && vehicle.TurretAt(seat) is { } turret && slot < turret.Items.Count ? turret.Items[slot] : null;
    }

    /// <summary>Sends a vehicle update to everyone who has been sent the vehicles (<see cref="SendVehicles"/>).</summary>
    private void ToEveryoneVehicle(MagGame game, VehicleRun vehicle, Action<FieldWriter> fields, string what, MagReservation? except = null)
    {
        foreach (MagReservation seat in game.Seats)
        {
            if (seat == except || seat.Connection is not { } connection || !seat.EnteredGame)
                continue;
            byte[] update = BuildUpdate(seat, new FieldUpdateBuilder(types).Object(types.IdOf(vehicle.NetClass), vehicle.Index, fields));
            Log.Debug("{Tag} {Connection}: {What} for vehicle #{Vehicle}: {Bytes}", Tag, connection, what, vehicle.Index, Convert.ToHexString(update));
            Reply(connection, update);
        }
    }

    private void SendVehicleOwner(MagGame game, VehicleRun vehicle, ushort owner) =>
        ToEveryoneVehicle(game, vehicle, fields => VehicleObject.WriteOwner(fields, data.NetFields.Vehicle(vehicle.NetClass)!, HolderForClients(game, owner)), "owner");

    /// <summary>
    /// Takes a character's seat on their behalf, if the vehicle allows it, and
    /// gives the vehicle its new owner. The state to put the character in
    /// comes back, or null with the reason logged.
    /// </summary>
    private NetCharacterState? TakeSeat(MagReservation seat, VehicleRun vehicle, int place)
    {
        string? refused;
        ushort before, after;
        ushort[] gunners;
        lock (vehicle)
        {
            before = vehicle.Owner;
            gunners = [.. vehicle.Turrets.Select(t => t.Operator)];
            refused = vehicle.Mount(seat.CharacterIndex, seat.Team, place);
            after = vehicle.Owner;
        }
        if (refused is not null)
        {
            Log.Information("{Tag}: {Account} (team {Team}) can't take seat {Seat} of {Type} #{Vehicle} (team {VehicleTeam}): {Why}",
                Tag, seat.AccountName, seat.Team, place, vehicle.Model.TypeName, vehicle.Index, vehicle.Team, refused);
            return null;
        }
        if (after != before)
            SendVehicleOwner(seat.Game, vehicle, after);
        SendGunners(seat.Game, vehicle, gunners);
        Log.Information("{Tag}: {Account} took seat {Seat} of {Type} #{Vehicle} (owner {Owner})", Tag, seat.AccountName, place, vehicle.Model.TypeName, vehicle.Index, after);
        return NetCharacterState.Mounted(data.PlayerStates.Mounted, types.IdOf(vehicle.NetClass), vehicle.Index, place);
    }

    /// <summary>
    /// NetMessageMountSeat: a player asks for a seat. On success the client
    /// is told through the character's state, as SimVehicle's mount does
    /// (2.12 0x6dea20 → 0x68dda8, marked dirty for every peer) [C]; the seat a
    /// player may not have is simply not answered, and they stay on foot.
    /// </summary>
    private void MountSeat(ScertConnection connection, NetMountSeat mount)
    {
        if (ReservationOf(connection) is not { } seat)
            return;
        if (!seat.Alive || mount.Character.Index != seat.CharacterIndex || data.PlayerStates.CantMount.Contains(seat.LastState?.State ?? data.PlayerStates.Basic))
            return;
        if (VehicleAt(seat.Game, mount.Vehicle.Type, mount.Vehicle.Index) is not { } vehicle)
        {
            Log.Warning("{Tag} {Connection}: {Account} asked for a seat in type {Type} #{Index}, which isn't in this game", Tag, connection, seat.AccountName, mount.Vehicle.Type, mount.Vehicle.Index);
            return;
        }
        if (!Mountable(seat.Game, vehicle))
        {
            Log.Information("{Tag} {Connection}: {Account} can't get into {Type} #{Vehicle}: its objective hasn't been taken", Tag, connection, seat.AccountName, vehicle.Model.TypeName, vehicle.Index);
            return;
        }
        if (TakeSeat(seat, vehicle, (int)mount.Seat) is { } state)
            ToEveryone(seat.Game, seat.CharacterIndex, fields => CharacterObject.WriteState(fields, fieldsLayout, state), "mounted");
    }

    /// <summary>
    /// Whether anyone may get in: a transport is shut until the attackers have
    /// hacked it and its forward spawn opens (its point has VehicleIsMountable
    /// off [C: data]; that the forward spawn is what opens it is a guess).
    /// Motor pools' points say off too, and their trucks drive, so the flag
    /// alone doesn't decide it.
    /// </summary>
    private static bool Mountable(MagGame game, VehicleRun vehicle) =>
        SpawnPoints.Info(game.Level, vehicle.SpawnPoint)?.TypeName != ObjectiveAwards.EscortSpawnType
        || game.SpawnPointsActive.GetValueOrDefault(vehicle.SpawnPoint);

    /// <summary>
    /// NetMessageDisMountSeat: a player gets out. The character goes back on
    /// foot beside the vehicle (<see cref="VehicleRun.DismountPosition"/>),
    /// as 0x6dd734 sets Basic and a dismount point's position [C].
    /// </summary>
    private void DisMountSeat(ScertConnection connection, NetDisMountSeat dismount)
    {
        if (ReservationOf(connection) is not { } seat || dismount.Character.Index != seat.CharacterIndex)
            return;
        if (VehicleAt(seat.Game, dismount.Vehicle.Type, dismount.Vehicle.Index) is not { } vehicle || LeaveVehicle(seat, vehicle, dismount.DismountPoint) is not { } at)
            return;
        Log.Information("{Tag}: {Account} left {Type} #{Vehicle} at {Position} (dismount point 0x{Point:X})", Tag, seat.AccountName, vehicle.Model.TypeName, vehicle.Index, at, dismount.DismountPoint);
        PutOnFoot(seat, at);
    }

    /// <summary>Back on foot at a place: what ends Mounted on the client, asked for or not (0x6dd734 sets Basic and the position) [C].</summary>
    private void PutOnFoot(MagReservation seat, SpawnPosition at)
    {
        seat.Position = at.ToVector();
        NetCharacterState basic = NetCharacterState.Of(data.PlayerStates.Basic);
        ToEveryone(seat.Game, seat.CharacterIndex, fields => CharacterObject.Write(fields, fieldsLayout, new Dictionary<int, Action<FieldWriter>>
        {
            [fieldsLayout.State] = f => f.Value(basic.Write),
            [fieldsLayout.Position] = f => f.Value(at.Write),
        }), "dismounted");
    }

    /// <summary>
    /// How long after being put out of a seat a dying character dies. The
    /// client applies a character's state once a frame, so Basic and Dying
    /// sent together would leave only Dying, which doesn't end Mounted [guess:
    /// the length; it needs to span a frame at the clients' lowest rate].
    /// </summary>
    private const uint EjectDelayMs = 500;

    private readonly DeferredActions _later = new();

    /// <summary>
    /// Takes a dying character out of their seat first; true if they had one,
    /// and <paramref name="then"/> runs a moment later. A client leaves Mounted
    /// for Dying by itself only if it entered through the vehicle's prompt
    /// (Mounted_State's update, 0x57e0c4, wants character +0x590). Spawned
    /// into a bunker it never set that, and it stayed seated, dead, with no
    /// way to the spawn menu (live, 2026-11-06). Zipper's server dismounts
    /// everyone the same way (0x6de220 → 0x6dd734) [C].
    /// </summary>
    private bool EjectDying(MagReservation seat, Action then)
    {
        if (VehicleOf(seat) is not { } vehicle || LeaveVehicle(seat, vehicle) is not { } at)
            return false;
        PutOnFoot(seat, at);
        _later.Add(server.Now + EjectDelayMs, then);
        return true;
    }

    /// <summary>Takes a character out of a vehicle and hands it on; where they stand, or null if they weren't in it.</summary>
    private SpawnPosition? LeaveVehicle(MagReservation seat, VehicleRun vehicle, uint dismountPoint = uint.MaxValue)
    {
        SpawnPosition at;
        ushort before, after;
        ushort[] gunners;
        lock (vehicle)
        {
            before = vehicle.Owner;
            gunners = [.. vehicle.Turrets.Select(t => t.Operator)];
            if (!vehicle.Leave(seat.CharacterIndex))
                return null;
            after = vehicle.Owner;
            at = vehicle.DismountPosition(dismountPoint);
        }
        if (after != before)
            SendVehicleOwner(seat.Game, vehicle, after);
        SendGunners(seat.Game, vehicle, gunners);
        return at;
    }

    /// <summary>A character who is down, dead or gone gives up their seat (0x6de0ec from the state changes, 0x68abe8, 0x68dc64) [C].</summary>
    private void LeaveVehicle(MagReservation seat)
    {
        if (VehicleOf(seat) is { } vehicle)
            LeaveVehicle(seat, vehicle);
    }

    /// <summary>The vehicle a net object belongs to: itself, or for a turret the vehicle it is on.</summary>
    private VehicleRun? VehicleHit(MagGame game, int type, ushort index) =>
        TurretClass is { } turret && turret.Type == type
            ? VehiclesOf(game).FirstOrDefault(v => v.Turrets.Any(t => t.Index == index))
            : VehicleAt(game, type, index);

    /// <summary>
    /// Damages a vehicle: <paramref name="damage"/> is the ammo's vehicle
    /// damage, less its armour (<see cref="VehicleArmor.Reduce"/>) and
    /// friendly fire. At 0 it is destroyed: everyone aboard dies and the
    /// client tears it down. It comes back at its spawn point at its team's
    /// next wave [guess: field 6 of the game state is a vehicle wave], unless
    /// the objective on its point is down (a bunker's C4): then it comes back
    /// when that is repaired (<see cref="RunVehicleRespawns"/>,
    /// <see cref="RestoreVehicles"/>). Until 2026-12-03 a bunker shot out by
    /// rockets or an APC's gun never came back, its objective never having gone
    /// down, and its spawn stayed shut: on Unalaska 11 of the defenders' 16
    /// were gone in the first two minutes and the defence spawned 250 m back
    /// for the rest of the match. The wiki has weapons destroy a bunker's
    /// turret, never the bunker (Bunker (Structure)).
    /// </summary>
    private void HurtVehicle(MagGame game, VehicleRun vehicle, MagReservation attacker, float damage, string what, bool fromObjective = false)
    {
        VehicleFields layout = data.NetFields.Vehicle(vehicle.NetClass)!;
        float through = (data.Vehicles.ArmorOf(vehicle.Model.Data)?.Reduce(damage) ?? damage) * (attacker.Team == vehicle.Team ? game.LevelData.FriendlyFireDamageMultiplier : 1);
        if (through <= 0)
        {
            Log.Debug("{Tag}: {What} from {Attacker} on {Type} #{Vehicle}: 0 of {Base:0.#} damage", Tag, what, attacker.AccountName,
                vehicle.Model.TypeName, vehicle.Index, damage);
            return;
        }
        bool turretOnly = vehicle.Model.Data.IsStationary && !fromObjective;
        bool destroyed;
        float health;
        IReadOnlyList<ushort> aboard;
        lock (vehicle)
        {
            if (vehicle.Destroyed || (turretOnly && vehicle.TurretDestroyed))
                return;
            if (turretOnly)
            {
                destroyed = vehicle.HurtTurret(through);
                health = vehicle.Health;
                aboard = vehicle.GunnerOccupants;
            }
            else
            {
                destroyed = vehicle.Hurt(through);
                health = vehicle.Health;
                aboard = vehicle.Occupants;
                if (destroyed)
                    vehicle.RespawnAt = game.NextWave(vehicle.Team);
            }
        }
        Log.Information("{Tag}: {What} from {Attacker} on {Type} #{Vehicle}: {Damage:0.#} of {Base:0.#} damage; {Health:0.#} left", Tag, what, attacker.AccountName,
            vehicle.Model.TypeName, vehicle.Index, through, damage, health);
        BotsOf(game)?.OnVehicleHurt(vehicle, attacker, through); // a bot gunner weighs getting off (BotBrain World.Guns.cs)
        ToEveryoneVehicle(game, vehicle, fields => VehicleObject.WriteDamage(fields, layout, health, destroyed && !turretOnly ? VehicleObject.Dead : null), "damaged");
        if (!destroyed)
            return;
        if (turretOnly)
        {
            Log.Information("{Tag}: {Type} #{Vehicle} turret destroyed by {Attacker}, with {Count} on the gun", Tag, vehicle.Model.TypeName, vehicle.Index, attacker.AccountName, aboard.Count);
            foreach (MagReservation occupant in game.Seats.Where(s => aboard.Contains(s.CharacterIndex) && s.Alive))
            {
                Credit(occupant, attacker);
                Die(occupant, attacker, $"died on {vehicle.Model.TypeName} #{vehicle.Index}'s turret");
            }
            return;
        }
        Log.Information("{Tag}: {Type} #{Vehicle} destroyed by {Attacker}, with {Count} aboard", Tag, vehicle.Model.TypeName, vehicle.Index, attacker.AccountName, aboard.Count);
        if (SpawnsInto(game.Level, vehicle))
            game.SetSpawnPointActive(vehicle.SpawnPoint, false);
        LoseTransport(game, vehicle);
        foreach (MagReservation occupant in game.Seats.Where(s => aboard.Contains(s.CharacterIndex) && s.Alive))
        {
            Credit(occupant, attacker);
            Die(occupant, attacker, $"died in {vehicle.Model.TypeName} #{vehicle.Index}");
        }
    }

    /// <summary>
    /// A transport's destruction undoes its hack: a vehicle of a
    /// SpawnPointEscortVehicle point flips its objective back (2.12 0x69d0b4:
    /// 0x6d86fc tests the point's type, 0x6a597c sets the objective), so the
    /// defenders have it again when it comes back [C].
    /// </summary>
    private void LoseTransport(MagGame game, VehicleRun vehicle)
    {
        if (SpawnPoints.Info(game.Level, vehicle.SpawnPoint)?.TypeName != ObjectiveAwards.EscortSpawnType)
            return;
        foreach (ObjectiveRun run in game.ObjectivesWith(objectiveStates).Where(o => o.Info.ForwardSpawnPoint == vehicle.SpawnPoint))
        {
            bool changed;
            lock (run)
                changed = run.State == objectiveStates.Completed && run.ForceState(objectiveStates.Deactivated, server.Now, objectiveStates);
            if (changed)
                Changed(game, run, $"{vehicle.Model.TypeName} #{vehicle.Index} destroyed");
        }
    }

    /// <summary>
    /// An Arrival waiting for this vehicle completes when it comes within
    /// the objective's trigger volume (SimObjectiveArrival's slot 0xf0, 2.12
    /// 0x6b14d8: the vehicle must be of its VehicleSpawnPoint) [C]. The server
    /// has only the driver's reported position to go on.
    /// </summary>
    private void CheckArrival(MagGame game, VehicleRun vehicle, MagReservation driver, SpawnPosition at)
    {
        foreach (ObjectiveRun run in game.ObjectivesWith(objectiveStates))
        {
            if (run.Info.VehicleSpawnPoint != vehicle.SpawnPoint || run.Info.ArrivalRadius is not { } radius || run.Info.Position is not { Length: >= 3 } place)
                continue;
            if (Vector2.Distance(new Vector2(at.X, at.Z), new Vector2(place[0], place[2])) > radius)
                continue;
            bool arrived;
            lock (run)
                arrived = run.Arrive(objectiveStates, driver.CharacterIndex, server.Now);
            if (arrived)
                Changed(game, run, driver.AccountName);
        }
    }

    /// <summary>
    /// Destroyed vehicles whose time has come go back to their spawn points,
    /// unless the objective on the point is down: that takes a repair
    /// (<see cref="RestoreVehicles"/>). The wiki has an APC back at its start
    /// 20 s after it is destroyed (Forward Spawn Point), the length of a wave.
    /// </summary>
    private void RunVehicleRespawns(MagGame game)
    {
        foreach (VehicleRun vehicle in VehiclesOf(game))
        {
            lock (vehicle)
                if (vehicle.RespawnAt is not { } at || unchecked((int)(server.Now - at)) < 0)
                    continue;
            if (game.ObjectivesWith(objectiveStates).Any(o => o.Info.ForwardSpawnPoint == vehicle.SpawnPoint && objectiveStates.IsDown(o.State)
                    && SpawnPoints.Info(game.Level, vehicle.SpawnPoint)?.Active == true))
                continue;
            RespawnVehicle(game, vehicle);
        }
    }

    /// <summary>
    /// How long a vehicle stays gone on the clients before it is made again,
    /// so that they apply the two as separate changes [guess: the length, as
    /// <see cref="EjectDelayMs"/>].
    /// </summary>
    private const uint RemakeDelayMs = 500;

    /// <summary>
    /// Sends a destroyed vehicle back to its spawn point. Fields can't do it:
    /// a client's ground vehicle reaches its living state 2 only as the entity
    /// is made (slot 0x2c, 0x612e34), no update sets it, and it is put back in
    /// the world only from 2 (0x605bec). Sent a state and health alone, a
    /// client left the vehicle gone or, for a bunker, not enterable (live,
    /// 2026-11-06). So the client's copy is taken away and made afresh, as a
    /// player joining would get it. How Zipper's server gets a client there
    /// wasn't found; its own side reuses the SimVehicle (states 4, 6, 1, 2:
    /// 0x69d0b4 → 0x6cb480, 0x6cbc68) [C].
    /// </summary>
    private void RespawnVehicle(MagGame game, VehicleRun vehicle)
    {
        lock (vehicle)
        {
            if (vehicle.Returning)
                return;
            vehicle.Returning = true;
            vehicle.RespawnAt = null;
        }
        ToEveryoneVehicle(game, vehicle, fields => VehicleObject.WriteActive(fields, data.NetFields.Vehicle(vehicle.NetClass)!, false), "taken away");
        if (TurretClass is { } turret)
            foreach (TurretRun run in vehicle.Turrets)
                ToEveryoneTurret(game, turret.Type, run, fields => TurretObject.WriteActive(fields, turret.Layout, false), "taken away");
        _later.Add(server.Now + RemakeDelayMs, () => RemakeVehicle(game, vehicle));
    }

    /// <summary>Makes a vehicle again for everyone, whole at its spawn point (<see cref="RespawnVehicle"/>), and opens its point again.</summary>
    private void RemakeVehicle(MagGame game, VehicleRun vehicle)
    {
        lock (vehicle)
            vehicle.Respawn();
        Log.Information("{Tag}: {Type} #{Vehicle} is back at spawn point {Point}", Tag, vehicle.Model.TypeName, vehicle.Index, vehicle.SpawnPoint);
        foreach (MagReservation seat in game.Seats.Where(s => s.EnteredGame))
            SendVehicles(seat, [vehicle]);
        if (SpawnsInto(game.Level, vehicle))
            game.SetSpawnPointActive(vehicle.SpawnPoint, true);
    }

    /// <summary>What a rocket can hit: anyone alive and on foot but the firer, and any vehicle but the one they're in. Whoever is aboard is the vehicle's to protect.</summary>
    private IEnumerable<RocketTarget> RocketTargets(MagGame game, MagReservation firer)
    {
        VehicleRun? own = VehicleOf(firer);
        foreach (MagReservation seat in game.Seats)
            if (seat != firer && seat.Alive && seat.Position is { } position && VehicleOf(seat) is null)
                yield return new RocketTarget(position, Grenades.CharacterHitRadius);
        foreach (VehicleRun vehicle in VehiclesOf(game))
            if (vehicle != own && !vehicle.Destroyed)
                yield return new RocketTarget(vehicle.Position.ToVector(), vehicle.HitRadius);
    }

    /// <summary>The lowest a rocket flies (<see cref="Grenades.RocketFloor"/>): the server has no terrain, so this stands in for the ground.</summary>
    private float RocketFloor(MagGame game, MagReservation firer) => Grenades.RocketFloor(firer.Position?.Y, RocketTargets(game, firer));

    /// <summary>An ammo's blast. Grenades and rockets end here, and targets' own explosions take the same path (<see cref="Blast"/>).</summary>
    private void Explode(MagGame game, Vector3 at, ProjectileAmmo ammo, MagReservation thrower)
    {
        BotsOf(game)?.OnExplosion(at, ammo, thrower); // the brain hears every blast, flash and cloud (WO-v2-equipment)
        ExplodeDamage(game, at, ammo, thrower);
    }

    private void ExplodeDamage(MagGame game, Vector3 at, ProjectileAmmo ammo, MagReservation thrower) =>
        Blast(game, at, distance => Grenades.Damage(ammo, distance), distance => Grenades.VehicleDamage(ammo, distance), ammo.Id, thrower,
            new KillCause(data.Items.CategoryOfAmmo(ammo.Id)));

    /// <summary>
    /// A blast at a point: every character on foot in range, and every
    /// vehicle by the distance from its hull. Whoever is aboard is hurt only
    /// by the vehicle going up [guess]; their own position is stale anyway.
    /// </summary>
    private void Blast(MagGame game, Vector3 at, Func<float, float> toCharacter, Func<float, float> toVehicle, string what, MagReservation by,
        KillCause? cause = null, bool fromObjective = false)
    {
        foreach (MagReservation seat in game.Seats)
        {
            if (!seat.Alive || seat.Position is not { } position || (seat.Connection is null && !seat.IsBot) || VehicleOf(seat) is not null)
                continue;
            ScertConnection? connection = seat.Connection;
            float distance = Vector3.Distance(position, at);
            float damage = toCharacter(distance) * (1 + seat.Modifier("kCharModExplosiveDamageTaken")) * FriendlyFire(by, seat);
            if (damage > 0)
            {
                Log.Information("{Tag}: {What} from {Thrower} exploded at {At}, {Distance:0.0} m from {Account}: {Damage:0.#} damage",
                    Tag, what, by.AccountName, at, distance, seat.AccountName, damage);
                Hurt(connection, seat, damage, by, cause);
            }
        }
        foreach (VehicleRun vehicle in VehiclesOf(game))
        {
            float distance;
            lock (vehicle)
            {
                if (vehicle.Destroyed)
                    continue;
                distance = MathF.Max(0, Vector3.Distance(vehicle.Position.ToVector(), at) - vehicle.HitRadius);
            }
            float damage = toVehicle(distance);
            if (damage > 0)
                HurtVehicle(game, vehicle, by, damage, what, fromObjective);
        }
    }

    /// <summary>Flies every rocket on to now and sets off those that have arrived.</summary>
    private void RunRockets(MagGame game)
    {
        foreach (PendingRocket rocket in game.Rockets)
        {
            float flown = unchecked(server.Now - rocket.FiredAt) / 1000f;
            if (rocket.Fly(flown, RocketTargets(game, rocket.Thrower)) is not { } at)
                continue;
            game.Land(rocket);
            EndProjectile(game, rocket.Replica, at);
            Log.Information("{Tag}: {Ammo} from {Thrower} went off at {At}, {Distance:0.0} m from where it was fired", Tag, rocket.Ammo.Id, rocket.Thrower.AccountName, at, Vector3.Distance(at, rocket.From));
            Explode(game, at, rocket.Ammo, rocket.Thrower);
        }
    }

    /// <summary>
    /// A vehicle's owner says where it is: kept, for those who enter the game
    /// later, and passed on to the others. Anyone else's is ignored.
    /// </summary>
    private void VehicleMoved(MagReservation seat, ClientObjectUpdate moved)
    {
        if (VehicleAt(seat.Game, moved.Type, moved.Index) is not { } vehicle)
            return;
        VehicleFields layout = data.NetFields.Vehicle(vehicle.NetClass)!;
        Dictionary<int, Action<FieldWriter>> values = [];
        lock (vehicle)
        {
            if (vehicle.Owner != seat.ClientIndex)
                return;
            if (moved.Position is { } position)
                vehicle.MovedTo(position, server.Now);
            if (moved.Rotation is { } rotation)
                vehicle.Rotation = rotation;
        }
        if (moved.Position is { } p && layout.Position is { } positionField)
            values[positionField] = f => f.Value(p.Write);
        if (moved.Rotation is { } r && layout.Rotation is { } rotationField)
            values[rotationField] = f => f.Value(w => VehicleObject.WriteRotation(w, r));
        if (moved.Throttle is { } t && layout.Throttle is { } throttleField)
            values[throttleField] = f => f.Value(w => VehicleObject.WriteThrottle(w, t));
        foreach ((int field, bool flag) in moved.Flags)
            values[field] = f => f.Bool(flag);
        if (values.Count > 0)
            ToEveryoneVehicle(seat.Game, vehicle, fields => VehicleObject.Write(fields, layout, values), "moved", except: seat);
        if (moved.Position is { } now)
            CheckArrival(seat.Game, vehicle, seat, now);
    }

    /// <summary>
    /// A seat for a player spawning at a point: the last free one of the
    /// point's spawning vehicle, if it has room (SimCharacter's respawn,
    /// 2.12 0x68df68: 0x6de494 picks the seat, 0x6dea20 mounts, and Basic if
    /// that fails) [C]. Taken on the server at once; the clients are told by
    /// <see cref="MountAfterSpawn"/>. Null to spawn on foot.
    /// </summary>
    private (NetCharacterState Mounted, VehicleRun Vehicle, int Seat)? SpawnInVehicle(MagReservation seat, ushort point)
    {
        if (VehiclesOf(seat.Game).FirstOrDefault(v => v.SpawnPoint == point && SpawnsInto(seat.Game.Level, v)) is not { } vehicle)
            return null;
        int? place;
        lock (vehicle)
            place = vehicle.LastFreeSeat();
        return place is { } free && TakeSeat(seat, vehicle, free) is { } mounted ? (mounted, vehicle, free) : null;
    }

    /// <summary>The spawn point type of an APC that players spawn into wherever it has been driven.</summary>
    internal const string ApcSpawnType = "SpawnPointAPC";

    /// <summary>
    /// Whether a player who picks this vehicle's spawn point spawns in it: a
    /// bunker (its properties' IsSpawningVehicle [data]), or a vehicle parked
    /// on a SpawnPointAPC point. Every APC's properties say false, but MAG's
    /// APCs were mobile spawns [owner, 2026-11-30; the point type's name],
    /// and players spawning at the point were left standing inside the parked
    /// hull, on foot (live, 2026-11-30). That a point of this type seats the
    /// player in its APC is the [guess] that the client agrees with.
    /// </summary>
    internal static bool SpawnsInto(string level, VehicleRun vehicle) =>
        vehicle.Model.Data.IsSpawningVehicle == true || SpawnPoints.Info(level, vehicle.SpawnPoint)?.TypeName == ApcSpawnType;

    /// <summary>
    /// How long after the respawn the spawned-in player's seat goes out, ms
    /// [guess: the client applies one state a frame, as with <see cref="EjectDelayMs"/>].
    /// </summary>
    private const uint SpawnMountDelayMs = 400;

    /// <summary>
    /// Tells everyone a player who spawned at a vehicle is in its seat, as a
    /// state change of its own after the respawn: the mount the server makes
    /// for a seat asked for at the prompt (<see cref="MountSeat"/>). A client
    /// seats a character only on that change. Sent inside the respawn, the
    /// Mounted state left the character standing inside the hull, not seated
    /// in it (live, 2026-11-30): Mounted_State never gets its seat (character
    /// +0x590, journal 2026-11-06). Skipped if the player has since died or
    /// left the seat.
    /// </summary>
    private void MountAfterSpawn(MagReservation seat, VehicleRun vehicle, int place, NetCharacterState mounted, int spawnCount)
    {
        _later.Add(server.Now + SpawnMountDelayMs, () =>
        {
            if (!seat.Alive || seat.Incapacitated || seat.SpawnCount != spawnCount)
                return;
            lock (vehicle)
                if (vehicle.SeatOf(seat.CharacterIndex) != place)
                    return;
            ToEveryone(seat.Game, seat.CharacterIndex, fields => CharacterObject.WriteState(fields, fieldsLayout, mounted), "mounted at spawn");
        });
    }

    // ---- bots at guns and in seats (BotGame, BotTurret; BotBrain's turret and ride modes) ----

    /// <summary>The game's vehicles, for the bots' body.</summary>
    internal IReadOnlyList<VehicleRun> BotVehicles(MagGame game) => VehiclesOf(game);

    /// <summary>The vehicle and seat a bot sits in, or null.</summary>
    internal (VehicleRun Vehicle, int Seat)? BotSeatOf(MagReservation seat)
    {
        if (VehicleOf(seat) is not { } vehicle)
            return null;
        lock (vehicle)
            return vehicle.SeatOf(seat.CharacterIndex) is { } place ? (vehicle, place) : null;
    }

    /// <summary>
    /// A bot takes a seat, as a person's NetMessageMountSeat would (<see cref="MountSeat"/>):
    /// the same rules, the same Mounted state to everyone. False when refused.
    /// </summary>
    internal bool BotMount(MagReservation seat, VehicleRun vehicle, int place)
    {
        if (!seat.Alive || seat.Incapacitated || !Mountable(seat.Game, vehicle))
            return false;
        if (TakeSeat(seat, vehicle, place) is not { } state)
            return false;
        ToEveryone(seat.Game, seat.CharacterIndex, fields => CharacterObject.WriteState(fields, fieldsLayout, state), "bot mounted");
        return true;
    }

    /// <summary>A bot gets out, as a person's NetMessageDisMountSeat (<see cref="DisMountSeat"/>); where it stands, or null if it sat nowhere.</summary>
    internal SpawnPosition? BotDismount(MagReservation seat)
    {
        // Out by any of its dismount points, as a person picks a side (a bunker lists six); one exit for all bunched them [guess: evenly].
        if (VehicleOf(seat) is not { } vehicle)
            return null;
        uint point = vehicle.Model.Data.DismountPoints is { Count: > 1 } points ? (uint)Random.Shared.Next(points.Count) : uint.MaxValue;
        if (LeaveVehicle(seat, vehicle, point) is not { } at)
            return null;
        Log.Information("{Tag}: bot {Account} left {Type} #{Vehicle} at {Position}", Tag, seat.AccountName, vehicle.Model.TypeName, vehicle.Index, at);
        PutOnFoot(seat, at);
        return at;
    }

    /// <summary>The build's turret fields, null without the class.</summary>
    internal TurretFields? BotTurretLayout => TurretClass?.Layout;

    /// <summary>Where a bot's gun points, and its rounds, to everyone, as a gunner's client reports its turret (<see cref="TurretMoved"/>).</summary>
    internal void BotAimTurret(MagGame game, TurretRun run, IReadOnlyDictionary<int, Action<FieldWriter>> values)
    {
        if (TurretClass is { } turret && values.Count > 0)
            ToEveryoneTurret(game, turret.Type, run, fields => TurretObject.Write(fields, turret.Layout, values), "bot aimed");
    }

    // ---- bots at the wheel (BotDrive, BotGame.Drive.cs; BotBrain's drive mode) ----

    /// <summary>Where a bot-driven vehicle now is, kept as a driver's report is (<see cref="VehicleMoved"/>); the clients hear at <see cref="BotReplicateVehicle"/>.</summary>
    internal void BotMoveVehicle(VehicleRun vehicle, SpawnPosition at, Quaternion rotation)
    {
        lock (vehicle)
        {
            vehicle.MovedTo(at, server.Now);
            vehicle.Rotation = rotation;
        }
    }

    /// <summary>
    /// A bot-driven vehicle's position, rotation and throttle to everyone, as
    /// <see cref="VehicleMoved"/> passes on a driver's client's (fields 16, 17
    /// and the throttle; the owner is the bot, set by its mount). An
    /// Acquisition transport arriving counts as for a person.
    /// </summary>
    internal void BotReplicateVehicle(MagGame game, VehicleRun vehicle, SpawnPosition at, Quaternion rotation, float throttle)
    {
        VehicleFields layout = data.NetFields.Vehicle(vehicle.NetClass)!;
        Dictionary<int, Action<FieldWriter>> values = [];
        if (layout.Position is { } positionField)
            values[positionField] = f => f.Value(at.Write);
        if (layout.Rotation is { } rotationField)
            values[rotationField] = f => f.Value(w => VehicleObject.WriteRotation(w, rotation));
        // The throttle as the client packs it: sign, 1-bit whole, 8-bit fraction (VehicleObject.ThrottleBits), the same
        // layout as the rotation's floats; decoded people's throttles came out within ±1 (JOURNAL 2026-11-05).
        if (layout.Throttle is { } throttleField)
            values[throttleField] = f => f.Value(w => BotTurret.WriteSigned(w, throttle, 1, 8));
        if (values.Count > 0)
            ToEveryoneVehicle(game, vehicle, fields => VehicleObject.Write(fields, layout, values), "bot driven");
        MagReservation? driver;
        lock (vehicle)
            driver = game.Seats.FirstOrDefault(s => s.CharacterIndex == vehicle.Owner && s.IsBot);
        if (driver is not null)
            CheckArrival(game, vehicle, driver, at);
    }

    /// <summary>A bot's vehicle hits someone on foot: the same damage as a person's run-over (<see cref="VehicleStruck"/>), credited to the bot.</summary>
    internal void BotRunOver(MagReservation driver, VehicleRun vehicle, MagReservation victim, float speed)
    {
        if (!driver.Alive || !victim.Alive || victim == driver || VehicleOf(victim) is not null)
            return;
        RunOver(driver, vehicle, victim, speed, "bot");
    }

    // ---- running people over (NetMessageVehicle) ----

    /// <summary>VehicleCollisionDamageMinVelocity, server.zpr 2.12 [data]: slower than this, m/s, a vehicle hurts no one (1.00 has 5).</summary>
    internal const float CollisionMinSpeed = 7f;

    /// <summary>VehicleCollisionDamageFactor, server.zpr [data].</summary>
    internal const float CollisionDamageFactor = 35f;

    /// <summary>fMaxVehicleImpactTeamDamage, character_gameplay.zpr [data]: "cap any hit and run vehicle damage on teammates to this value".</summary>
    internal const float CollisionTeamCap = 50f;

    /// <summary>
    /// What a vehicle at <paramref name="speed"/> (m/s) does to a character it
    /// hits [guess at how MAG combines its numbers]: the factor times the
    /// speed over the threshold. The driver's Cow Catcher skill lowers the
    /// threshold by its kCharModVehicleMinDamageCausingVel (read as m/s) and
    /// adds its kCharModVehicleImpactDamage share; the victim's
    /// kCharModImpactDamageTaken takes some off; a teammate gets the rules'
    /// friendly-fire share, at most <see cref="CollisionTeamCap"/>.
    /// </summary>
    internal static float CollisionDamage(float speed, float minSpeedMod, float damageMod, float takenMod, bool teammate, float friendlyShare)
    {
        float over = speed - MathF.Max(0f, CollisionMinSpeed + minSpeedMod);
        if (over <= 0)
            return 0;
        float damage = CollisionDamageFactor * over * (1 + damageMod) * MathF.Max(0f, 1 + takenMod);
        return teammate ? MathF.Min(damage * friendlyShare, CollisionTeamCap) : damage;
    }

    /// <summary>
    /// NetMessageVehicle (2.12 0x21F: u8 kind, u32 vehicle handle, u32
    /// character handle), from a driver's client. Kind 1 is its vehicle
    /// hitting a character; kind 2 the same with the character prone or not
    /// pushed aside (sender 0x5fca98, which also holds off repeats per
    /// character); the in-client server's handler (0x664450) gives kinds 1
    /// and 2 to the vehicle [C]. Kind 0 comes from the vehicle's own wheel
    /// check (0x607d90) and is only logged. The server stands in for the
    /// host, so it does the damage, to bots and people alike, credited to
    /// the driver.
    /// </summary>
    private void VehicleStruck(ScertConnection connection, byte kind, uint vehicleHandle, uint characterHandle, byte[] raw)
    {
        if (ReservationOf(connection) is not { } driver)
            return;
        if (kind is not (1 or 2) || characterHandle >> 24 != (uint)types.Character
            || VehicleAt(driver.Game, (int)(vehicleHandle >> 24), (ushort)vehicleHandle) is not { } vehicle)
        {
            Log.Debug("{Tag} {Connection}: vehicle message {Bytes} not a hit on a character; ignored", Tag, connection, Convert.ToHexString(raw));
            return;
        }
        float speed;
        lock (vehicle)
        {
            if (vehicle.Owner != driver.ClientIndex)
                return;
            speed = vehicle.Speed;
        }
        ushort index = (ushort)characterHandle;
        if (driver.Game.Seats.FirstOrDefault(s => s.CharacterIndex == index && s.CharacterCreated) is not { Alive: true } victim
            || victim == driver || VehicleOf(victim) is not null)
            return;
        RunOver(driver, vehicle, victim, speed, $"{connection} kind {kind}");
    }

    /// <summary>The run-over itself, a person's or a bot's: <see cref="CollisionDamage"/> with both sides' skills, credited to the driver.</summary>
    private void RunOver(MagReservation driver, VehicleRun vehicle, MagReservation victim, float speed, string how)
    {
        bool teammate = victim.Team == driver.Team;
        float damage = CollisionDamage(speed, driver.Modifier("kCharModVehicleMinDamageCausingVel"), driver.Modifier("kCharModVehicleImpactDamage"),
            victim.Modifier("kCharModImpactDamageTaken"), teammate, driver.Game.LevelData.FriendlyFireDamageMultiplier);
        Log.Information("{Tag} {How}: {Driver}'s {Type} #{Vehicle} hit {Victim}{Teammate} at {Speed:0.0} m/s: {Damage:0.#} damage",
            Tag, how, driver.AccountName, vehicle.Model.TypeName, vehicle.Index, victim.AccountName, teammate ? " (teammate)" : "", speed, damage);
        if (damage > 0)
            Hurt(victim.Connection, victim, damage, driver, new KillCause(null));
    }
}
