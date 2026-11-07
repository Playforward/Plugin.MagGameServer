using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// A FieldUpdate from a client: the objects it owns, as it replicates them to
/// the server (same layout as the server's, <see cref="FieldUpdateBuilder"/>).
/// Only fields with a known encoding can be read; an object stops at the
/// first field that has none, and so does the update (nothing after it can be
/// found), which <see cref="Complete"/> reports.
/// </summary>
public sealed record ClientUpdate(FieldUpdateHeader Header, IReadOnlyList<ClientObjectUpdate> Objects, bool Complete, string? StoppedAt)
{
    /// <param name="vehicles">The build's vehicle classes by object type: a vehicle comes before the character in an update, so an unread one would lose the character's fields too.</param>
    /// <param name="turret">The build's NetObjectTurret, if it has one, and its type.</param>
    public static ClientUpdate Read(ZipperBitReader reader, NetObjectTypes types, CharacterFields layout, IReadOnlyDictionary<int, VehicleFields>? vehicles = null, (int Type, TurretFields Layout)? turret = null)
    {
        FieldUpdateHeader header = FieldUpdateHeader.Read(reader, types);
        List<ClientObjectUpdate> objects = [];
        for (int type = 0; type < types.Count; type++)
        {
            if ((header.TypeMask & (1u << type)) == 0)
                continue;
            while (reader.ReadBool())
            {
                ushort index = reader.ReadU16();
                ClientObjectUpdate update = new(type, index);
                objects.Add(update);
                if (!ClientFields.TryRead(types, layout, vehicles, turret, type, reader, update, out string? stopped))
                    return new ClientUpdate(header, objects, false, $"type {type} index {index} {stopped}");
            }
        }
        return new ClientUpdate(header, objects, true, null);
    }
}

/// <summary>The fields one object's update changed, as read.</summary>
public sealed class ClientObjectUpdate(int type, ushort index)
{
    public int Type { get; } = type;
    public ushort Index { get; } = index;
    public NetCharacterState? State { get; set; }
    public SpawnPosition? Position { get; set; }
    public byte? Pitch { get; set; }
    public ushort? Yaw { get; set; }
    public NetInventoryItem? Item11 { get; set; }
    public NetInventoryItem? Item12 { get; set; }
    /// <summary>The bool after the held items: true when the first (<see cref="Item11"/>) is in hand, false the second (1.00 0x62f3a4 reads +0x44d) [C].</summary>
    public bool? Field13 { get; set; }

    /// <summary>A vehicle's rotation (<see cref="VehicleFields.Rotation"/>); its position is <see cref="Position"/>.</summary>
    public System.Numerics.Quaternion? Rotation { get; set; }
    /// <summary>A vehicle's throttle, as sent (<see cref="VehicleObject.ReadThrottle"/>).</summary>
    public uint? Throttle { get; set; }
    /// <summary>A vehicle's bool fields, by field.</summary>
    public Dictionary<int, bool> Flags { get; } = [];
    /// <summary>A turret's two floats, as sent (<see cref="TurretObject.ReadYaw"/>, <see cref="TurretObject.ReadPitch"/>).</summary>
    public uint? TurretYaw { get; set; }
    public uint? TurretPitch { get; set; }
    /// <summary>A turret's u8, whatever it means, by field.</summary>
    public Dictionary<int, byte> Bytes { get; } = [];
    /// <summary>A turret's held items, by field.</summary>
    public Dictionary<int, NetInventoryItem> Held { get; } = [];
}

/// <summary>Readers for the fields a client sends, by object type and field.</summary>
public static class ClientFields
{
    public static bool TryRead(NetObjectTypes types, CharacterFields layout, IReadOnlyDictionary<int, VehicleFields>? vehicles, (int Type, TurretFields Layout)? turret, int type, ZipperBitReader reader, ClientObjectUpdate update, out string? stopped)
    {
        stopped = null;
        if (turret is { } t && t.Type == type)
            return TryReadTurret(t.Layout, reader, update, out stopped);
        if (vehicles is not null && vehicles.TryGetValue(type, out VehicleFields? vehicle))
            return TryReadVehicle(vehicle, reader, update, out stopped);
        if (type != types.Character)
        {
            stopped = "(no field readers for this type)";
            return false;
        }
        for (int field = 0; field < layout.Count; field++)
        {
            if (!reader.ReadBool())
                continue;
            if (field == layout.State) update.State = NetCharacterState.Read(reader);
            else if (field == layout.Position) update.Position = SpawnPosition.Read(reader);
            else if (field == layout.Pitch) update.Pitch = reader.ReadU8();
            else if (field == layout.Yaw) update.Yaw = (ushort)reader.ReadBits(CharacterSpawn.YawBits);
            else if (layout.Items is [var first, ..] && field == first) update.Item11 = NetInventoryItem.Read(reader);
            else if (layout.Items is [_, var second, ..] && field == second) update.Item12 = NetInventoryItem.Read(reader);
            else if (field == layout.Items[^1] + 1 && layout.TypeOf(field) == "bool") update.Field13 = reader.ReadBool();
            else
            {
                stopped = $"field {field} ({layout.TypeOf(field)}, no reader)";
                return false;
            }
        }
        return true;
    }

    /// <summary>The fields a vehicle's owner sends (<see cref="VehicleFields"/>), by type.</summary>
    private static bool TryReadVehicle(VehicleFields layout, ZipperBitReader reader, ClientObjectUpdate update, out string? stopped)
    {
        stopped = null;
        for (int field = 0; field < layout.Count; field++)
        {
            if (!reader.ReadBool())
                continue;
            switch (layout.TypeOf(field))
            {
                case "Vector": update.Position = SpawnPosition.Read(reader); break;
                case "Quat": update.Rotation = VehicleObject.ReadRotation(reader); break;
                case "ThrottleFloatMarkup": update.Throttle = VehicleObject.ReadThrottle(reader); break;
                case "bool": update.Flags[field] = reader.ReadBool(); break;
                default:
                    stopped = $"field {field} ({layout.TypeOf(field)}, no reader)";
                    return false;
            }
        }
        return true;
    }

    /// <summary>The fields a gunner's client sends, by type.</summary>
    private static bool TryReadTurret(TurretFields layout, ZipperBitReader reader, ClientObjectUpdate update, out string? stopped)
    {
        stopped = null;
        for (int field = 0; field < layout.Count; field++)
        {
            if (!reader.ReadBool())
                continue;
            if (field == layout.Yaw) update.TurretYaw = TurretObject.ReadYaw(reader);
            else if (field == layout.Pitch) update.TurretPitch = TurretObject.ReadPitch(reader);
            else if (layout.TypeOf(field) == "NetInventoryItem") update.Held[field] = NetInventoryItem.Read(reader);
            else if (layout.TypeOf(field) == "u8") update.Bytes[field] = reader.ReadU8();
            else
            {
                stopped = $"field {field} ({layout.TypeOf(field)}, no reader)";
                return false;
            }
        }
        return true;
    }
}
