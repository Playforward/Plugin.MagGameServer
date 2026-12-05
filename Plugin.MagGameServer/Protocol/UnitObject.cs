namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// MagNetObjectPlatoon (2.12 type 11, 12 slots) and NetObjectCompany (type
/// 12, 3 slots): the objects that carry who leads a platoon and who is the
/// OIC. Fields in wire order, read from their registrations in 2.12
/// (MagNetObjectPlatoon vtable 0x15722f8 slot 5 = 0x71ac1c, NetObjectCompany
/// 0x1572568 slot 5 = 0x72127c; field names are the strings each registration
/// passes) [C]:
/// <list type="table">
/// <item><term>Platoon</term><description>active, owner (NetObject, 0x143b2c);
/// 8 × MagNetAbilityData "AbilityData0..7" (+0x100, stride 0xa0); u16
/// "leader" (+0x600, value +0x61a, default 0xffff, getter 0x7195f0, setter
/// 0x719750); u16 "enabledAbilityMask" (+0x634, default 0xffff); u16
/// "activeTypesMask" (+0x668); u16 "availableTypesMask" (+0x69c); s8 (+0x6d0,
/// value +0x6e9, set by the in-client server's platoon from a ratio, 0x75705c)</description></item>
/// <item><term>Company</term><description>active, owner; 9 × MagNetAbilityData
/// "abilityData" (+0x100, stride 0xa0); u16 "leader" (+0x6a0, value +0x6ba,
/// getter 0x71fe58, setter 0x71ffa0); u16 "activeTypesMask" (+0x6d4); u16
/// "availableTypesMask" (+0x708); s8 (+0x73c, value +0x755)</description></item>
/// </list>
/// The u16 registrations go through 0xd1d558, the helper that registers
/// NetObjectCharacter's u16 update_rate. The leader is a character index:
/// the client's leadership level for a character (0x714c10, and the
/// scoreboard's 0xb1868 via 0xb2648) is 1 if its squad's leader (squad
/// +0x29c) is the character's index (+0x74), 2 if platoon[squad &gt;&gt; 2]'s
/// leader is, and 4 (scoreboard: 3) if company[squad &gt;&gt; 4]'s is, each only
/// when that object's slot is live; the in-client server reads it back as the
/// handle 0x03800000 | index (0x756410, 0x75abc4), 0xffff meaning none [C].
/// The platoon's ability slots (slot n = MagAbilityType n + 1) and its
/// activeTypesMask work as the squad's do (<see cref="SquadObject.ActiveTypes"/>):
/// the client's platoon update (0x78434) runs an ability whose bit is newly
/// set and whose slot just changed [C]. The leader is written when given; the
/// company's ability data (its strategic assets) and masks are left unchanged.
/// </summary>
public sealed class UnitObject
{
    public const string PlatoonClass = NetObjectTypes.PlatoonClass;
    public const string CompanyClass = NetObjectTypes.CompanyClass;

    /// <summary>No leader (the field's default; the client reads it back as no handle).</summary>
    public const ushort NoLeader = 0xffff;

    /// <summary>The net index: a platoon is squad / 4, a company squad / 16 (the team).</summary>
    public ushort Index { get; init; }

    /// <summary>The MagNetAbilityData fields before the leader: 8 for a platoon, 9 for a company.</summary>
    public int AbilitySlots { get; init; }

    /// <summary>The fields after the leader: the platoon's three masks and s8, the company's two masks and s8.</summary>
    public int FieldsAfterLeader { get; init; }

    /// <summary>The leader's character index, or <see cref="NoLeader"/>; null leaves it.</summary>
    public ushort? Leader { get; init; } = NoLeader;

    /// <summary>Platoon only: ability slots to write, by slot (MagAbilityType − 1); the rest are left unchanged.</summary>
    public IReadOnlyDictionary<int, AbilityData> Abilities { get; init; } = new Dictionary<int, AbilityData>();

    /// <summary>Platoon only: "activeTypesMask" (bit type − 1 per running ability); null leaves it.</summary>
    public ushort? ActiveTypes { get; init; }

    /// <summary>
    /// Sends active and owner, which creates the object on a client that does
    /// not have it. Later updates leave them unchanged: active arriving true
    /// on a live object re-creates its entity (DeMarshalPacket 0x18604c).
    /// </summary>
    public bool Create { get; init; }

    /// <summary>2.12's platoon, by the platoon's net index (squad / 4).</summary>
    public static UnitObject Platoon(ushort index, ushort leader, bool create) =>
        new() { Index = index, AbilitySlots = 8, FieldsAfterLeader = 4, Leader = leader, Create = create };

    /// <summary>2.12's platoon with ability slots and its activeTypesMask; the leader only when given.</summary>
    public static UnitObject PlatoonAbilities(ushort index, ushort? leader, bool create, IReadOnlyDictionary<int, AbilityData> slots, ushort? active) =>
        new() { Index = index, AbilitySlots = 8, FieldsAfterLeader = 4, Leader = leader, Create = create, Abilities = slots, ActiveTypes = active };

    /// <summary>2.12's company, by its net index (the team).</summary>
    public static UnitObject Company(ushort index, ushort leader, bool create) =>
        new() { Index = index, AbilitySlots = 9, FieldsAfterLeader = 3, Leader = leader, Create = create };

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
        for (int i = 0; i < AbilitySlots; i++)
        {
            if (Abilities.TryGetValue(i, out AbilityData ability))
                fields.Value(ability.Write);            // MagNetAbilityData, type i + 1
            else
                fields.Unchanged();
        }
        if (Leader is { } leader)
            fields.U16(leader);                         // u16 "leader": a character index
        else
            fields.Unchanged();
        for (int i = 0; i < FieldsAfterLeader; i++)
        {
            if (i == 1 && FieldsAfterLeader == 4 && ActiveTypes is { } active)
                fields.U16(active);                     // platoon: enabledAbilityMask, then u16 "activeTypesMask"
            else
                fields.Unchanged();                     // masks, s8
        }
    }
}
