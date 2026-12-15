using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Tests;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Zipper;

using static Plugin.MagGameServer.Tests.TestTypes;
namespace Plugin.MagGameServer.Tests;

/// <summary>Bit layouts of replicated values, as the client's readers take them (docs/PROTOCOL.md).</summary>
public sealed class ReplicationEncodingTests
{
    [Fact]
    public void Position_is_fixed_point_11_5_with_a_signed_y()
    {
        ZipperBitWriter writer = new();
        new SpawnPosition(1000.5f, -12.25f, 3.03125f).Write(writer);
        ZipperBitReader reader = new(writer.ToArray());

        Assert.Equal(1000ul, reader.ReadBits(11));  // x
        Assert.Equal(16ul, reader.ReadBits(5));     // .5
        Assert.True(reader.ReadBool());             // y negative
        Assert.Equal(12ul, reader.ReadBits(11));
        Assert.Equal(8ul, reader.ReadBits(5));      // .25
        Assert.Equal(3ul, reader.ReadBits(11));     // z
        Assert.Equal(1ul, reader.ReadBits(5));      // 1/32
    }
}

/// <summary>The spawn table generated from the disc's level files.</summary>
public sealed class SpawnPointTableTests
{
    [Fact]
    public void Every_level_has_spawn_points_and_raven_matches_the_live_read()
    {
        foreach (string level in new[] { "mag_raven_sup_final", "mag_valour_sup_final", "mag_sver_sup_final", "mag_baku_final", "mag_training_valor_final" })
            Assert.True(Battle.SpawnPoints.Count(level) > 0, level);

        // Read from a running client (entity type 0x23, slot 0) on 2026-10-25.
        SpawnPosition? first = Battle.SpawnPoints.Find("mag_raven_sup_final", 0);
        Assert.NotNull(first);
        Assert.Equal(305.69f, first.Value.X, 0.01f);
        Assert.Equal(161.72f, first.Value.Y, 0.01f);
        Assert.Equal(99.77f, first.Value.Z, 0.01f);
    }
}

public sealed class RespawnTests
{
    /// <summary>
    /// A respawn changes fields 4–9 together (state, position, pitch, yaw,
    /// damage model, the event), so they share the event's seqno.
    /// </summary>
    [Fact]
    public void Respawn_changes_fields_4_to_9_in_one_update()
    {
        ZipperBitWriter writer = new();
        CharacterSpawn spawn = new(Basic, new SpawnPosition(1, 2, 3), CharacterSpawn.PitchByte(0), CharacterSpawn.YawOf(180), new DamageModel(100));
        CharacterObject.WriteRespawn(new FieldWriter(writer), RetailFields, spawn);
        ZipperBitReader reader = new(writer.ToArray());

        for (int i = 0; i < 4; i++)
            Assert.False(reader.ReadBool());                    // active, owner, u16, info
        Assert.True(reader.ReadBool());                         // 4 state
        Assert.Equal(1, reader.ReadU8());
        Assert.Equal(0u, reader.ReadBits(24));
        Assert.True(reader.ReadBool());                         // 5 position
        Assert.Equal(1ul, reader.ReadBits(11)); reader.ReadBits(5);
        Assert.False(reader.ReadBool()); Assert.Equal(2ul, reader.ReadBits(11)); reader.ReadBits(5);
        Assert.Equal(3ul, reader.ReadBits(11)); reader.ReadBits(5);
        Assert.True(reader.ReadBool()); Assert.Equal(128, reader.ReadU8());     // 6 pitch: level
        Assert.True(reader.ReadBool()); Assert.Equal(512ul, reader.ReadBits(10)); // 7 yaw: half a turn
        Assert.True(reader.ReadBool());                         // 8 damage model
        Assert.Equal(0, reader.ReadU8());
        Assert.Equal(400, reader.ReadU16());                    // health 100 in quarter points
        for (int i = 0; i < 3; i++)
            Assert.Equal(0u, reader.ReadU32());                 // +4, +8, +0xc
        Assert.True(reader.ReadBool());                         // 9 respawn event, no value
        for (int field = RetailFields.Respawn + 1; field < RetailFields.Count; field++)
            Assert.False(reader.ReadBool());
        Assert.True(reader.BitsLeft < 8);
    }

    /// <summary>Field 7 is 1024ths of a turn; headings wrap into 0..1023.</summary>
    [Theory]
    [InlineData(0f, 0)]
    [InlineData(90f, 256)]
    [InlineData(359.9f, 0)]
    [InlineData(360f, 0)]
    [InlineData(-90f, 768)]
    [InlineData(86.61f, 246)]
    public void Yaw_is_1024ths_of_a_turn(float degrees, int steps) =>
        Assert.Equal(steps, CharacterSpawn.YawOf(degrees));

    /// <summary>CharacterClassType MAG is 21 and MagTraining 22 in both builds (magenums.py; 1.00's to-string indexes value + 1).</summary>
    [Fact]
    public void Mag_class_numbers_come_from_the_client_enum()
    {
        foreach (var version in new[] { Plugin.Medius.Extensions.Mag.MagClientVersion.Retail, Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212 })
        {
            Battle.CharacterClasses classes = Battle.GameData.For(version).CharacterClasses;
            Assert.Equal((21, 22), (classes.Mag, classes.IdOf(Battle.CharacterClasses.MagTrainingName)));
        }
    }

    [Fact]
    public void Every_class_has_its_health_from_character_class_zpr()
    {
        foreach (int faction in new[] { GameLevels.Valor, GameLevels.Raven, GameLevels.Sver })
        {
            Battle.CharacterClasses classes = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail).CharacterClasses;
            Assert.Equal(100f, classes.Find(faction, classes.Mag)!.Health);
        }
    }

    /// <summary>Suppression's rules as gameproperties.zpr has them, and each PMC's exercise level.</summary>
    [Fact]
    public void Game_type_table_comes_from_gameproperties()
    {
        Battle.GameTypes table = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).GameTypes;
        Assert.Equal(25000u, table.StagingDelayMs);   // 2.12: m_stagingDelay 25 s
        Battle.GameTypeRules exercise = table.Find(MagGameTypes.Suppression)!;
        Assert.Equal(20000u, exercise.LevelOwnedBy(GameLevels.Valor)!.SpawnInterval(0));
        Assert.Equal(20000u, exercise.LevelOwnedBy(GameLevels.Valor)!.SpawnInitialDelay(1));
        Assert.Equal("mag_valour_sup_final", exercise.LevelOwnedBy(GameLevels.Valor)!.Level);
        Assert.Equal("mag_raven_sup_final", exercise.LevelOwnedBy(GameLevels.Raven)!.Level);
        Assert.Equal("mag_sver_sup_final", exercise.LevelOwnedBy(GameLevels.Sver)!.Level);
        Assert.Equal(35000u, table.Find(MagGameTypes.Sabotage)!.Levels[0].SpawnInitialDelay(0));
    }

    /// <summary>The first wave comes the initial delay after the start, then one every interval from when the wave ran.</summary>
    [Fact]
    public void Waves_follow_the_initial_delay_then_the_interval()
    {
        Battle.GameTypeRules sabotage = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).GameTypes.Find(MagGameTypes.Sabotage)!;
        Battle.MagGame game = new(1, sabotage, sabotage.LevelOwnedBy(GameLevels.Valor)!, GameLevels.Raven, GameLevels.Valor, startTime: 1000);
        Assert.Equal(36000u, game.NextWave(0));               // attackers: 35 s
        Assert.Equal(21000u, game.NextWave(1));               // defenders: 20 s

        Assert.Empty(game.AdvanceWaves(20999));
        Assert.Equal([1], game.AdvanceWaves(21000));
        Assert.Equal(41000u, game.NextWave(1));
        Assert.Equal([0], game.AdvanceWaves(36500));
        Assert.Equal(56500u, game.NextWave(0));
    }
}

public sealed class CorrectionAckTests
{
    /// <summary>The ack the client sent for fields 4–7 of character 0 from our update 0x13 (live, 2026-10-26).</summary>
    [Fact]
    public void Correction_ack_lists_update_object_and_field()
    {
        byte[] message = Convert.FromHexString("000904000000130000001203000004000000130000001203000005000000130000001203000006000000130000001203000007");
        ZipperBitReader reader = new(message);
        Assert.Equal(MagIds.Retail.CorrectionAck, reader.ReadU16());
        CorrectionAck ack = CorrectionAck.Read(reader);
        Assert.Equal(4, ack.Entries.Count);
        Assert.All(ack.Entries, e => { Assert.Equal(0x13u, e.Sequence); Assert.Equal(RetailTypes.Character, e.ObjectType); Assert.Equal(0, e.Index); });
        Assert.Equal(new byte[] { 4, 5, 6, 7 }, ack.Entries.Select(e => e.Field));
    }

    [Fact]
    public void State_update_changes_field_4_only()
    {
        ZipperBitWriter writer = new();
        CharacterObject.WriteState(new FieldWriter(writer), RetailFields, Basic);
        ZipperBitReader reader = new(writer.ToArray());
        for (int field = 0; field < RetailFields.Count; field++)
        {
            Assert.Equal(field == RetailFields.State, reader.ReadBool());
            if (field == RetailFields.State)
                Assert.Equal(0x01000000u, reader.ReadU32());   // +0 = 0, +1 = 1, then 0, 0, 0
        }
    }
}

public sealed class InventoryTests
{
    /// <summary>Raven's first default kit from character_class.zpr, with the Steyr AUG A3 (id 0x837: Black list, (2 &lt;&lt; 10) + index + 50) as primary.</summary>
    [Fact]
    public void Default_kits_come_from_character_class_and_item_list()
    {
        Battle.CharacterClasses classes = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail).CharacterClasses;
        Battle.CharacterClassInfo raven = classes.Find(GameLevels.Raven, classes.Mag)!;
        Assert.Equal(3, raven.DefaultLoadouts.Count);
        ushort[] kit = raven.DefaultLoadouts[0];
        Assert.Equal(Plugin.Medius.Extensions.Mag.MagLoadout.Slots, kit.Length);
        Assert.Equal(0x837, kit[0]);                       // ItemSlot Primary
        Assert.Equal(0x0, kit[5]);                         // ItemSlot Gear2: first_aid_pack, FactionTypeAll index 0
    }

    /// <summary>With an inventory the respawn changes fields 15–17 after the respawn event: five loadouts, the current one, the handle.</summary>
    [Fact]
    public void Respawn_with_inventory_writes_fields_15_to_17()
    {
        var empty = new Plugin.Medius.Extensions.Mag.MagLoadout();
        var carried = new Plugin.Medius.Extensions.Mag.MagLoadout();
        carried.Items[0] = 0x837;
        CharacterInventory inventory = new([empty, empty, empty, empty, empty], carried, new InventoryHandle(0, 0));
        CharacterSpawn spawn = new(Basic, new SpawnPosition(1, 2, 3), 128, 0, new DamageModel(100), inventory);

        ZipperBitWriter writer = new();
        CharacterObject.WriteRespawn(new FieldWriter(writer), RetailFields, spawn);
        ZipperBitReader reader = new(writer.ToArray());
        for (int i = 0; i < 4; i++) reader.ReadBool();
        reader.ReadBool(); reader.ReadU32();                                   // 4
        reader.ReadBool(); reader.ReadBits(16); reader.ReadBits(17); reader.ReadBits(16); // 5
        reader.ReadBool(); reader.ReadU8();                                    // 6
        reader.ReadBool(); reader.ReadBits(10);                                // 7
        reader.ReadBool(); reader.ReadBits(8 + 16 + 96);                       // 8
        Assert.True(reader.ReadBool());                                        // 9
        for (int field = 10; field < RetailFields.InventoryArray; field++)
            Assert.False(reader.ReadBool());
        Assert.True(reader.ReadBool());                                        // 15: five empty loadouts
        for (int loadout = 0; loadout < 5; loadout++)
        {
            reader.ReadU8();
            for (int slot = 0; slot < Plugin.Medius.Extensions.Mag.MagLoadout.Slots; slot++)
                Assert.False(reader.ReadBool());
        }
        Assert.True(reader.ReadBool());                                        // 16
        reader.ReadU8();
        Assert.True(reader.ReadBool()); Assert.Equal(0x837ul, reader.ReadBits(12));
        for (int slot = 1; slot < Plugin.Medius.Extensions.Mag.MagLoadout.Slots; slot++)
            Assert.False(reader.ReadBool());
        Assert.True(reader.ReadBool()); Assert.Equal(0, reader.ReadU16());    // 17 handle
        for (int field = RetailFields.InventoryHandle + 1; field < RetailFields.Count; field++)
            Assert.False(reader.ReadBool());
        Assert.True(reader.BitsLeft < 8);
    }
}

public sealed class CombatTests
{
    /// <summary>A throw as the client sent it (live, 2026-10-26).</summary>
    [Fact]
    public void Fire_grenade_reads_the_live_throw()
    {
        ZipperBitReader reader = new(Convert.FromHexString("0210439CF0964322043D433B42BFBDE2377200000000000000003F7E6EFA00000000389303E000000000047FFFFFFFFFC0E000000000000000"));
        Assert.Equal(MagIds.Retail.FireGrenade, reader.ReadU16());
        FireGrenade thrown = FireGrenade.Read(reader);
        Assert.Equal(313.88f, thrown.Position.X, 0.01f);
        Assert.Equal(162.02f, thrown.Position.Y, 0.01f);
        Assert.Equal(4, thrown.Slot);
        Assert.Equal(1f, thrown.Strength, 0.001f);
        Assert.Equal(0x03800000u, thrown.Owner);
        Assert.Equal(0, thrown.CharacterIndex);
        Assert.Equal(0, thrown.OwnerPeer);                              // the console was client 0 and made its own grenade
        Assert.True(thrown.ConsoleOwned);
        Assert.Equal(0, thrown.Pool);                                    // the first pool free at character 0
    }

    /// <summary>The client's own character update: position only (live, seqno 752).</summary>
    [Fact]
    public void Client_update_reads_the_character_position()
    {
        ZipperBitReader reader = new(Convert.FromHexString("0008000002F000000000000000008000A638280000248C013DD243F00000"));
        reader.ReadU16();
        ClientUpdate update = ClientUpdate.Read(reader, RetailTypes, RetailFields);
        Assert.True(update.Complete);
        ClientObjectUpdate character = Assert.Single(update.Objects);
        Assert.Equal(RetailTypes.Character, character.Type);
        Assert.Equal(new SpawnPosition(291f, 158.90625f, 289.96875f), character.Position);
    }

    [Fact]
    public void Grenade_damage_falls_off_to_nothing_at_the_full_radius()
    {
        Battle.ProjectileAmmo frag = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail).Ammo.FindProjectile("grenade_frag_black_ammo")!;
        Assert.Equal(200 * 0.7f, Battle.Grenades.Damage(frag, 0), 0.01f);                 // centre, less characterARedux 0.3
        Assert.Equal(100 * 0.7f, Battle.Grenades.Damage(frag, frag.HalfDamageRadius), 0.01f);
        Assert.Equal(0f, Battle.Grenades.Damage(frag, frag.FullDamageRadius));
    }

    /// <summary>Dropped straight down from 1.5 m, it lands under the hand and stays there.</summary>
    [Fact]
    public void Grenade_dropped_at_the_feet_explodes_there()
    {
        Battle.ProjectileAmmo frag = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail).Ammo.FindProjectile("grenade_frag_black_ammo")!;
        var down = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitX, MathF.PI / 2);   // +Z turned to −Y
        FireGrenade thrown = new(new System.Numerics.Vector3(10, 101.5f, 20), down, default, 4, 0.05f, 0, 0, 0, 0);
        System.Numerics.Vector3 at = Battle.Grenades.Detonation(thrown, frag, 100);
        Assert.Equal(100f, at.Y);
        Assert.True(System.Numerics.Vector3.Distance(at, new(10, 100, 20)) < 1, at.ToString());
    }

    [Fact]
    public void Damage_update_changes_the_damage_model_and_on_death_the_state()
    {
        ZipperBitWriter writer = new();
        CharacterObject.WriteDamage(new FieldWriter(writer), RetailFields, new DamageModel(0), Dying);
        ZipperBitReader reader = new(writer.ToArray());
        for (int field = 0; field < RetailFields.Count; field++)
        {
            bool changed = reader.ReadBool();
            Assert.Equal(field == RetailFields.State || field == RetailFields.DamageModel, changed);
            if (field == RetailFields.State)
                Assert.Equal(Dying, NetCharacterState.Read(reader));
            if (field == RetailFields.DamageModel)
            {
                reader.ReadU8();
                Assert.Equal(0, reader.ReadU16() & 0xfff);              // no health left
                reader.ReadBits(96);
            }
        }
    }
}

/// <summary>The retail build's object types, which the recorded 1.00 updates use.</summary>
internal static class TestTypes
{
    public static Protocol.NetObjectTypes RetailTypes => Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail).ObjectTypes;
    public static Protocol.CharacterFields RetailFields => Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail).NetFields.Character;
    public static Protocol.CharacterFields Patch212Fields => Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).NetFields.Character;
    /// <summary>The server's standing and dead/downed character states (the same values in both builds).</summary>
    public static NetCharacterState Basic => NetCharacterState.Of(Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail).PlayerStates.Basic);
    public static NetCharacterState Dying => NetCharacterState.Of(Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail).PlayerStates.Dying);
}

/// <summary>The object type tables generated from each build's mage_g.elf (tools/re/objecttypes.py).</summary>
public sealed class ObjectTypeTableTests
{
    private static Protocol.NetObjectTypes Of(Plugin.Medius.Extensions.Mag.MagClientVersion version) => Battle.GameData.For(version).ObjectTypes;

    [Fact]
    public void Retail_types_and_mask()
    {
        Protocol.NetObjectTypes t = Of(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail);
        Assert.Equal(20, t.MaskBits);
        Assert.Equal((3, 7, 8), (t.Character, t.GameState, t.Squad));
    }

    /// <summary>2.12 renumbered the types after 5 and widened the header's mask to 23 bits (0x172c34).</summary>
    [Fact]
    public void Patch212_renumbered_types_and_widened_the_mask()
    {
        Protocol.NetObjectTypes t = Of(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212);
        Assert.Equal(23, t.MaskBits);
        Assert.Equal((3, 8, 9), (t.Character, t.GameState, t.Squad));
        Assert.Equal(21, t.IdOf("NetObjectTurret"));
        Assert.Equal(16, t.SquadsPerCompany);                   // 48 squads, 3 companies
        Assert.DoesNotContain(t.Types, x => x.Name == "NetObjectDynamicSupplyPoint");
    }

    /// <summary>A 2.12 update names the game state as bit 8 of a 23-bit mask, then the timestamp.</summary>
    [Fact]
    public void Patch212_update_header_uses_its_mask_width()
    {
        Protocol.NetObjectTypes t = Of(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212);
        byte[] bytes = new Protocol.FieldUpdateBuilder(t).Object(t.GameState, 0, f => f.Unchanged())
            .Build(MagIds.Patch212, sequence: 7, timeStamp: 0x01020304);
        ZipperBitReader reader = new(bytes);
        reader.ReadU16();
        Assert.Equal(7u, reader.ReadU32());
        reader.ReadU32();
        reader.ReadU16();
        Assert.Equal(1ul << 8, reader.ReadBits(23));
        Assert.Equal(0x01020304u, reader.ReadU32());
    }
}

/// <summary>NetDataCharacterInfo per build (tools/re/netstructs.py): the team grew from 1 bit to 2 in 2.12.</summary>
public sealed class NetStructTests
{
    [Theory]
    [InlineData(1740u, 1)]
    [InlineData(1793u, 2)]
    public void Character_info_team_width_comes_from_the_build(uint protocol, int bits)
    {
        var version = Plugin.Medius.Extensions.Mag.MagClientVersion.ForProtocol(protocol)!;
        Assert.Equal(bits, Battle.GameData.For(version).NetStructs.CharacterInfoTeamBits);

        CharacterInfo info = new(GameLevels.Raven, 21, "Width", 0) { Team = 1, TeamBits = bits, ClientIndex = 3 };
        ZipperBitWriter writer = new();
        info.Write(writer);
        ZipperBitReader reader = new(writer.ToArray());
        Assert.Equal(1ul, reader.ReadBits(bits));                // team
        Assert.Equal((byte)GameLevels.Raven, reader.ReadU8());   // faction lands on its byte
        Assert.Equal(21, reader.ReadU8());                       // class
        Assert.Equal("Width", reader.ReadString());
        Assert.Equal(3, reader.ReadU16());                       // the player's client index (+0x2c)
        Assert.Equal(0, reader.ReadU16());                       // squad
    }
}

/// <summary>The character's fields per build (tools/re/netfields.py): 2.12 adds a bool at 15 and moves the inventory up by one.</summary>
public sealed class NetFieldTests
{
    private static Protocol.CharacterFields Of(Plugin.Medius.Extensions.Mag.MagClientVersion version) => Battle.GameData.For(version).NetFields.Character;

    [Fact]
    public void Retail_character_fields_match_the_live_registry()
    {
        Protocol.CharacterFields f = Of(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail);
        Assert.Equal(22, f.Count);
        Assert.Equal((3, 4, 5, 6, 7, 8, 9), (f.Info, f.State, f.Position, f.Pitch, f.Yaw, f.DamageModel, f.Respawn));
        Assert.Equal((15, 16, 17), (f.InventoryArray, f.Inventory, f.InventoryHandle));
    }

    [Fact]
    public void Patch212_moves_the_inventory_fields()
    {
        Protocol.CharacterFields f = Of(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212);
        Assert.Equal(23, f.Count);
        Assert.Equal((3, 4, 5, 6, 7, 8, 9), (f.Info, f.State, f.Position, f.Pitch, f.Yaw, f.DamageModel, f.Respawn));
        Assert.Equal("bool", f.TypeOf(15));
        Assert.Equal((16, 17, 18), (f.InventoryArray, f.Inventory, f.InventoryHandle));
    }

    /// <summary>A 2.12 respawn writes every one of its 23 "changed" bits, with the new bool at 15 unchanged.</summary>
    [Fact]
    public void Patch212_respawn_writes_the_inventory_at_16()
    {
        Protocol.CharacterFields f = Of(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212);
        MagLoadout empty = new();
        CharacterSpawn spawn = new(Basic, new SpawnPosition(1, 2, 3), 128, 0, new DamageModel(100),
            new CharacterInventory([empty, empty, empty, empty, empty], empty, new InventoryHandle(0, 0)));
        ZipperBitWriter writer = new();
        CharacterObject.WriteRespawn(new FieldWriter(writer), f, spawn);
        ZipperBitReader reader = new(writer.ToArray());
        for (int field = 0; field < f.Count; field++)
        {
            bool changed = reader.ReadBool();
            if (field == f.State) { Assert.True(changed); NetCharacterState.Read(reader); }
            else if (field == f.Position) { Assert.True(changed); SpawnPosition.Read(reader); }
            else if (field == f.Pitch) { Assert.True(changed); reader.ReadU8(); }
            else if (field == f.Yaw) { Assert.True(changed); reader.ReadBits(CharacterSpawn.YawBits); }
            else if (field == f.DamageModel) { Assert.True(changed); reader.ReadU8(); reader.ReadU16(); reader.ReadU32(); reader.ReadU32(); reader.ReadU32(); }
            else if (field == f.Respawn) Assert.True(changed);
            else if (field == f.InventoryArray) { Assert.True(changed); for (int i = 0; i < 5; i++) MagLoadout.Read(reader); }
            else if (field == f.Inventory) { Assert.True(changed); MagLoadout.Read(reader); }
            else if (field == f.InventoryHandle) { Assert.True(changed); reader.ReadU8(); reader.ReadU8(); }
            else Assert.False(changed, $"field {field}");
        }
        Assert.True(reader.BitsLeft < 8);
    }
}

/// <summary>Spawn points by team (tools/re/spawntable.py), and client updates relayed verbatim.</summary>
public sealed class TwoPlayerTests
{
    /// <summary>Kennicott: points 0–11 are team 0's, 12–19 team 1's. A defender's pick of point 0 moves to team 1's first active infantry point.</summary>
    [Fact]
    public void A_pick_from_the_other_team_moves_to_the_players_own()
    {
        Assert.Equal(0, Battle.SpawnPoints.Info("mag_kennicott_final", 0)!.Team);
        Assert.Equal(12, Battle.SpawnPoints.ForTeam("mag_kennicott_final", team: 1, picked: 0));
        Assert.Equal(14, Battle.SpawnPoints.ForTeam("mag_kennicott_final", team: 1, picked: 14));
        Assert.Equal(0, Battle.SpawnPoints.ForTeam("mag_kennicott_final", team: 0, picked: 0));
        Assert.Equal(0, Battle.SpawnPoints.ForTeam("mag_kennicott_final", team: 0, picked: 1));   // 1 is inactive (LALO): back to 0
    }

    /// <summary>The body after a client's header is copied bit for bit behind the server's header.</summary>
    [Fact]
    public void Relay_keeps_the_body_bits()
    {
        NetObjectTypes types = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).ObjectTypes;
        ZipperBitWriter client = new();
        new FieldUpdateHeader(9, 0, 0, 1u << types.Character, 1234).Write(client, types);
        client.WriteBool(true); client.WriteU16(1); client.WriteBits(0x5A5A5, 21); client.WriteBool(false);
        ZipperBitReader reader = new(client.ToArray());
        FieldUpdateHeader header = FieldUpdateHeader.Read(reader, types);
        byte[] relayed = FieldUpdateBuilder.Relay(MagIds.Patch212, types, 77, 4321, header.TypeMask, BitSpan.Rest(reader));

        ZipperBitReader out_ = new(relayed);
        out_.ReadU16();
        FieldUpdateHeader h = FieldUpdateHeader.Read(out_, types);
        Assert.Equal((77u, FieldUpdateHeader.ServerPeer, 1u << types.Character, 4321u), (h.Sequence, h.Peer, h.TypeMask, h.TimeStamp));
        Assert.True(out_.ReadBool());
        Assert.Equal(1, out_.ReadU16());
        Assert.Equal(0x5A5A5ul, out_.ReadBits(21));
        Assert.False(out_.ReadBool());
    }
}

/// <summary>NetMessageHit, from a live hit (the Deck's character 0 shooting the PC's character 1, 2026-11-01).</summary>
public sealed class HitTests
{
    [Fact]
    public void Live_hit_names_character_1_and_the_two_points()
    {
        ZipperBitReader reader = new(Convert.FromHexString("02210000030038520E0380000142D6431B4283833843211CB342D6B3AC42838CD9431DF26B03E8"));
        Assert.Equal(MagIds.Patch212.Hit, reader.ReadU16());
        NetHit hit = NetHit.Read(reader);
        Assert.True(hit.HasTarget);
        Assert.Equal(Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).ObjectTypes.Character, hit.TargetType);
        Assert.Equal(1, hit.TargetIndex);
        Assert.Equal((0, 0, 3, 1000), (hit.Unknown14, hit.Unknown15, hit.Zone, hit.Unknown70));
        Assert.Equal(107.13, hit.From.X, 2);
        Assert.Equal(157.95, hit.At.Z, 2);
    }

    /// <summary>Each PMC's first default kit's primary fires bullets with character damage in hitscanammo.lua.</summary>
    [Fact]
    public void Default_primaries_have_bullet_damage()
    {
        Battle.GameData data = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212);
        foreach (int faction in new[] { GameLevels.Valor, GameLevels.Raven, GameLevels.Sver })
        {
            ushort primary = data.CharacterClasses.Find(faction, data.CharacterClasses.Mag)!.DefaultLoadouts[0][0];
            string ammo = data.Items.Find(primary)!.Details!.Ammo!;
            Assert.True(data.Ammo.FindHitscan(ammo)?.Damage?.Character > 0, $"{faction}: item {primary}, ammo {ammo}");
        }
    }
}

/// <summary>NetCharacterStats and the per-build stat ids.</summary>
public sealed class CharacterStatsTests
{
    [Fact]
    public void Stat_ids_are_each_builds_own()
    {
        var retail = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Retail).CharacterStats;
        var patch = Battle.GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).CharacterStats;
        Assert.Equal((10, 12), (retail.IdOf("EnemiesKilled"), retail.IdOf("Deaths")));
        Assert.Equal((14, 16), (patch.IdOf("EnemiesKilled"), patch.IdOf("Deaths")));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(127u)]
    [InlineData(128u)]
    [InlineData(300000u)]
    public void Varint_round_trips(uint value)
    {
        ZipperBitWriter writer = new();
        NetCharacterStats.WriteVarint(writer, value);
        Assert.Equal(value, NetCharacterStats.ReadVarint(new ZipperBitReader(writer.ToArray())));
    }

    [Fact]
    public void Message_lists_the_stats_after_the_character()
    {
        var version = Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212;
        byte[] bytes = new NetCharacterStats(1, [(14, 3), (16, 200)]).Write(version);
        ZipperBitReader reader = new(bytes);
        Assert.Equal(version.Messages.CharacterStats, reader.ReadU16());
        Assert.Equal(1, reader.ReadU16());
        Assert.Equal(2, reader.ReadU8());
        Assert.Equal((14, 3u), (reader.ReadU8(), NetCharacterStats.ReadVarint(reader)));
        Assert.Equal((16, 200u), (reader.ReadU8(), NetCharacterStats.ReadVarint(reader)));
        Assert.False(reader.ReadBool());
    }
}

/// <summary>Healing, suicide and the battle rules they use.</summary>
public sealed class HealTests
{
    /// <summary>The Deck's medkit on itself (2026-11-01): one target, character 0, item slot 5.</summary>
    [Fact]
    public void Live_heal_names_the_healers_own_character_and_the_item_slot()
    {
        ZipperBitReader reader = new(Convert.FromHexString("022D00010380000005"));
        Assert.Equal(MagIds.Patch212.Heal, reader.ReadU16());
        NetHeal heal = NetHeal.Read(reader);
        uint target = Assert.Single(heal.Targets);
        Assert.True(NetHit.IsHandle(target));
        Assert.Equal(Battle.GameData.For(MagClientVersion.Patch212).ObjectTypes.Character, NetHit.TypeOf(target));
        Assert.Equal(0, NetHit.IndexOf(target));
        Assert.Equal(5, heal.ItemSlot);
    }

    [Fact]
    public void Live_kill_self_names_the_character()
    {
        ZipperBitReader reader = new(Convert.FromHexString("022703800000"));
        Assert.Equal(MagIds.Patch212.KillSelf, reader.ReadU16());
        Assert.Equal(0x03800000u, NetKillSelf.Read(reader).Character);
    }

    /// <summary>experience.zpr's awards and active_items.lua's heals, per build (2.12 shrank the medkit's reach, not its heal).</summary>
    [Theory]
    [InlineData(1740u)]
    [InlineData(1793u)]
    public void Battle_rules_come_from_each_builds_scripts(uint protocol)
    {
        var data = Battle.GameData.For(MagClientVersion.ForProtocol(protocol)!);
        Battle.BattleRules rules = data.BattleRules;
        Assert.Equal(5, rules.Award("EnemyKilled"));
        Assert.Equal(3, rules.Award("EnemyKillAssist"));
        Assert.Equal(0.15f, rules.Award("ExperienceToHealOtherRatio"));
        Assert.Equal(0, rules.Award("NoSuchAward"));
        Battle.HealSettings medkit = Assert.IsType<Battle.HealSettings>(rules.HealOf("medkit"));
        Assert.Equal((100f, 8f), (medkit.Percent, medkit.Duration));
        Assert.NotNull(data.Items.All.FirstOrDefault(i => i.Name == "medkit"));
        Assert.Null(rules.HealOf("repairkit"));
    }
}

/// <summary>Downed characters, skills and the client's state table.</summary>
public sealed class IncapacitationTests
{
    /// <summary>kPlayerState from each build's name table: the same values in both.</summary>
    [Fact]
    public void Player_states_come_from_each_builds_table()
    {
        var retail = Battle.GameData.For(MagClientVersion.Retail).PlayerStates;
        var patch = Battle.GameData.For(MagClientVersion.Patch212).PlayerStates;
        foreach (var states in new[] { retail, patch })
        {
            Assert.Equal((1, 7, 14), (states.Basic, states.Dying, states.IdOf("Mounted")));
            Assert.Equal(new[] { 17, 12, 13 }, states.NoIncapacitation);
        }
        Assert.Equal((23, 23), (retail.IdOf("Sprint"), patch.IdOf("Sprint")));   // the 2.12 PC sent 23 while sprinting
    }

    [Theory]
    [InlineData(1740u)]
    [InlineData(1793u)]
    public void Incapacitation_rules_come_from_character_gameplay(uint protocol)
    {
        var rules = Battle.GameData.For(MagClientVersion.ForProtocol(protocol)!).BattleRules.Incapacitation;
        Assert.Equal((30f, 100f), (rules.Time, rules.DamageThreshold));
    }

    /// <summary>The downed flag is bit 1 of the u16's top nibble, above the 12-bit health.</summary>
    [Fact]
    public void Downed_damage_model_sets_the_flag_above_the_health()
    {
        ZipperBitWriter writer = new();
        new DamageModel(0, Flags: DamageModel.Incapacitated).Write(writer);
        ZipperBitReader reader = new(writer.ToArray());
        reader.ReadU8();
        Assert.Equal(0x2000, reader.ReadU16());
    }

    /// <summary>A respawn with skills writes field 21 (2.12) as the five skill words.</summary>
    [Fact]
    public void Respawn_with_skills_writes_the_skill_words()
    {
        CharacterFields layout = Patch212Fields;
        ZipperBitWriter writer = new();
        uint[] skills = [0x11, 0x22, 0x33, 0x44, 0x55];
        CharacterObject.WriteRespawn(new FieldWriter(writer), layout, new CharacterSpawn(Basic, new SpawnPosition(1, 2, 3), 128, 0, new DamageModel(100), Skills: skills));
        ZipperBitReader reader = new(writer.ToArray());
        for (int field = 0; field < layout.Count; field++)
        {
            bool changed = reader.ReadBool();
            if (field == layout.Skills)
            {
                Assert.True(changed);
                Assert.Equal(skills, Enumerable.Range(0, 5).Select(_ => reader.ReadU32()));
                return;
            }
            if (!changed)
                continue;
            if (field == layout.State) NetCharacterState.Read(reader);
            else if (field == layout.Position) SpawnPosition.Read(reader);
            else if (field == layout.Pitch) reader.ReadU8();
            else if (field == layout.Yaw) reader.ReadBits(CharacterSpawn.YawBits);
            else if (field == layout.DamageModel) { reader.ReadU8(); reader.ReadU16(); reader.ReadU32(); reader.ReadU32(); reader.ReadU32(); }
            else if (field == layout.Respawn) { }
            else Assert.Fail($"unexpected field {field}");
        }
        Assert.Fail("no skills field");
    }

    /// <summary>Skill modifiers add up over the soldier's skills, by their PMC's block (Resuscitation I then II: 0.5 + 0.25).</summary>
    [Fact]
    public void Skill_modifiers_add_up()
    {
        MagSkillTable table = MagSkillTable.Embedded(MagClientVersion.Patch212);
        int first = table.Skills.First(s => s.SkillId == "SKILL_ID_Resuscitation_01").Id;
        int second = table.Skills.First(s => s.SkillId == "SKILL_ID_Resuscitation_02").Id;
        Assert.Equal(0.5, table.Modifiers(id => id == first, 0)["kCharModResuscitatePercent"], 3);
        Assert.Equal(0.75, table.Modifiers(id => id == first || id == second, 2)["kCharModResuscitatePercent"], 3);
        Assert.Empty(table.Modifiers(_ => false, 0));
    }
}
