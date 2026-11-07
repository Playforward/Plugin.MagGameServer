using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetMessageHeal (1.00 0x21B, 2.12 0x22D): a client used a healing item.
/// Marshal 2.12 0x3d5444, demarshal 0x3d7a20 [C]: a u16 count, that many
/// u32 object handles (the demarshal keeps at most 16), then a u8 (+0x1c).
/// Live (2026-11-01, the Deck using its medkit on itself, both builds):
/// 0001 03800000 05: one target, character 0 (the Deck's own), and 5; the
/// Deck's carried item 5 was the medkit, whose ammo count went from 1 to 0
/// as it sent this, so the u8 is taken to be the index of the item used in
/// the carried loadout [guess].
/// </summary>
/// <param name="Targets">The characters healed, as object handles (see <see cref="NetHit"/>).</param>
/// <param name="ItemSlot">The used item's index in the healer's carried loadout [guess].</param>
public sealed record NetHeal(IReadOnlyList<uint> Targets, byte ItemSlot)
{
    /// <summary>The most targets the client's demarshal keeps.</summary>
    public const int MaxTargets = 16;

    public static NetHeal Read(ZipperBitReader reader)
    {
        int count = reader.ReadU16();
        List<uint> targets = [];
        for (int i = 0; i < count; i++)
            targets.Add(reader.ReadU32());
        return new NetHeal(targets, reader.ReadU8());
    }
}

/// <summary>
/// NetMessageKillSelf (1.00 0x215, 2.12 0x227): the player chose to die
/// (the pause menu's suicide, or giving up while downed). Marshal 2.12 0x1114c0: one u32, the
/// character's object handle (0x03800000 for character 0, live) [C].
/// </summary>
public sealed record NetKillSelf(uint Character)
{
    public static NetKillSelf Read(ZipperBitReader reader) => new(reader.ReadU32());
}

/// <summary>
/// NetMessageResuscitate (1.00 0x21C, 2.12 0x22E): a medic revives a downed
/// teammate. Marshal 2.12 0x1114c0 (the same as KillSelf's): one u32, the
/// patient's object handle [C]. Zipper's server handles it in
/// SimCharacter::RecvMessageResuscitate (1.00 0x7cea58, "doc: 0x%x, patient
/// 0x%x").
/// </summary>
public sealed record NetResuscitate(uint Patient)
{
    public static NetResuscitate Read(ZipperBitReader reader) => new(reader.ReadU32());
}
