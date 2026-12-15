using System.Numerics;
using System.Text.Json.Serialization;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// One build's vehicle types (vehicles.zpr and vehicle/*.zpr, by
/// tools/re/vehicles.py into <c>Data/&lt;build&gt;/mag-vehicles.json</c>):
/// per type, one model per PMC. Patch 2.12 changed them (a truck has 200
/// hit points, not 400; an APC 200 and 16 seats), so each build has its own.
/// </summary>
public sealed class VehicleTable
{
    [JsonPropertyName("types")]
    public List<VehicleType> Types { get; init; } = [];

    /// <summary>vehicle_damagemodel.lua's ArmorTypeInfoList.</summary>
    [JsonPropertyName("armorTypes")]
    public List<VehicleArmor> ArmorTypes { get; init; } = [];

    /// <summary>A model's armour: its ArmorType counts from 1 into the list, by the list's comments (1 trucks, 2 bunkers, 5 APCs) [data].</summary>
    public VehicleArmor? ArmorOf(VehicleData vehicle) =>
        vehicle.ArmorType is { } type && type >= 1 && type <= ArmorTypes.Count ? ArmorTypes[type - 1] : null;

    /// <summary>
    /// The model <paramref name="faction"/> fields for a type, by the name a
    /// spawn point gives; null for VehicleType_NONE, an unknown type, or a
    /// PMC without one. The client matches types by token, the CRC32 of the
    /// lowercased name (vehicles.py, clv.py) [C], so names match ignoring case
    /// ("ESCORT" at a spawn point is vehicles.zpr's "Escort").
    /// </summary>
    public VehicleModel? Find(string? typeName, int faction)
    {
        if (string.IsNullOrEmpty(typeName))
            return null;
        if (Types.FirstOrDefault(t => string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase)) is not { } type
            || !type.Factions.TryGetValue(faction.ToString(), out List<VehicleData>? models) || models.Count == 0)
            return null;
        // The first entry is the one in use (vehicles.py); the client's lookup
        // takes a variant, which Zipper's spawn point passes as 0 (2.12 0x6cbb44) [C].
        return new VehicleModel(type.Name, type.Token, faction, 0, models[0]);
    }
}

public sealed class VehicleType
{
    [JsonPropertyName("type")]
    public string Name { get; init; } = "";

    /// <summary>"#xxxxxxxx", the type name's token.</summary>
    [JsonPropertyName("token")]
    public string TokenText { get; init; } = "";

    [JsonIgnore]
    public uint Token => Convert.ToUInt32(TokenText.TrimStart('#'), 16);

    /// <summary>By FactionType value (0 Valor, 1 Raven, 2 SVER), the models in file order.</summary>
    [JsonPropertyName("factions")]
    public Dictionary<string, List<VehicleData>> Factions { get; init; } = [];
}

/// <summary>One PMC's model of a vehicle type, as vehicles.py writes it (the gameplay subset).</summary>
public sealed class VehicleData
{
    [JsonPropertyName("zrb")] public string? Zrb { get; init; }
    [JsonPropertyName("class")] public string? Class { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    /// <summary>The properties file's kind: GroundVehicleProperties, HeloVehicleProperties, FixedWingVehicleProperties or DefensiveEmplacementProperties.</summary>
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    [JsonPropertyName("placementYOffset")] public float? PlacementYOffset { get; init; }
    [JsonPropertyName("maxOccupancy")] public int? MaxOccupancy { get; init; }
    /// <summary>IsSpawningVehicle: a player who spawns at its spawn point is put in a seat (2.12 0x68df68) [C].</summary>
    [JsonPropertyName("isSpawningVehicle")] public bool? IsSpawningVehicle { get; init; }
    [JsonPropertyName("seats")] public List<VehicleSeatData>? SeatList { get; init; }
    /// <summary>TurretProps, which a turret seat's <see cref="VehicleSeatData.TurretIndex"/> indexes.</summary>
    [JsonPropertyName("turrets")] public List<VehicleTurretData>? Turrets { get; init; }
    /// <summary>DisMountPoints' offsets from the vehicle, in its own frame. Only bunkers list any in the scripts.</summary>
    [JsonPropertyName("dismountPoints")] public List<float[]>? DismountPoints { get; init; }
    [JsonPropertyName("damage")] public Dictionary<string, System.Text.Json.JsonElement>? Damage { get; init; }

    /// <summary>DamageProperties.MaxHitpoints (null for the aircraft, which have none).</summary>
    [JsonIgnore]
    public float? MaxHitpoints => Damage is not null && Damage.TryGetValue("MaxHitpoints", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetSingle() : null;

    /// <summary>The seats in order, one entry per seat: a list entry's SeatCount repeats it, as the client's seat list does [guess: the order].</summary>
    [JsonIgnore]
    public IReadOnlyList<VehicleSeatData> Seats => _seats ??= [.. (SeatList ?? []).SelectMany(s => Enumerable.Repeat(s, s.SeatCount ?? 1))];
    private IReadOnlyList<VehicleSeatData>? _seats;

    /// <summary>
    /// A vehicle that never moves: it has no position field and places itself
    /// at its spawn point (<see cref="VehicleFields.SpawnPoint"/>). A
    /// helicopter also lacks the field but flies, so it isn't one.
    /// </summary>
    [JsonIgnore]
    public bool IsStationary => Class == "VehicleClass_DefensiveEmplacement";

    /// <summary>DamageProperties.ArmorType (<see cref="VehicleTable.ArmorOf"/>).</summary>
    [JsonIgnore]
    public int? ArmorType => Damage is not null && Damage.TryGetValue("ArmorType", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : null;

    /// <summary>
    /// The replicated class a vehicle of this kind is: NetObject + the
    /// properties kind without "Properties" (GroundVehicleProperties →
    /// NetObjectGroundVehicle, DefensiveEmplacementProperties →
    /// NetObjectDefensiveEmplacement). FixedWingVehicle has none in either
    /// build's type table, and Zipper's CreateVehicle (2.12 0x6e1740) makes
    /// none for VehicleClass_FixedWing (4) [C].
    /// </summary>
    [JsonIgnore]
    public string? NetClass => Kind is { } kind && kind.EndsWith("Properties", StringComparison.Ordinal) ? "NetObject" + kind[..^"Properties".Length] : null;
}

/// <summary>
/// One ArmorTypeInfo. How the numbers combine isn't read from the client, so
/// <see cref="Reduce"/> is a [guess] from the table itself: its last entry is
/// commented INVULNERABLE and has rating 10000 but coverage 0.99, so the
/// rating must stop damage outright, where coverage only reduces it.
/// </summary>
public sealed class VehicleArmor
{
    [JsonPropertyName("rating")] public float Rating { get; init; }
    [JsonPropertyName("prevention")] public float Prevention { get; init; }
    /// <summary>m_coverage: rear, front, sides, non-impact. Every type has the four equal.</summary>
    [JsonPropertyName("coverage")] public List<float> Coverage { get; init; } = [];

    /// <summary>What gets through: damage up to the rating is stopped by the prevention share; above it, the coverage share is.</summary>
    public float Reduce(float damage) =>
        damage <= Rating ? damage * (1 - Prevention) : damage * (1 - (Coverage.Count > 0 ? Coverage[^1] : 0));
}

/// <summary>One seat of a vehicle's Seats list.</summary>
public sealed class VehicleSeatData
{
    [JsonPropertyName("SeatType")] public string? SeatType { get; init; }
    [JsonPropertyName("SeatCount")] public int? SeatCount { get; init; }
    [JsonPropertyName("TurretIndex")] public int? TurretIndex { get; init; }
    /// <summary>A gunport's facing, degrees from the vehicle's front, growing as MAG's yaw grows (toward the model's +X) [data: 0, 90, 270 on the APCs].</summary>
    [JsonPropertyName("SeatYawOffset")] public float? SeatYawOffset { get; init; }
    /// <summary>A gunport's place in the vehicle's frame, "x y z" (x right, y up, z forward), metres [data].</summary>
    [JsonPropertyName("SeatPosOffset")] public string? SeatPosOffset { get; init; }

    /// <summary>The seat that steers the vehicle (entry +8 null in SimVehicle's seat list, 0x6d8584 keeps its occupant as the driver) [C].</summary>
    [JsonIgnore]
    public bool IsDriver => SeatType == "VehicleOperatorSeat";

    /// <summary>A seat at a turret, which has a NetObjectTurret of its own (<see cref="VehicleFields.Turrets"/>).</summary>
    [JsonIgnore]
    public bool IsGunner => TurretIndex is not null;
}

/// <summary>One entry of a vehicle's TurretProps: its weapons, by item name, its arc and its heat [data: the vehicle .zpr].</summary>
public sealed class VehicleTurretData
{
    [JsonPropertyName("Weapon1")] public string? Weapon1 { get; init; }
    [JsonPropertyName("Weapon2")] public string? Weapon2 { get; init; }
    [JsonPropertyName("ShotsToOverheat")] public int? ShotsToOverheat { get; init; }
    [JsonPropertyName("TimeToCool")] public float? TimeToCool { get; init; }
    [JsonPropertyName("OverheatTime")] public float? OverheatTime { get; init; }
    /// <summary>"lo hi", radians; "0 0" is read as all the way round [guess].</summary>
    [JsonPropertyName("YawLimits")] public string? YawLimits { get; init; }
    /// <summary>"lo hi", radians, MAG's sign (negative read as up [guess]).</summary>
    [JsonPropertyName("PitchLimits")] public string? PitchLimits { get; init; }
}

/// <summary>
/// One turret seat's NetObjectTurret. Zipper's vehicle makes one per turret
/// seat, so an APC's three gunports have one each though they share a
/// TurretProps entry (2.12 0x6df3f0) [C]. Access is under the vehicle's lock.
/// </summary>
/// <param name="Index">The object's index.</param>
/// <param name="Seat">The seat it belongs to.</param>
/// <param name="Items">Its weapons by inventory slot, as item ids.</param>
public sealed record TurretRun(ushort Index, int Seat, IReadOnlyList<ushort> Items)
{
    /// <summary>The client working it (turret_owner), or the server's peer while nobody is.</summary>
    public ushort Operator { get; set; } = FieldUpdateHeader.ServerPeer;
}

/// <summary>What making a level's turrets takes from the build.</summary>
/// <param name="Slots">How many NetObjectTurrets the build has room for.</param>
/// <param name="PerVehicle">How many a vehicle can name (<see cref="VehicleFields.Turrets"/>).</param>
/// <param name="ItemOf">An item's id by name, null if the build has no such item.</param>
public sealed record TurretPlan(int Slots, int PerVehicle, Func<string?, ushort?> ItemOf);

/// <summary>A vehicle type as one PMC fields it: the type's name and token, the PMC, the variant (index in its list) and the model.</summary>
public sealed record VehicleModel(string TypeName, uint Token, int Faction, int Variant, VehicleData Data);

/// <summary>
/// One vehicle in a game: its net object (class and index), what it is and
/// where it stands. Zipper's server makes one at every spawn point that
/// names a vehicle type, when the spawn point starts
/// (SimSpawnPoint, 2.12 0x6cca08 → 0x6cb9e4): the type from the point, the
/// model of the PMC of the point's team (0x6596ac), the point's position
/// raised by the model's Placement_Y_Offset and its rotation (0x6e040c),
/// and the point's team (0x6d7240) [C]. That covers the motor pools'
/// trucks, the APCs (which are spawn points themselves) and Acquisition's
/// transports; a destroyed one comes back at the point (0x6cbc68) [C, not
/// done here yet].
/// </summary>
/// <remarks>
/// Occupancy follows SimVehicle's seat list (+0x1370). The client that takes
/// a vehicle simulates it (<see cref="Owner"/>), so the server only keeps
/// where it last said the vehicle was. Access is under a lock on the object.
/// </remarks>
public sealed class VehicleRun(ushort index, ushort spawnPoint, int team, VehicleModel model, SpawnPosition position, Quaternion rotation, SpawnPosition? pointPosition = null,
    IReadOnlyList<TurretRun>? turrets = null)
{
    /// <summary>
    /// How far beside a vehicle whose properties list no dismount points a
    /// character is put [guess: a ground vehicle's are in its model, which
    /// isn't read; 0x6dd734 picks one].
    /// </summary>
    public const float DismountOffset = 2.5f;

    /// <summary>A ground vehicle's hit size around its centre, for rockets and blasts [guess: the hull is in the model].</summary>
    public const float GroundHitRadius = 3.5f;

    private readonly ushort?[] _occupants = new ushort?[model.Data.Seats.Count];
    private readonly SpawnPosition _point = pointPosition ?? position;
    private readonly SpawnPosition _home = position;
    private readonly Quaternion _homeRotation = rotation;

    public ushort Index { get; } = index;
    public ushort SpawnPoint { get; } = spawnPoint;
    public int Team { get; } = team;
    public VehicleModel Model { get; } = model;
    public string NetClass => Model.Data.NetClass!;
    public SpawnPosition Position { get; set; } = position;
    public Quaternion Rotation { get; set; } = rotation;
    public float Health { get; set; } = model.Data.MaxHitpoints ?? 0;

    /// <summary>How fast it went between its driver's last two position updates, m/s (0 until it has moved).</summary>
    public float Speed => Velocity.Length();

    /// <summary>Its velocity over the same stretch, in MAG's axes (y up), m/s.</summary>
    public Vector3 Velocity { get; private set; }

    private uint _movedAt;

    /// <summary>
    /// Takes a position its driver reported at <paramref name="now"/> (server
    /// ms) and works out its speed from the last one. Updates closer than
    /// 30 ms apart keep the last speed (too short to measure), and after a
    /// second's silence the speed starts again from rest.
    /// </summary>
    public void MovedTo(SpawnPosition position, uint now)
    {
        int ms = _movedAt == 0 ? int.MaxValue : unchecked((int)(now - _movedAt));
        if (ms >= 30)
        {
            Velocity = ms <= 1000 ? (position.ToVector() - Position.ToVector()) * (1000f / ms) : Vector3.Zero;
            _movedAt = now;
        }
        Position = position;
    }

    /// <summary>The vehicle's state (<see cref="VehicleFields.State"/>).</summary>
    public byte State { get; private set; } = VehicleObject.Spawned;

    public bool Destroyed => State == VehicleObject.Dead;

    /// <summary>Whether a stationary emplacement's roof turret was knocked out by weapons while its bunker hull and spawn remain intact.</summary>
    public bool TurretDestroyed { get; private set; }

    /// <summary>When a destroyed vehicle comes back, on the game server's clock; null if it doesn't.</summary>
    public uint? RespawnAt { get; set; }

    /// <summary>Taken away from the clients and about to be made again (<see cref="Respawn"/> ends it).</summary>
    public bool Returning { get; set; }

    /// <summary>How far out a rocket or blast reaches it: a bunker's size comes from its dismount points, just outside its walls.</summary>
    public float HitRadius => Model.Data.DismountPoints is { Count: > 0 } points ? points.Max(p => MathF.Max(MathF.Abs(p[0]), MathF.Abs(p[2]))) : GroundHitRadius;

    /// <summary>Who is aboard.</summary>
    public IReadOnlyList<ushort> Occupants => [.. _occupants.OfType<ushort>()];

    /// <summary>Occupants currently manning turret seats.</summary>
    public IReadOnlyList<ushort> GunnerOccupants
    {
        get
        {
            List<ushort> gunners = [];
            for (int seat = 0; seat < _occupants.Length; seat++)
                if (_occupants[seat] is { } character && Model.Data.Seats[seat].IsGunner)
                    gunners.Add(character);
            return gunners;
        }
    }

    /// <summary>Takes damage; true if that destroyed it. Nothing happens to one already destroyed.</summary>
    public bool Hurt(float damage)
    {
        if (Destroyed || damage <= 0)
            return false;
        Health = MathF.Max(0, Health - damage);
        if (Health > 0)
            return false;
        State = VehicleObject.Dead;
        return true;
    }

    /// <summary>Damages a bunker's turret without destroying the bunker hull or spawn; returns true if that knocked the turret out.</summary>
    public bool HurtTurret(float damage)
    {
        if (Destroyed || TurretDestroyed || damage <= 0)
            return false;
        Health = MathF.Max(0, Health - damage);
        if (Health > 0)
            return false;
        TurretDestroyed = true;
        return true;
    }

    /// <summary>Restores health up to <paramref name="max"/> and brings a knocked-out turret back once whole; returns the health restored.</summary>
    public float Repair(float amount, float max)
    {
        if (Destroyed || amount <= 0 || max <= 0 || Health >= max)
            return 0;
        float restored = MathF.Min(amount, max - Health);
        Health += restored;
        if (Health >= max)
            TurretDestroyed = false;
        return restored;
    }

    /// <summary>Back at its spawn point, whole (0x6cbc68 → 0x6def34) [C].</summary>
    public void Respawn()
    {
        State = VehicleObject.Spawned;
        TurretDestroyed = false;
        Health = Model.Data.MaxHitpoints ?? 0;
        Position = _home;
        Rotation = _homeRotation;
        RespawnAt = null;
        Returning = false;
    }

    /// <summary>Its turret seats' objects (<see cref="TurretRun"/>), in seat order.</summary>
    public IReadOnlyList<TurretRun> Turrets { get; } = turrets ?? [];

    /// <summary>The turret of a seat, or null.</summary>
    public TurretRun? TurretAt(int seat) => Turrets.FirstOrDefault(t => t.Seat == seat);

    /// <summary>The client that simulates the vehicle, or the server's peer while nobody has taken it.</summary>
    public ushort Owner { get; private set; } = FieldUpdateHeader.ServerPeer;

    public int Aboard => _occupants.Count(o => o is not null);

    /// <summary>The seat a character is in, or null.</summary>
    public int? SeatOf(ushort character)
    {
        int seat = Array.IndexOf(_occupants, character);
        return seat < 0 ? null : seat;
    }

    /// <summary>
    /// The seat for a player spawning into the vehicle: the last free one
    /// (2.12 0x6de494 with -1, the respawn's call), unless the vehicle is at
    /// MaxOccupancy; null if there is none. A turret seat without its turret
    /// can't be taken (<see cref="Mount"/>).
    /// </summary>
    public int? LastFreeSeat()
    {
        if (Destroyed || Aboard >= (Model.Data.MaxOccupancy ?? _occupants.Length))
            return null;
        for (int seat = _occupants.Length - 1; seat >= 0; seat--)
            if (_occupants[seat] is null && (!Model.Data.Seats[seat].IsGunner || (!TurretDestroyed && TurretAt(seat) is not null)))
                return seat;
        return null;
    }

    /// <summary>
    /// Puts a character in a seat, by the rules of SimVehicle's mount
    /// (2.12 0x6dea20) [C]: the vehicle's team only, unless they're already
    /// aboard (changing seats); the seat free and in the list; not past
    /// MaxOccupancy. Returns why it can't be done, or null when it is done.
    /// </summary>
    /// <remarks>
    /// A turret seat needs its NetObjectTurret, which a build without the
    /// class, or a level past the build's turret slots, doesn't have.
    /// </remarks>
    public string? Mount(ushort character, int team, int seat)
    {
        int? current = SeatOf(character);
        if (Destroyed)
            return "it is destroyed";
        if (current is null && team != Team)
            return "it is the other team's";
        if (seat < 0 || seat >= _occupants.Length)
            return "it has no such seat";
        if (Model.Data.Seats[seat].IsGunner && (TurretDestroyed || TurretAt(seat) is null))
            return TurretDestroyed ? "the turret is destroyed" : "the seat has no turret object";
        if (_occupants[seat] is not null)
            return "the seat is taken";
        if (current is null && Aboard >= (Model.Data.MaxOccupancy ?? _occupants.Length))
            return "it is full";
        if (current is { } old)
        {
            _occupants[old] = null;
            TurretAt(old)?.Operator = FieldUpdateHeader.ServerPeer;
        }
        _occupants[seat] = character;
        // 0x6d90b4 → 0xb89594: the gun goes to whoever sits at it [C].
        TurretAt(seat)?.Operator = character;
        // 0x6d90b4: the driver always takes the net object; anyone else takes it only
        // if they're alone, or its owner has gone [C]. A client's index is its character's.
        if (Model.Data.Seats[seat].IsDriver || Aboard == 1 || !_occupants.Contains(Owner))
            Owner = character;
        return null;
    }

    /// <summary>
    /// Takes a character out of the vehicle. The vehicle goes to whoever is
    /// left (0x6d92ac) [C], else back to the server [guess]. Returns false if
    /// they weren't aboard.
    /// </summary>
    public bool Leave(ushort character)
    {
        if (SeatOf(character) is not { } seat)
            return false;
        _occupants[seat] = null;
        TurretAt(seat)?.Operator = FieldUpdateHeader.ServerPeer;
        if (Owner == character)
            Owner = _occupants.FirstOrDefault(o => o is not null) ?? FieldUpdateHeader.ServerPeer;
        return true;
    }

    /// <summary>
    /// Where a character leaving the vehicle stands: the dismount point they
    /// asked for, or its first, offset from the vehicle in its own frame.
    /// Without any: beside it, or at the spawn point of one that doesn't move.
    /// </summary>
    /// <param name="point">NetDisMountSeat's point; anything out of range (0xffffffff, "any") takes the first. Retail also tests a point for room (0xb89604), which needs the world.</param>
    public SpawnPosition DismountPosition(uint point = uint.MaxValue)
    {
        Vector3 at;
        if (Model.Data.DismountPoints is { Count: > 0 } points)
        {
            float[] offset = points[point < points.Count ? (int)point : 0];
            at = Position.ToVector() + Vector3.Transform(new Vector3(offset[0], offset[1], offset[2]), Rotation);
        }
        else if (Model.Data.IsStationary)
            return _point;
        else
            at = Position.ToVector() + Vector3.Transform(Vector3.UnitX * DismountOffset, Rotation);
        return new SpawnPosition(at.X, at.Y, at.Z);
    }
}
public static class Vehicles
{
    /// <summary>
    /// The vehicles of a level at the start of a game: one per spawn point
    /// with a vehicle type the team's PMC has, whose replicated class the
    /// build registers and can be placed (<paramref name="canPlace"/>): its
    /// field list has a position, or it doesn't move, so its spawn point
    /// places it (<see cref="VehicleData.IsStationary"/>). A helicopter has
    /// neither, so helicopters aren't made yet. Indexes count up from 0 per
    /// class, in spawn index order.
    /// </summary>
    /// <param name="turrets">How to make their turrets; null for none (a build without NetObjectTurret).</param>
    public static IReadOnlyList<VehicleRun> ForLevel(string level, VehicleTable table, Func<int, int> factionOf, Func<VehicleData, bool> canPlace,
        Action<string>? skipped = null, TurretPlan? turrets = null)
    {
        List<VehicleRun> vehicles = [];
        Dictionary<string, ushort> next = [];
        ushort nextTurret = 0;
        foreach ((ushort point, SpawnPointInfo info) in SpawnPoints.All(level))
        {
            if (info.VehicleType is not { } typeName || info.Team is not (>= 0 and < MagGame.MaxTeams) || typeName.Equals("VehicleType_NONE", StringComparison.OrdinalIgnoreCase))
                continue;
            int team = info.Team.Value;
            if (table.Find(typeName, factionOf(team)) is not { } model)
            {
                skipped?.Invoke($"spawn point {point}: no {typeName} for PMC {factionOf(team)}");
                continue;
            }
            if (model.Data.NetClass is not { } netClass || !canPlace(model.Data))
            {
                skipped?.Invoke($"spawn point {point}: {typeName} ({model.Data.Kind}) can't be placed");
                continue;
            }
            ushort index = next.GetValueOrDefault(netClass);
            next[netClass] = (ushort)(index + 1);
            SpawnPosition at = info.Position;
            vehicles.Add(new VehicleRun(index, point, team, model,
                new SpawnPosition(at.X, at.Y + (model.Data.PlacementYOffset ?? 0), at.Z),
                RotationOf(info.Rotation ?? new Vector3(0, info.Yaw ?? 0, 0)), at, TurretsOf(model.Data, turrets, ref nextTurret, skipped)));
        }
        return vehicles;
    }

    /// <summary>One <see cref="TurretRun"/> per turret seat, while the build has slots (0x6df3f0) [C].</summary>
    private static List<TurretRun> TurretsOf(VehicleData model, TurretPlan? plan, ref ushort next, Action<string>? skipped)
    {
        List<TurretRun> turrets = [];
        if (plan is null)
            return turrets;
        for (int seat = 0; seat < model.Seats.Count && turrets.Count < plan.PerVehicle; seat++)
        {
            if (model.Seats[seat].TurretIndex is not { } props || props >= (model.Turrets?.Count ?? 0))
                continue;
            if (next >= plan.Slots)
            {
                skipped?.Invoke($"{model.Name}: no turret slot left for seat {seat}");
                continue;
            }
            VehicleTurretData weapons = model.Turrets![props];
            ushort[] items = [.. new[] { weapons.Weapon1, weapons.Weapon2 }.Select(plan.ItemOf).OfType<ushort>()];
            turrets.Add(new TurretRun(next++, seat, items));
        }
        return turrets;
    }

    /// <summary>
    /// A level instance's rotation (degrees about x, y, z) as a quaternion,
    /// x applied first, then y, then z [guess: the .clv's order isn't known;
    /// every vehicle spawn point is (0, a, 0) or (±180, a, ±180), and for
    /// those any order gives the same: a turn of a, or of 180 − a, about y].
    /// </summary>
    public static Quaternion RotationOf(Vector3 degrees)
    {
        static Quaternion About(Vector3 axis, float d) => Quaternion.CreateFromAxisAngle(axis, d * MathF.PI / 180);
        return Quaternion.Normalize(About(Vector3.UnitZ, degrees.Z) * About(Vector3.UnitY, degrees.Y) * About(Vector3.UnitX, degrees.X));
    }
}
