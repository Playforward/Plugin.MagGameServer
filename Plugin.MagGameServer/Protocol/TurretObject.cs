using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetObjectTurret's fields by role, found by type (2.12 registration
/// 0x3c1d4c; 1.00 has no such class): active, owner, u16 turret_owner (the
/// client's own string, +0xfc), FloatMarkup, FloatMarkup, NetTurretInventory,
/// NetInventoryItem, NetInventoryItem, u8 [C]. Zipper's vehicle makes one for
/// each turret seat (0x6df3f0, allocation at 0x6dfac0).
/// </summary>
public sealed class TurretFields(IReadOnlyList<NetField> fields)
{
    public IReadOnlyList<NetField> Fields { get; } = fields;
    public int Count => Fields.Count;

    /// <summary>
    /// turret_owner, the u16 after the owner: the client working the gun.
    /// Zipper's mount sets it to the client that took the seat (0x6d90b4 →
    /// 0xb89594 → 0x3bb87c, +0xfc), not the object's owner field [C].
    /// </summary>
    public int Operator => Fields[2].Type == "u16" ? 2 : throw new InvalidOperationException("no u16 turret_owner in the turret");

    /// <summary>The first float (<see cref="TurretObject.ReadYaw"/>).</summary>
    public int Yaw => Fields.First(f => f.Type == "FloatMarkup").Index;

    /// <summary>The second float (<see cref="TurretObject.ReadPitch"/>).</summary>
    public int Pitch => Fields.Last(f => f.Type == "FloatMarkup").Index;

    public int Inventory => Fields.Single(f => f.Type == "NetTurretInventory").Index;

    public string TypeOf(int index) => Fields[index].Type;
}

public static class TurretObject
{
    /// <summary>
    /// The first float's width. Each packer belongs to a named rate (the
    /// constructor 0x3bea2c builds NetVehicle1to1 with FloatPacker (1, 8) and
    /// NetVehicle6to6 with (3, 7)), and field 3's registration names
    /// NetVehicle6to6 (0x3c1e30), field 4's NetVehicle1to1 (0x3c2024): a sign
    /// bit, 3 whole, 7 fraction [C]. That it is the yaw is a [guess] from the
    /// range; the server only passes it on.
    /// </summary>
    public const int YawBits = 1 + 3 + 7;

    /// <summary>The second float's: a sign bit, 1 whole, 8 fraction, as the vehicle's throttle (<see cref="YawBits"/>) [C].</summary>
    public const int PitchBits = 1 + 1 + 8;

    /// <summary>The slots of a NetTurretInventory (its constructor is passed 3, 2.12 0xd1f8a0) [C].</summary>
    public const int InventorySlots = 3;

    /// <summary>The first revision of an inventory: its u8 counts changes and skips 0 (2.12 0x3d6eb8) [C].</summary>
    private const byte FirstRevision = 1;

    public static uint ReadYaw(ZipperBitReader reader) => (uint)reader.ReadBits(YawBits);
    public static uint ReadPitch(ZipperBitReader reader) => (uint)reader.ReadBits(PitchBits);

    /// <summary>Takes the turret away with its vehicle, or makes it (<see cref="VehicleObject.WriteActive"/>).</summary>
    public static void WriteActive(FieldWriter fields, TurretFields layout, bool active) =>
        Write(fields, layout, new Dictionary<int, Action<FieldWriter>> { [0] = f => f.Bool(active) });

    /// <summary>Writes every field of the layout in order: the given values, the rest unchanged.</summary>
    public static void Write(FieldWriter fields, TurretFields layout, IReadOnlyDictionary<int, Action<FieldWriter>> values)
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
    /// Makes the turret, owned by the server, with its weapons. Zipper's
    /// vehicle fills slots 0 and 1 from the turret's Weapon1 and Weapon2
    /// (0x6dfb38, 0x6dfb50), which the client looks up by item id [C].
    /// </summary>
    public static void WriteCreate(FieldWriter fields, TurretFields layout, IReadOnlyList<ushort> items, ushort @operator) =>
        Write(fields, layout, new Dictionary<int, Action<FieldWriter>>
        {
            [0] = f => f.Bool(true),
            [1] = f => f.U16(FieldUpdateHeader.ServerPeer),
            [layout.Operator] = f => f.U16(@operator),
            [layout.Inventory] = f => f.Value(w => WriteInventory(w, items)),
        });

    /// <summary>Gives the gun to a client, or back to the server.</summary>
    public static void WriteOperator(FieldWriter fields, TurretFields layout, ushort @operator) =>
        Write(fields, layout, new Dictionary<int, Action<FieldWriter>> { [layout.Operator] = f => f.U16(@operator) });

    /// <summary>
    /// NetTurretInventory (writer 2.12 0x3dbb0c, reader 0x3d9574): a u8, then
    /// for each slot a "present" bit and a 12-bit item id, as a character's
    /// loadout [C]. A slot past the list is empty.
    /// </summary>
    public static void WriteInventory(ZipperBitWriter writer, IReadOnlyList<ushort> items)
    {
        writer.WriteU8(FirstRevision);
        for (int slot = 0; slot < InventorySlots; slot++)
        {
            bool present = slot < items.Count;
            writer.WriteBool(present);
            if (present)
                writer.WriteBits(items[slot], 12);
        }
    }
}
