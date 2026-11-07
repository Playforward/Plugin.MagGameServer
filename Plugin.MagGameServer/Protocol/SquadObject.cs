namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// MagNetObjectSquad (object type 8). Fields in wire order, as read from a
/// running client's field registry (tools/re/gdbpeek.py --fields=8):
/// <list type="number">
/// <item>bool active, u16 owner (every NetObject)</item>
/// <item>8 × u16 at +0xfc.. (stride 0x34): the member slots, by count (MAG squads are 8)</item>
/// <item>3 × u16 (+0x29c, +0x2d0, +0x304), u32 (+0x338), Vector markup (+0x3a0), bool (+0x370)</item>
/// <item>6 × MagNetAbilityData, then u16, u16, char, u16</item>
/// </list>
/// Only the start is decoded, so it is written truncated and has to be the
/// last object of its update.
/// </summary>
/// <remarks>
/// The loading screen (GameState_Joining) waits for the local player's
/// character to be in a live squad: 0x5dd7a4 reads the squad index from the
/// character's NetDataCharacterInfo and checks this array's live bit.
/// What a member slot holds (character index or client index) is a guess.
/// </remarks>
public sealed class SquadObject
{
    public ushort Index { get; init; }

    /// <summary>The member slots MagNetObjectSquad registers (8 u16 at +0xfc, stride 0x34).</summary>
    public const int MemberSlots = 8;

    /// <summary>
    /// The members' character indexes, in slot order [guess: a slot holds a
    /// character index]; slots past the last member are left unchanged.
    /// </summary>
    public IReadOnlyList<ushort> Members { get; init; } = [];

    /// <summary>
    /// The squad's spawn point (the second u16 after the member slots, +0x2d0,
    /// value +0x2ea; getter 1.00 0x436660), or null to leave it. The client's
    /// deploy screen defaults to it: GameSquad's update (0x523654, "Changing
    /// Spawnpoint index (game_object_squad.cpp) from %d to %d") moves the
    /// player's pick along when it changes and sends CharacterSpawnSelection,
    /// and the squad's spawn options (Insertion, Alternate, Forward) and
    /// objective list hang off it ("squad %d has no associated spawn point",
    /// 0x5071b0) [C]. Never sent until 2026-11-02, it read 0 on every client,
    /// so every player of either team picked spawn point 0.
    /// </summary>
    public ushort? SpawnPoint { get; init; }

    public void Write(FieldWriter fields)
    {
        fields.Bool(true);                          // active
        fields.U16(FieldUpdateHeader.ServerPeer);   // owner
        if (SpawnPoint is not { } spawnPoint)
        {
            foreach (ushort member in Members.Take(MemberSlots))
                fields.U16(member);                 // member slots
            return;
        }
        for (int slot = 0; slot < MemberSlots; slot++)
        {
            if (slot < Members.Count)
                fields.U16(Members[slot]);
            else
                fields.Unchanged();
        }
        fields.Unchanged();                         // u16 +0x29c (getter 0x436668)
        fields.U16(spawnPoint);                     // u16 +0x2d0: the spawn point
    }
}
