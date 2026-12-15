using System.Numerics;
using BotBrain.Protocol;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// 2.12's command-ability data (MagNetAbilityData, NetMessageCommandAbility,
/// the squad's and platoon's ability slots and masks), the soldier's
/// NetDataMagInfo and skills on the character's create, and the leadership
/// aura (PROTOCOL.md, "Command abilities" and "NetDataMagInfo").
/// </summary>
public sealed class LeaderAbilityWireTests
{
    private static CharacterFields Fields212 => TestTypes.Patch212Fields;

    private static float F(ZipperBitReader r) => BitConverter.Int32BitsToSingle((int)r.ReadU32());

    /// <summary>MagNetAbilityData: x, y, z as raw floats, u16 squad, u32 start time, bool request, u32 handle (writer 0x70db50) — 177 bits.</summary>
    [Fact]
    public void Ability_data_is_three_floats_u16_u32_bool_u32()
    {
        ZipperBitWriter w = new();
        new AbilityData(new Vector3(100.5f, 20f, -30.25f), 7, 123456).Write(w);
        Assert.Equal(177, w.BitLength);
        ZipperBitReader r = new(w.ToArray());
        Assert.Equal((100.5f, 20f, -30.25f), (F(r), F(r), F(r)));
        Assert.Equal(7, r.ReadU16());
        Assert.Equal(123456u, r.ReadU32());
        Assert.False(r.ReadBool());
        Assert.Equal(uint.MaxValue, r.ReadU32());
        Assert.Equal(new AbilityData(new Vector3(1, 2, 3), 4, 5, true, 6), RoundTrip(new AbilityData(new Vector3(1, 2, 3), 4, 5, true, 6)));
    }

    private static AbilityData RoundTrip(AbilityData a)
    {
        ZipperBitWriter w = new();
        a.Write(w);
        return AbilityData.Read(new ZipperBitReader(w.ToArray()));
    }

    /// <summary>NetMessageCommandAbility's body (marshal 0x712afc): u16 squad, u16 type, 3 floats, u32, u32.</summary>
    [Fact]
    public void A_command_ability_request_reads_squad_type_and_target()
    {
        ZipperBitWriter w = new();
        new NetCommandAbility(5, 2, new Vector3(10, 20, 30), 0, uint.MaxValue).Write(w);
        byte[] body = w.ToArray();
        Assert.Equal(24, body.Length);
        NetCommandAbility? read = NetCommandAbility.Read(new ZipperBitReader(body), body.Length);
        Assert.Equal(new NetCommandAbility(5, 2, new Vector3(10, 20, 30), 0, uint.MaxValue), read);
        Assert.Null(NetCommandAbility.Read(new ZipperBitReader(body), 20));
    }

    /// <summary>
    /// A squad's ability update: everything before the abilities unchanged
    /// (the order too), then the 8 slots with only the used one written, then
    /// activeTypesMask; nothing after it (the object is written truncated).
    /// </summary>
    [Fact]
    public void A_squad_ability_goes_in_slot_type_minus_one_with_its_active_bit()
    {
        SquadObject squad = new()
        {
            Index = 3, HasPlatoonFrago = true, ActiveTypes = 1 << 1,
            Abilities = new Dictionary<int, AbilityData> { [1] = new(new Vector3(1, 2, 3), 3, 99) },
        };
        ZipperBitWriter w = new();
        squad.Write(new FieldWriter(w));
        ZipperBitReader r = new(w.ToArray());
        Assert.True(r.ReadBool()); Assert.True(r.ReadBool());           // active
        Assert.True(r.ReadBool()); r.ReadU16();                         // owner
        for (int i = 0; i < SquadObject.MemberSlots + 3 + 1 + 3 + 1; i++)
            Assert.False(r.ReadBool());                                 // members, 3 u16, mark, Vector, 2 bools, the order: unchanged
        Assert.False(r.ReadBool());                                     // slot 0 (cluster bombs)
        Assert.True(r.ReadBool());                                      // slot 1: mortar barrage
        Assert.Equal(new AbilityData(new Vector3(1, 2, 3), 3, 99), AbilityData.Read(r));
        for (int i = 2; i < AbilityData.Slots; i++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool());
        Assert.Equal(2, r.ReadU16());                                   // activeTypesMask
        Assert.True(r.BitsLeft < 8);                                    // nothing after the mask
    }

    /// <summary>A squad sent for its leader or mark carries no ability slots (a re-sent changed slot would re-run the strike on every client).</summary>
    [Fact]
    public void A_squad_sent_for_its_mark_leaves_the_ability_slots_alone()
    {
        SquadObject squad = new() { Index = 3, HasPlatoonFrago = true, Leader = 9, Tag = 0x0D800001 };
        ZipperBitWriter w = new();
        squad.Write(new FieldWriter(w));
        int expected = 3 + 16 + SquadObject.MemberSlots + (1 + 16) + 1 + 1 + (1 + 32); // active, owner, members, leader, spawn, u16, mark
        Assert.Equal(expected, w.BitLength);
    }

    /// <summary>
    /// A squad already on a client is sent with active and owner unchanged:
    /// active arriving true on a live squad re-creates its entity, emptying the
    /// platoon in its strike callout (2.12 0x140a6c, 0x44f78), and the next
    /// announcement for it crashes the client (0x45610). The rest is written as before.
    /// </summary>
    [Fact]
    public void A_squad_already_created_leaves_active_and_owner_alone()
    {
        SquadObject Squad(bool create) => new() { Index = 3, HasPlatoonFrago = true, Leader = 9, Tag = 0x0D800001, Create = create };
        ZipperBitWriter created = new(), again = new();
        Squad(true).Write(new FieldWriter(created));
        Squad(false).Write(new FieldWriter(again));
        Assert.Equal(created.BitLength - 1 - 16, again.BitLength);     // active's value bit and owner's 16 gone
        ZipperBitReader r = new(again.ToArray());
        Assert.False(r.ReadBool());                                     // active unchanged
        Assert.False(r.ReadBool());                                     // owner unchanged
        for (int i = 0; i < SquadObject.MemberSlots; i++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool());
        Assert.Equal(9, r.ReadU16());                                   // the leader, as before
    }

    /// <summary>
    /// Which clients may be told of a squad's ability (ClientSwitches.SquadsCreatedOnce):
    /// only those where the squad was created before its platoon, so that the
    /// platoon's init gave the squad's strike callout its platoon (0x762c8 →
    /// 0x7582c → 0x79854). A squad created after its platoon, or one whose
    /// platoon was never sent, would crash that client. Sending a squad again
    /// does not create it again.
    /// </summary>
    [Fact]
    public void A_squad_ability_goes_only_to_clients_that_made_the_squad_before_its_platoon()
    {
        MagGameComponent.GameLeaders leaders = new();
        MagReservation early = Viewer(1), late = Viewer(2), noPlatoon = Viewer(3);
        const int squadKey = 9 << 16 | 21, platoonKey = 11 << 16 | 5;

        Assert.True(MagGameComponent.NoteCreated(leaders, early, squadKey, platoonKey, 21));    // created: active and owner go
        Assert.False(MagGameComponent.NoteCreated(leaders, early, squadKey, platoonKey, 21));   // sent again: left alone
        leaders.Created.GetOrCreateValue(early).Add(platoonKey);                               // then its platoon (SendUnits)
        Assert.True(MagGameComponent.SquadCalloutReady(leaders, early, squadKey, platoonKey, 21));

        leaders.Created.GetOrCreateValue(late).Add(platoonKey);                                // the platoon first
        Assert.True(MagGameComponent.NoteCreated(leaders, late, squadKey, platoonKey, 21));
        Assert.False(MagGameComponent.SquadCalloutReady(leaders, late, squadKey, platoonKey, 21));

        Assert.True(MagGameComponent.NoteCreated(leaders, noPlatoon, squadKey, platoonKey, 21));
        Assert.False(MagGameComponent.SquadCalloutReady(leaders, noPlatoon, squadKey, platoonKey, 21));
        Assert.False(MagGameComponent.SquadCalloutReady(leaders, early, squadKey, null, 21));  // a build without platoons
    }

    /// <summary>
    /// ClientSwitches.AllSquadsAtClaim: a claiming client is sent every squad
    /// of the game, its own first, each once, so no squad is first created
    /// there later (during its loading, when a squad misses its platoon's
    /// LevelLoaded and an announcement for it crashes the client, 0x45750).
    /// </summary>
    [Fact]
    public void A_claim_creates_every_squad_of_the_game_own_first()
    {
        List<ushort> two = [.. MagGameComponent.ClaimSquads(2, 16, 20)];
        Assert.Equal(20, two[0]);
        Assert.Equal(32, two.Count);
        Assert.Equal(Enumerable.Range(0, 32).Select(i => (ushort)i), two.Order());

        List<ushort> three = [.. MagGameComponent.ClaimSquads(3, 16, 0)];  // Escalation: 48, the client's MagGameSquad pool
        Assert.Equal(48, three.Count);
        Assert.Equal(48, three.Distinct().Count());
    }

    /// <summary>And every platoon and company, the empty ones too: 4 squads to a platoon, 16 to a company.</summary>
    [Fact]
    public void A_claim_creates_every_platoon_and_company()
    {
        Assert.Equal(Enumerable.Range(0, 8).Select(i => (ushort)i), MagGameComponent.UnitIndexes(2, 16, 4));
        Assert.Equal(Enumerable.Range(0, 12).Select(i => (ushort)i), MagGameComponent.UnitIndexes(3, 16, 4));  // the client's 12 MagClientPlatoon slots
        Assert.Equal([(ushort)0, (ushort)1], MagGameComponent.UnitIndexes(2, 16, 16));
    }

    private static MagReservation Viewer(int n) =>
        new($"p-{n}", n + 1, $"P{n}", 1, 0, DateTime.MaxValue, 0) { Game = null!, Team = 0, SquadIndex = 0, CharacterCreated = true, ClientIndex = (ushort)n };

    /// <summary>A platoon's ability: its 8 slots, the leader left alone, enabledAbilityMask left, then activeTypesMask.</summary>
    [Fact]
    public void A_platoon_ability_writes_its_slot_and_active_mask()
    {
        UnitObject platoon = UnitObject.PlatoonAbilities(2, null, false,
            new Dictionary<int, AbilityData> { [5] = new(new Vector3(4, 5, 6), 8, 1000) }, 1 << 5);
        ZipperBitWriter w = new();
        platoon.Write(new FieldWriter(w));
        ZipperBitReader r = new(w.ToArray());
        Assert.False(r.ReadBool()); Assert.False(r.ReadBool());        // active, owner unchanged
        for (int i = 0; i < 5; i++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool());                                      // slot 5: gas
        Assert.Equal(new AbilityData(new Vector3(4, 5, 6), 8, 1000), AbilityData.Read(r));
        Assert.False(r.ReadBool()); Assert.False(r.ReadBool());        // slots 6, 7
        Assert.False(r.ReadBool());                                     // leader unchanged
        Assert.False(r.ReadBool());                                     // enabledAbilityMask
        Assert.True(r.ReadBool());
        Assert.Equal(1 << 5, r.ReadU16());                              // activeTypesMask
        Assert.False(r.ReadBool()); Assert.False(r.ReadBool());        // availableTypesMask, s8
    }

    /// <summary>NetDataMagInfo: eight bytes, the level second and the specialty fourth (builder 0x715690).</summary>
    [Fact]
    public void Mag_info_is_eight_bytes_in_builder_order()
    {
        ZipperBitWriter w = new();
        new MagInfo(1, 42, 3, 0, 5, 6, 2, 0x80).Write(w);
        Assert.Equal(Convert.FromHexString("012A030005060280"), w.ToArray());
    }

    /// <summary>2.12's character create carries the soldier's NetDataMagInfo (field 19) and skills (field 21), so other clients build the soldier with them.</summary>
    [Fact]
    public void A_212_character_is_created_with_its_mag_info_and_skills()
    {
        CharacterFields layout = Fields212;
        Assert.Equal(19, layout.MagInfo);
        Assert.Equal(20, layout.InheritedLeadership);
        Assert.Equal(21, layout.Skills);
        MagCharacter soldier = new() { Name = "Medic", Level = 42, SkillSpecialty = 0, HeadId = 3, VoiceId = 1, VeteranLevel = 1 };
        soldier.Skills[2] = 0x8000_0001;
        CharacterObject character = new()
        {
            Index = 7, Layout = layout, Info = new CharacterInfo(0, 22, "Medic", 1) { TeamBits = 2, ClientIndex = 7 },
            Soldier = MagGameComponent.MagInfoOf(soldier), Skills = soldier.Skills,
        };
        ZipperBitWriter w = new();
        character.WriteCreate(new FieldWriter(w));
        ZipperBitReader r = new(w.ToArray());
        Assert.True(r.ReadBool()); Assert.True(r.ReadBool());           // active
        Assert.True(r.ReadBool()); r.ReadU16();                         // owner
        Assert.False(r.ReadBool());                                     // field 2
        Assert.True(r.ReadBool());                                      // the info
        r.ReadBits(2); r.ReadU8(); r.ReadU8(); r.ReadString(); r.ReadU16(); r.ReadU16(); r.ReadU32(); r.ReadBytes(36);
        for (int i = 4; i < 19; i++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool());                                      // NetDataMagInfo
        Assert.Equal(new byte[] { 0, 42, 0, 0, 3, 1, 1, 0 }, r.ReadBytes(8));
        Assert.False(r.ReadBool());                                     // field 20: the aura, left
        Assert.True(r.ReadBool());                                      // the skills
        Assert.Equal([0u, 0u, 0x8000_0001u, 0u, 0u], Enumerable.Range(0, 5).Select(_ => r.ReadU32()));
        Assert.False(r.ReadBool());                                     // field 22
    }

    /// <summary>1.00 registers the same NetDataMagInfo members (field 18) [C], but only 2.12's are read; the server sends it to 2.12 only, and a character without it is created as before.</summary>
    [Fact]
    public void Without_a_soldier_the_create_is_as_before()
    {
        Assert.Equal(18, TestTypes.RetailFields.MagInfo);
        CharacterFields layout = Fields212;
        CharacterObject plain = new() { Layout = layout, Info = new CharacterInfo(0, 22, "A", 0) { TeamBits = 2, ClientIndex = 1 } };
        ZipperBitWriter w = new();
        plain.WriteCreate(new FieldWriter(w));
        ZipperBitReader r = new(w.ToArray());
        r.ReadBits(2 + 17 + 1 + 1);
        r.ReadBits(2); r.ReadU8(); r.ReadU8(); r.ReadString(); r.ReadU16(); r.ReadU16(); r.ReadU32(); r.ReadBytes(36);
        for (int i = 4; i < layout.Count; i++)
            Assert.False(r.ReadBool());
    }

    /// <summary>The aura: the highest leader alive within 30 m; nobody near gives 0, a dead member 0.</summary>
    [Fact]
    public void Members_near_their_leaders_inherit_the_highest_level()
    {
        static MagReservation At(float x, bool alive = true) => new("a", 1, "a", 1, 0, DateTime.MaxValue, 0) { Game = null!, Alive = alive, Position = new Vector3(x, 0, 0) };
        MagReservation member = At(0), sl = At(10), pl = At(25), oic = At(40);
        Assert.Equal(2, MagGameComponent.InheritedLevel(member, sl, pl, oic));
        Assert.Equal(1, MagGameComponent.InheritedLevel(member, sl, At(31), oic));
        Assert.Equal(3, MagGameComponent.InheritedLevel(member, sl, pl, At(29)));
        Assert.Equal(0, MagGameComponent.InheritedLevel(member, At(10, alive: false), null, null));
        Assert.Equal(0, MagGameComponent.InheritedLevel(At(0, alive: false), sl, pl, oic));
        Assert.Equal(1, MagGameComponent.InheritedLevel(sl, sl, null, null)); // a leader near itself [guess]
    }

    /// <summary>Strike and reveal abilities carry 2.12's numbers: cooldowns and delays from the tables, the UAV's 60 s over 50 m.</summary>
    [Fact]
    public void Abilities_carry_the_212_tables_numbers()
    {
        List<MagGameComponent.LeaderAbility> a0 = MagGameComponent.AbilitiesFor(MagGameTypes.Acquisition, 0), a1 = MagGameComponent.AbilitiesFor(MagGameTypes.Acquisition, 1);
        MagGameComponent.LeaderAbility uav = a0.Single(a => a.Label == "recon UAV"), mortar = a1.Single(a => a.Label == "mortar barrage");
        Assert.Equal(("reveal", 180f, 11f, 60f, 50f), (uav.Effect, uav.CooldownS, uav.DelayS, uav.DurationS, uav.RadiusM));
        Assert.Equal(("strike", 300f, 9f, 7.5f, 30f, 150f), (mortar.Effect, mortar.CooldownS, mortar.DelayS, mortar.DurationS, mortar.RadiusM, mortar.Damage));
        Assert.Equal(MagGameComponent.AbilityBase + 2 + 2, mortar.Id);
        Assert.Equal(Ranks.SquadLeader, mortar.Rank);
    }
}
