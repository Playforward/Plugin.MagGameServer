namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// MagNetObjectSquad (object type 8). Fields in wire order, as read from a
/// running client's field registry (tools/re/gdbpeek.py --fields=8):
/// <list type="number">
/// <item>bool active, u16 owner (every NetObject)</item>
/// <item>8 × u16 at +0xfc.. (stride 0x34): the member slots, by count (MAG squads are 8)</item>
/// <item>3 × u16 (+0x29c, +0x2d0, +0x304), u32 (+0x338), Vector markup (+0x3a0), bool (+0x370)</item>
/// <item>1.00: 6 × MagNetAbilityData, then u16, u16, char, u16 (that read was 1.00's: gdbpeek's
/// IMPL_PTR is 1.00's). 2.12 (registration 0x71e118, names from the strings it passes) [C]: u32
/// +0x430 (the platoon order), then 8 × MagNetAbilityData "AbilityData" (+0x470, stride 0xa0, one per
/// MagAbilityType 1..8), u16 "activeTypesMask" (+0x970, value +0x98a, setter 0x71d470), u16
/// "availableTypesMask" (+0x9a4; the in-client server never sets it), s8 (+0xa0c), u16
/// "spawnMembers" (+0x9d8, value +0x9f2: a nibble per member group, 0x71c860)</item>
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

    /// <summary>
    /// The squad's leader, a character index, in the u16 at +0x29c (2.12:
    /// value +0x2b6, getter 0x3bc630; 0x6cf498 reads it back as the handle
    /// 0x03800000 | index, the server's squad-leader check) [C]; null leaves it.
    /// </summary>
    public ushort? Leader { get; set; }

    /// <summary>
    /// The squad leader's mark (an object handle: an objective 0x0D800000 |
    /// index, or a vehicle), the u32 at +0x338 (2.12: value +0x354, setter
    /// 0x3bbba8, written from the squad's tag by 0x6d18a0) [C]. 0xFFFFFFFF clears; null leaves it.
    /// </summary>
    public uint? Tag { get; set; }

    /// <summary>
    /// The platoon leader's order to this squad, the u32 at +0x430 (2.12 only:
    /// value +0x44c, setter 0x3bc714, set by the FRAGO handler 0x752570) [C].
    /// Between it and the mark lie a Vector and two bools, left unchanged
    /// (their meaning is not read). Written only when <see cref="HasPlatoonFrago"/>.
    /// </summary>
    public uint? PlatoonFrago { get; set; }

    /// <summary>The build has the platoon order field (2.12; 1.00 has no NetMessageSquadPlatoonFrago).</summary>
    public bool HasPlatoonFrago { get; set; }

    /// <summary>
    /// 2.12's ability slots to write, by slot (MagAbilityType − 1); the others
    /// are left unchanged. Written only with <see cref="HasPlatoonFrago"/>.
    /// </summary>
    public IReadOnlyDictionary<int, AbilityData> Abilities { get; set; } = new Dictionary<int, AbilityData>();

    /// <summary>
    /// 2.12's "activeTypesMask": bit type − 1 for each ability running. The
    /// client's squad update (0x7b158) runs an ability on that client when its
    /// bit is set and its slot has just changed (0x79360 → 0x36cfd4) [C]; null leaves it.
    /// </summary>
    public ushort? ActiveTypes { get; set; }

    private bool HasAbilities => HasPlatoonFrago && (Abilities.Count > 0 || ActiveTypes is not null);

    /// <summary>
    /// Sends active and owner, which creates the squad on a client that does
    /// not have it. False leaves them unchanged: active arriving true on a
    /// live squad re-creates its MagGameSquad entity (2.12 DeMarshalPacket
    /// 0x140a6c → 0x1411d0), whose strike-callout manager then has no
    /// platoon until the platoon entity is created again, and the next
    /// announcement for that squad crashes the client (0x45610). See
    /// ClientSwitches.SquadsCreatedOnce.
    /// </summary>
    public bool Create { get; set; } = true;

    public void Write(FieldWriter fields)
    {
        if (Create)
        {
            fields.Bool(true);                          // active
            fields.U16(FieldUpdateHeader.ServerPeer);   // owner
        }
        else
        {
            fields.Unchanged();
            fields.Unchanged();
        }
        bool more = SpawnPoint is not null || Leader is not null || Tag is not null || (HasPlatoonFrago && PlatoonFrago is not null) || HasAbilities;
        if (!more)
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
        Optional(fields, Leader);                   // u16 +0x29c: the leader's character index
        Optional(fields, SpawnPoint);               // u16 +0x2d0: the spawn point
        if (Tag is null && !(HasPlatoonFrago && PlatoonFrago is not null) && !HasAbilities)
            return;
        fields.Unchanged();                         // u16 +0x304 (value +0x31e; not read)
        if (Tag is { } tag)                         // u32 +0x338: the squad leader's mark
            fields.U32(tag);
        else
            fields.Unchanged();
        if (!HasPlatoonFrago || (PlatoonFrago is null && !HasAbilities))
            return;
        fields.Unchanged();                         // Vector markup (not read)
        fields.Unchanged();                         // bool (not read)
        fields.Unchanged();                         // bool (2.12; not read)
        if (PlatoonFrago is { } frago)              // u32 +0x430: the platoon leader's order
            fields.U32(frago);
        else
            fields.Unchanged();
        if (!HasAbilities)
            return;
        for (int slot = 0; slot < AbilityData.Slots; slot++)
        {
            if (Abilities.TryGetValue(slot, out AbilityData ability))
                fields.Value(ability.Write);        // MagNetAbilityData, type slot + 1
            else
                fields.Unchanged();
        }
        if (ActiveTypes is { } active)              // u16 +0x970 "activeTypesMask"
            fields.U16(active);
        // availableTypesMask, s8 and spawnMembers follow (not written: the object is written truncated).
    }

    private static void Optional(FieldWriter fields, ushort? value)
    {
        if (value is { } v)
            fields.U16(v);
        else
            fields.Unchanged();
    }
}
