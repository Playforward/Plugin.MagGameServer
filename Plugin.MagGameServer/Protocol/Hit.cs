using Plugin.Medius.Extensions.Zipper;
using System.Numerics;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetMessageHit (1.00 0x20F, 2.12 0x221): a client tells the server its
/// shot hit something. Demarshal 1.00 0x45b1ec, 2.12 0x3da108, the same
/// reads in both [C]: u8 +0x14, u8 +0x15, u8 +0x06, u32 +0x08, u32 +0x10,
/// two vectors of three floats, u16 +0x70. Read against live hits
/// (2026-11-01, the Deck shooting the PC's character 1): +0x10 was
/// 0x03800001 for character 1, the handle form the squad check uses
/// (0x08800000 | squad index in 1.00): type in the top byte, 0x800000, the
/// index in the low 16 bits; the first vector was near the shooter's spawn
/// point and the second a few metres from it; +0x08 grew like the shooter's
/// clock in ms; +0x06 varied (3, 6, 12, 15); +0x14, +0x15 were 0 and +0x70
/// was 1000 in every sample.
/// </summary>
/// <param name="Zone">+0x06: varies per hit, presumably where on the target it hit [guess].</param>
/// <param name="ShooterTime">+0x08: grows like the shooter's clock, ms [guess].</param>
/// <param name="Target">+0x10: the object hit, as a handle (<see cref="TargetType"/>, <see cref="TargetIndex"/>).</param>
/// <param name="From">The first vector: the shooter's position, as far as samples show [guess].</param>
/// <param name="At">The second vector: where the shot hit [guess].</param>
public sealed record NetHit(byte Unknown14, byte Unknown15, byte Zone, uint ShooterTime, uint Target, Vector3 From, Vector3 At, ushort Unknown70)
{
    /// <summary>The bit set in every object handle seen (0x08800000 for squad 0, 0x03800001 for character 1).</summary>
    public const uint HandleFlag = 0x800000;

    /// <summary>The target's replicated object type (the build's numbering).</summary>
    public int TargetType => TypeOf(Target);

    /// <summary>The target's slot in its type's array (for a character, its character index).</summary>
    public ushort TargetIndex => IndexOf(Target);

    /// <summary>Whether <see cref="Target"/> is an object handle (an empty one would lack the flag).</summary>
    public bool HasTarget => IsHandle(Target);

    /// <summary>An object handle's type, index and whether it is one (the same form in every message that names objects).</summary>
    public static int TypeOf(uint handle) => (int)(handle >> 24);
    public static ushort IndexOf(uint handle) => (ushort)handle;
    public static bool IsHandle(uint handle) => (handle & HandleFlag) != 0;

    public static NetHit Read(ZipperBitReader reader) => new(
        reader.ReadU8(), reader.ReadU8(), reader.ReadU8(), reader.ReadU32(), reader.ReadU32(),
        ReadVector(reader), ReadVector(reader), reader.ReadU16());

    private static Vector3 ReadVector(ZipperBitReader reader) =>
        new(BitConverter.UInt32BitsToSingle(reader.ReadU32()), BitConverter.UInt32BitsToSingle(reader.ReadU32()), BitConverter.UInt32BitsToSingle(reader.ReadU32()));
}
