using System.Numerics;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// MagNetAbilityData (2.12), one command ability's state in a squad's or
/// platoon's ability slot. Slot n holds MagAbilityType n + 1 (the client's
/// setter 0x71ca4c writes squad slot type − 1; its reader 0x71c89c indexes
/// the same way) [C]. Wire order, writer 0x70db50 / reader 0x70da54 (the
/// value is 0x30 bytes from the field's +0x20; ctor 0x70dc30) [C]:
/// <list type="number">
/// <item>3 × f32 x, y, z: the target (+0x10, a Vector), raw 32-bit floats</item>
/// <item>u16 (+0x28): the squad index the request came from (the in-client server copies the request's u16)</item>
/// <item>u32 (+0x20): the server time it was used; the HUD's cooldown runs from it (0x78ef4)</item>
/// <item>bool (+0x2a): a request waiting for the platoon leader [C for where it comes from; guess for the name]: the client only runs the ability when it is false (0x79360)</item>
/// <item>u32 (+0x24): the request's last u32, default 0xFFFFFFFF [guess: a target object handle]</item>
/// </list>
/// 177 bits.
/// </summary>
public readonly record struct AbilityData(Vector3 Target, ushort Squad, uint StartedAt, bool Request = false, uint Handle = uint.MaxValue)
{
    /// <summary>Slots a 2.12 squad and platoon carry: one per MagAbilityType 1..8.</summary>
    public const int Slots = 8;

    public void Write(ZipperBitWriter writer)
    {
        writer.WriteU32(BitConverter.SingleToUInt32Bits(Target.X));
        writer.WriteU32(BitConverter.SingleToUInt32Bits(Target.Y));
        writer.WriteU32(BitConverter.SingleToUInt32Bits(Target.Z));
        writer.WriteU16(Squad);
        writer.WriteU32(StartedAt);
        writer.WriteBool(Request);
        writer.WriteU32(Handle);
    }

    public static AbilityData Read(ZipperBitReader reader)
    {
        Vector3 target = new(ReadFloat(reader), ReadFloat(reader), ReadFloat(reader));
        ushort squad = reader.ReadU16();
        uint at = reader.ReadU32();
        bool request = reader.ReadBool();
        return new AbilityData(target, squad, at, request, reader.ReadU32());
    }

    private static float ReadFloat(ZipperBitReader reader) => BitConverter.Int32BitsToSingle((int)reader.ReadU32());
}

/// <summary>
/// NetMessageCommandAbility (2.12 0x260, ctor 0x712bd4): a leader's client
/// asks for a command ability. Body, marshal 0x712afc / demarshal 0x712994
/// [C]: u16 squad index (+6, default 0xFFFF), u16 MagAbilityType (+8, an int
/// sent as its low u16), 3 × f32 target (+0x10), u32 (+0x20, default 0;
/// not read), u32 (+0x24, default 0xFFFFFFFF [guess: a target handle]). The
/// in-client server (0x749b4c) treats it as a squad ability when the sender
/// leads its squad (0x6cf498), else as its platoon's (0x757470).
/// </summary>
public readonly record struct NetCommandAbility(ushort Squad, ushort Type, Vector3 Target, uint Unknown20, uint Handle)
{
    public static NetCommandAbility? Read(ZipperBitReader reader, int bodyBytes)
    {
        if (bodyBytes < 2 + 2 + 12 + 4 + 4)
            return null;
        ushort squad = reader.ReadU16();
        ushort type = reader.ReadU16();
        Vector3 target = new(ReadFloat(reader), ReadFloat(reader), ReadFloat(reader));
        return new NetCommandAbility(squad, type, target, reader.ReadU32(), reader.ReadU32());
    }

    public void Write(ZipperBitWriter writer)
    {
        writer.WriteU16(Squad);
        writer.WriteU16(Type);
        writer.WriteU32(BitConverter.SingleToUInt32Bits(Target.X));
        writer.WriteU32(BitConverter.SingleToUInt32Bits(Target.Y));
        writer.WriteU32(BitConverter.SingleToUInt32Bits(Target.Z));
        writer.WriteU32(Unknown20);
        writer.WriteU32(Handle);
    }

    private static float ReadFloat(ZipperBitReader reader) => BitConverter.Int32BitsToSingle((int)reader.ReadU32());
}
