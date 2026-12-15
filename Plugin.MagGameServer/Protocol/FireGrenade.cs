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
/// <param name="Owner">
/// +0x4c: u32, the thrower's character handle (type 3 &lt;&lt; 24 | 0x800000 |
/// index; 0x03800000 seen = character 0): the thrower's virtual slot 0x5c,
/// stored by 2.12 0x643120 [C]. Its index is the slot the console checks in
/// NetObjectProjectile<see cref="Pool"/> (<see cref="CharacterIndex"/>).
/// </param>
/// <param name="OwnerPeer">
/// +0x50: u16, the thrower's own peer (its NetObjectManager +0x95d6, the client
/// index of NetMessageClientReservationResponse) when its console made its own
/// projectile (2.12 0x642ff0 → 0x6430cc), or 0x105 (<see cref="FieldUpdateHeader.ServerPeer"/>)
/// when it made none (0x642d98) [C]. 0 seen in 1.00 (the console was client 0).
/// </param>
/// <param name="Pool">
/// +0x52: u16, the projectile pool (0–3, NetObjectProjectile0–3) the console
/// took for its own projectile: the first one free at its character index
/// (0x51c710 stores it at +0xa0 bits 9–10; 0x6430d8 sends it) [C]. Read
/// until 2026-12-14 as a throw counter (0, then 1, in 1.00).
/// </param>
public readonly record struct FireGrenade(Vector3 Position, Quaternion Orientation, Vector3 Unknown30, byte Slot, float Strength,
    uint Unknown48, uint Owner, ushort OwnerPeer, ushort Pool)
{
    /// <summary>The thrower's character index: <see cref="Owner"/>'s low 16 bits, as the console's slot check takes it (0x63e150).</summary>
    public ushort CharacterIndex => (ushort)(Owner & 0xffff);

    /// <summary>Whether the thrower's console made a projectile of its own (<see cref="OwnerPeer"/> is its peer, not the server's).</summary>
    public bool ConsoleOwned => OwnerPeer != FieldUpdateHeader.ServerPeer;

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
