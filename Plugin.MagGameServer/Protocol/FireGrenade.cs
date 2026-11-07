using System.Numerics;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetMessageFireGrenade (0x210, client → server; vtable 0x1a5d900, demarshal
/// 0x457604) [C]: a throw. It says where the grenade leaves the hand and how
/// it is aimed; the server flies it and makes it explode (the client never
/// reports where it lands). Live 2026-10-26 (two throws): orientation pitched
/// about 12° down, Unknown30 ~0, slot 4, strength 511 (= 1.0), Unknown48
/// 0xffffffff, Owner 0x03800000, Sequence 0 then 1.
/// </summary>
/// <param name="Position">+0x10: three floats.</param>
/// <param name="Orientation">+0x20: a quaternion (x, y, z, w).</param>
/// <param name="Unknown30">+0x30: three floats, ~0 when seen.</param>
/// <param name="Slot">+0x40: u8; 4 = ItemSlot Gear1, where the kits carry grenades [guess].</param>
/// <param name="Strength">+0x44: 10 bits divided by 511 (TOC+0x7ee4 of 0x457604); 1.0 seen.</param>
/// <param name="Unknown48">+0x48: u32; 0xffffffff seen.</param>
/// <param name="Owner">+0x4c: u32; 0x03800000 seen = object type 3 (character) index 0, the thrower [guess].</param>
/// <param name="Unknown50">+0x50: u16; 0 seen.</param>
/// <param name="Sequence">+0x52: u16; counts the player's throws.</param>
public readonly record struct FireGrenade(Vector3 Position, Quaternion Orientation, Vector3 Unknown30, byte Slot, float Strength,
    uint Unknown48, uint Owner, ushort Unknown50, ushort Sequence)
{
    public const int StrengthBits = 10;
    public const float StrengthScale = 511f;

    public static FireGrenade Read(ZipperBitReader reader)
    {
        Vector3 position = new(ReadFloat(reader), ReadFloat(reader), ReadFloat(reader));
        Quaternion orientation = new(ReadFloat(reader), ReadFloat(reader), ReadFloat(reader), ReadFloat(reader));
        Vector3 unknown = new(ReadFloat(reader), ReadFloat(reader), ReadFloat(reader));
        byte slot = reader.ReadU8();
        float strength = reader.ReadBits(StrengthBits) / StrengthScale;
        return new FireGrenade(position, orientation, unknown, slot, strength, reader.ReadU32(), reader.ReadU32(), reader.ReadU16(), reader.ReadU16());
    }

    private static float ReadFloat(ZipperBitReader reader) => BitConverter.Int32BitsToSingle((int)reader.ReadU32());
}
