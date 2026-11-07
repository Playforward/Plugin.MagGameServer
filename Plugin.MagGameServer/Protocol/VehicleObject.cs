using System.Numerics;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// A vehicle's fields by role, found by type in the build's list for its
/// class (NetObjectGroundVehicle, NetObjectHeloVehicle,
/// NetObjectDefensiveEmplacement share NetObjectVehicle's; 2.12 registration
/// 0x3cabd4, ground's own 0x3cb678). 2.12's ground vehicle: active, owner,
/// u16 update_rate (+0xfc), Token (+0x130), u8 (+0x168), u8 (+0x198), four
/// u16 turrets (+0x1c8, +0x1fc, +0x230, +0x264), NetDataMAGDamageModel
/// (+0x298), u8 team (+0x2e8), u16 spawn point (+0x318), u8 (+0x34c),
/// u8 (+0x37c), bool (+0x3ac), then Vector, Quat, bool, ThrottleFloatMarkup,
/// bool [C]. Everything from the Vector on follows the owner field (entries
/// on NetField&lt;u16&gt;&amp;, 0x3cb7c0 on): the driver's client sends those.
/// 1.00 keeps two turrets' worth of fields in the vehicle (2.12 moved them to
/// NetObjectTurret).
/// </summary>
public sealed class VehicleFields(IReadOnlyList<NetField> fields)
{
    public IReadOnlyList<NetField> Fields { get; } = fields;
    public int Count => Fields.Count;

    /// <summary>
    /// util::Token, markup, a raw u32 (Member&lt;Token, …, NullPackerT&gt;): the
    /// vehicle type's token. The client makes the vehicle from it when the
    /// object goes live: 2.12 0x47186c reads it (getter 0x3bcf04, +0x14c) with
    /// the PMC and variant (<see cref="Kind"/>) and looks the model up
    /// (0x3f4b1c) [C].
    /// </summary>
    public int Token => Only("Token");

    /// <summary>
    /// The u8 after the token (+0x168, value +0x181): the PMC in its low 2
    /// bits and the variant above them (getters 0x3bc3f0 and 0x3bc3e4,
    /// setters 0x3bcfd4 and 0x3bd048) [C].
    /// </summary>
    public int Kind => Fields[Token + 1].Type == "u8" ? Token + 1 : throw new InvalidOperationException("no u8 after the vehicle's token");

    /// <summary>
    /// The second u8 after the token (+0x198, value +0x1b1): the vehicle's
    /// state. Zipper's server copies its SimVehicle's state (+0x48) into it
    /// every update (2.12 0x6e86c0 → setter 0x3bd18c), and the client's
    /// ground vehicle code reads it throughout (getter 0x3bb440) [C]. Left at
    /// 0 or sent as 1, the client took the vehicles and showed none (live,
    /// 2026-11-04); see <see cref="VehicleObject.Spawned"/>.
    /// </summary>
    public int State => Fields[Token + 2].Type == "u8" ? Token + 2 : throw new InvalidOperationException("no second u8 after the vehicle's token");

    /// <summary>
    /// The turrets: the u16s after the two u8s that follow the token, each
    /// the index of a NetObjectTurret (2.12 getter 0x3bc5c0 reads 0–3 at
    /// +0x1e2, +0x216, +0x24a, +0x27e and gives 0xffff for any other; the
    /// client looks the result up in the turret table, 0x5ddefc, 0x5ff810) [C].
    /// Who sits where isn't here: that is each character's state
    /// (<see cref="NetCharacterState.Mounted"/>).
    /// </summary>
    public IReadOnlyList<int> Turrets => [.. Fields.Skip(Token + 3).TakeWhile(f => f.Type == "u16").Select(f => f.Index)];

    /// <summary>NetDataMAGDamageModel: the vehicle's health, as a character's (<see cref="Protocol.DamageModel"/>).</summary>
    public int DamageModel => Only("NetDataMAGDamageModel");

    /// <summary>
    /// The u8 after the damage model (+0x2e8, value +0x301, default 0xff):
    /// the vehicle's team. Zipper's SimVehicle sets it from its spawn point's
    /// team (0x6d7240 → 0x3bba38) [C].
    /// </summary>
    public int Team => Fields[DamageModel + 1].Type == "u8" ? DamageModel + 1 : throw new InvalidOperationException("no u8 team after the vehicle's damage model");

    /// <summary>
    /// The u16 after the team (+0x318, value +0x332): the index of the spawn
    /// point the vehicle belongs to, entity type 0x27. Zipper's spawn point
    /// gives a new vehicle its own id (0x6cb9e4 → slot 0xb0, 0x6da510, setter
    /// 0xb895a4). The client links the two from it (0x5e33a0, 0x5ec5e4), and a
    /// class with no position of its own, such as a bunker, places itself at
    /// the point: its position plus Placement_Y_Offset, and its rotation
    /// (slot 0x158, 0x5ff5cc) [C].
    /// </summary>
    public int SpawnPoint => Fields[Team + 1].Type == "u16" ? Team + 1 : throw new InvalidOperationException("no u16 after the vehicle's team");

    /// <summary>The "Object::Position" markup, as a character's (<see cref="SpawnPosition"/>); null for a class without one.</summary>
    public int? Position => Fields.SingleOrDefault(f => f.Type == "Vector")?.Index;

    /// <summary>The "Object::Rotation" markup (<see cref="VehicleObject.WriteRotation"/>); null for a class without one.</summary>
    public int? Rotation => Fields.SingleOrDefault(f => f.Type == "Quat")?.Index;

    /// <summary>The ThrottleFloatMarkup (<see cref="VehicleObject.ReadThrottle"/>); null for a class without one.</summary>
    public int? Throttle => Fields.SingleOrDefault(f => f.Type == "ThrottleFloatMarkup")?.Index;

    public string TypeOf(int index) => Fields[index].Type;

    private int Only(string type) =>
        Fields.SingleOrDefault(f => f.Type == type)?.Index
        ?? throw new InvalidOperationException($"the vehicle has no single {type} field in this build");
}

/// <summary>What a vehicle's object says when it is made (<see cref="VehicleObject.WriteCreate"/>).</summary>
/// <param name="Token">The vehicle type's token.</param>
/// <param name="Faction">The PMC whose model it is (FactionType, 0–2).</param>
/// <param name="Variant">The model's index in the PMC's list for the type.</param>
/// <param name="Health">Hit points.</param>
/// <param name="Team">The team it belongs to.</param>
/// <param name="SpawnPoint">The spawn point it belongs to (<see cref="VehicleFields.SpawnPoint"/>).</param>
/// <param name="Owner">Who simulates it: the server, or the client of whoever took it (<see cref="Battle.VehicleRun.Owner"/>).</param>
/// <param name="State">The vehicle's state (<see cref="VehicleFields.State"/>).</param>
/// <param name="Turrets">Its NetObjectTurret indexes, one per turret seat (<see cref="VehicleFields.Turrets"/>).</param>
public readonly record struct VehicleSpawn(uint Token, int Faction, int Variant, float Health, int Team, SpawnPosition Position, Quaternion Rotation,
    ushort SpawnPoint, ushort Owner = FieldUpdateHeader.ServerPeer, byte State = VehicleObject.Spawned, IReadOnlyList<ushort>? Turrets = null);

public static class VehicleObject
{
    /// <summary>No turret object: what 2.12's getter gives past the fourth (0x3bc5c0) [C].</summary>
    public const ushort NoTurret = 0xffff;

    /// <summary>
    /// ThrottleFloatMarkup's width: its one Member&lt;FloatMarkup&gt; has a
    /// FloatPacker (1, 8) (builders 2.12 0x3bea94, 0x3bfa0c store 1 and 8):
    /// a sign bit, a 1-bit whole part and an 8-bit fraction, as the rotation's
    /// packers are laid out [C].
    /// </summary>
    public const int ThrottleBits = 1 + 1 + 8;

    /// <summary>
    /// The state of a vehicle that has spawned. Zipper's spawn point makes
    /// its vehicle, puts it in state 6, then 1, and calls its respawn
    /// (SimSpawnPoint 2.12 0x6cbc68, SimVehicle slot 0x54), which places it and
    /// moves it from 0, 1, 4, 5 or 6 to 2 (0x6def34) [C]. The client's mount,
    /// exit and steering code all want 2 (0x5e5208, 0x5ed3e0, 0x614780) [C], and
    /// its state 4 tears the vehicle down as dead (0x5f10a4). Sent as 1, the
    /// clients showed no vehicles either (live, 2026-11-04).
    /// </summary>
    public const byte Spawned = 2;

    /// <summary>A destroyed vehicle: the client's state 4 tears it down as dead (0x5f10a4) [C].</summary>
    public const byte Dead = 4;

    /// <summary>Writes every field of the layout in order: the given values, the rest unchanged.</summary>
    public static void Write(FieldWriter fields, VehicleFields layout, IReadOnlyDictionary<int, Action<FieldWriter>> values)
    {
        for (int i = 0; i < layout.Count; i++)
        {
            if (values.TryGetValue(i, out Action<FieldWriter>? write))
                write(fields);
            else
                fields.Unchanged();
        }
    }

    /// <summary>
    /// Makes the vehicle: what it is (token, PMC and variant), its turrets,
    /// its health and team, its spawn point, who owns it, and where it
    /// stands. The client creates it at the origin with no turn (2.12 0x47186c
    /// passes a zero position and (0, 0, 0, 1) to 0x5e88c4), so the position
    /// and rotation go in the same update [C]; a class without them places
    /// itself at the spawn point (<see cref="VehicleFields.SpawnPoint"/>).
    /// </summary>
    public static void WriteCreate(FieldWriter fields, VehicleFields layout, VehicleSpawn spawn)
    {
        Dictionary<int, Action<FieldWriter>> values = new()
        {
            [0] = f => f.Bool(true),                                   // NetObject: active
            [1] = f => f.U16(spawn.Owner),                             // NetObject: owner
            [layout.Token] = f => f.Value(w => w.WriteU32(spawn.Token)),
            [layout.Kind] = f => f.U8(KindByte(spawn.Faction, spawn.Variant)),
            [layout.State] = f => f.U8(spawn.State),
            [layout.DamageModel] = f => f.Value(DamageModel.OfVehicle(spawn.Health).Write),
            [layout.Team] = f => f.U8((byte)spawn.Team),
            [layout.SpawnPoint] = f => f.U16(spawn.SpawnPoint),
        };
        for (int i = 0; i < layout.Turrets.Count; i++)
        {
            ushort turret = spawn.Turrets is { } turrets && i < turrets.Count ? turrets[i] : NoTurret;
            values[layout.Turrets[i]] = f => f.U16(turret);
        }
        if (layout.Position is { } position)
            values[position] = f => f.Value(spawn.Position.Write);
        if (layout.Rotation is { } rotation)
            values[rotation] = f => f.Value(w => WriteRotation(w, spawn.Rotation));
        Write(fields, layout, values);
    }

    /// <summary>Its health, and its state when that changed.</summary>
    public static void WriteDamage(FieldWriter fields, VehicleFields layout, float health, byte? state)
    {
        Dictionary<int, Action<FieldWriter>> values = new() { [layout.DamageModel] = f => f.Value(DamageModel.OfVehicle(health).Write) };
        if (state is { } s)
            values[layout.State] = f => f.U8(s);
        Write(fields, layout, values);
    }

    /// <summary>Takes the vehicle away, or makes it: a client drops the entity when active goes false (<see cref="WriteCreate"/> makes it again).</summary>
    public static void WriteActive(FieldWriter fields, VehicleFields layout, bool active) =>
        Write(fields, layout, new Dictionary<int, Action<FieldWriter>> { [0] = f => f.Bool(active) });

    /// <summary>
    /// Hands the vehicle to a client, or back to the server. Zipper's mount
    /// sets the net object's owner to the client that asked (0x6d90b4 →
    /// 0xb884a4), which then simulates it and sends its position, rotation
    /// and throttle (<see cref="VehicleFields"/>) [C].
    /// </summary>
    public static void WriteOwner(FieldWriter fields, VehicleFields layout, ushort owner) =>
        Write(fields, layout, new Dictionary<int, Action<FieldWriter>> { [1] = f => f.U16(owner) });

    /// <summary><see cref="VehicleFields.Kind"/>: the variant above the PMC's two bits [C].</summary>
    public static byte KindByte(int faction, int variant) => (byte)((variant << 2) | (faction & 3));

    /// <summary>
    /// The "Object::Rotation" markup (2.12 builder 0x142cd4): the
    /// quaternion's x, y, z, w (getters 0xc0e15c, 0xc0e238, 0xc0e22c,
    /// 0xc0e220), each with a FloatPacker (2, 8): a sign bit, then a 2-bit
    /// whole part and an 8-bit fraction, as the position's packers are laid
    /// out (<see cref="SpawnPosition"/>) [C]. The field normalizes it
    /// (NetFieldEntry&lt;Quat, …, QuatNormalizer&gt;).
    /// </summary>
    public static void WriteRotation(ZipperBitWriter writer, Quaternion q)
    {
        foreach (float v in (float[])[q.X, q.Y, q.Z, q.W])
        {
            writer.WriteBool(v < 0);
            float a = Math.Clamp(MathF.Abs(v), 0, 3 + 255f / 256);
            uint whole = (uint)a;
            uint frac = (uint)MathF.Round((a - whole) * 256);
            if (frac == 256) { whole++; frac = 0; }
            writer.WriteBits(whole, 2);
            writer.WriteBits(frac, 8);
        }
    }

    /// <summary>The inverse of <see cref="WriteRotation"/>.</summary>
    public static Quaternion ReadRotation(ZipperBitReader reader)
    {
        float Next()
        {
            bool negative = reader.ReadBool();
            float a = reader.ReadBits(2) + reader.ReadBits(8) / 256f;
            return negative ? -a : a;
        }
        float x = Next(), y = Next(), z = Next();
        return new Quaternion(x, y, z, Next());
    }

    /// <summary>The throttle's bits as they came (<see cref="ThrottleBits"/>): the server only passes it on.</summary>
    public static uint ReadThrottle(ZipperBitReader reader) => (uint)reader.ReadBits(ThrottleBits);

    public static void WriteThrottle(ZipperBitWriter writer, uint throttle) => writer.WriteBits(throttle, ThrottleBits);
}
