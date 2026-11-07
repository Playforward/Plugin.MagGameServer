using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// An entity id as messages carry it: the net object type in the top byte,
/// the object's index in the low 16 bits (2.12 lookups, e.g. 0x662718) [C].
/// Characters and objectives also set bit 23 (0x03800001, 0x0D800021); ground
/// vehicles don't (0x0100000A). The lookups ignore it [C].
/// </summary>
public readonly record struct NetEntityId(uint Value)
{
    public int Type => (int)(Value >> 24);
    public ushort Index => (ushort)Value;
}

/// <summary>
/// NetMessageMountSeat, client to server: three u32s (marshal 2.12 0x3d3934):
/// the vehicle, the seat and the character. The in-client server's handler is
/// 0x662718 → SimVehicle's mount, 0x6dea20 [C].
/// </summary>
public readonly record struct NetMountSeat(NetEntityId Vehicle, uint Seat, NetEntityId Character)
{
    public static NetMountSeat Read(ZipperBitReader reader) =>
        new(new NetEntityId(reader.ReadU32()), reader.ReadU32(), new NetEntityId(reader.ReadU32()));
}

/// <summary>
/// NetMessageDisMountSeat, client to server: four u32s (marshal 2.12
/// 0x3d38c8): the vehicle, an unread one [guess: the seat], the character and
/// the dismount point (0xffffffff to let the server choose). The handler is
/// 0x661008 → 0x6de0ec → 0x6dd734 [C].
/// </summary>
public readonly record struct NetDisMountSeat(NetEntityId Vehicle, uint Unknown0C, NetEntityId Character, uint DismountPoint)
{
    public static NetDisMountSeat Read(ZipperBitReader reader) =>
        new(new NetEntityId(reader.ReadU32()), reader.ReadU32(), new NetEntityId(reader.ReadU32()), reader.ReadU32());
}
