using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// MagNetObjectCharacter (object type 3). The first fields in wire order
/// (registry dump, tools/re/gdbpeek.py --fields=3):
/// <list type="number">
/// <item>bool active (+0x8), u16 owner (+0x38): the owner is the player's client index</item>
/// <item>u16 (+0xfc)</item>
/// <item>NetDataCharacterInfo, markup (+0x130, value at +0x14c)</item>
/// <item>4 NetCharacterStateData, 5 position, 6 u8 spawn pitch, 7 ranged_int&lt;0,1023&gt; spawn point (all four owned by the player's client), 8 NetDataMAGDamageModel, 9 NullFieldData respawn event: see <see cref="WriteRespawn"/></item>
/// <item>then inventory, skills, ... (12 more, not decoded)</item>
/// </list>
/// Written truncated after the character info, so it goes last in its update.
/// </summary>
/// <remarks>
/// Ownership is handed over in a second update. When a character's owner is
/// the local client, the client treats incoming values of its predicted
/// fields as corrections (field slot 9 true: the NetFieldClientData at
/// +0xcc is in use) and writes them to a side buffer, not the field. Sent
/// with owner = client 0 in the same update as the info, the info never
/// reached the field, the class lookup (0x3fb594) on the defaults failed,
/// and the client crashed at 0x6c3d4 (live, twice).
/// </remarks>
public sealed class CharacterObject
{
    public ushort Index { get; init; }
    public ushort OwnerClient { get; init; }
    public required CharacterInfo Info { get; init; }

    /// <summary>The build's character fields (<see cref="CharacterFields"/>).</summary>
    public required CharacterFields Layout { get; init; }

    /// <summary>NetDataMagInfo, written with the info when the build has it (2.12 field 19); null leaves it.</summary>
    public MagInfo? Soldier { get; init; }

    /// <summary>
    /// The skill words, written with the info (2.12 field 21). The client applies
    /// a character's skills to its modifiers once, when it builds the
    /// character's entity (0x4c6e8: 0x36f6c4 clears the modifiers at +0x868,
    /// then 0x6fa868 adds the faction's skill effects for the words at net
    /// object +0x890, field 21's value) [C]. Sent only with respawns before
    /// 2026-12-01, they came too late: other clients built every remote soldier
    /// with no skills, so a medic's revive icon (medkit and
    /// kCharModResuscitatePercent &gt; 0, 0xb242c → 0x517ae8) never showed.
    /// Null leaves them.
    /// </summary>
    public IReadOnlyList<uint>? Skills { get; init; }

    /// <summary>
    /// Writes every field of the layout in order: the given values, the rest
    /// unchanged. A field without a value after the last given one is still
    /// written as unchanged, so the object can go anywhere in its update.
    /// </summary>
    public static void Write(FieldWriter fields, CharacterFields layout, IReadOnlyDictionary<int, Action<FieldWriter>> values)
    {
        for (int i = 0; i < layout.Count; i++)
        {
            if (values.TryGetValue(i, out Action<FieldWriter>? write))
                write(fields);
            else
                fields.Unchanged();
        }
    }

    /// <summary>Activates the character, owned by the server, with its info (and in 2.12 its NetDataMagInfo).</summary>
    public void WriteCreate(FieldWriter fields)
    {
        Dictionary<int, Action<FieldWriter>> values = new()
        {
            [0] = f => f.Bool(true),                                  // NetObject: active
            [1] = f => f.U16(FieldUpdateHeader.ServerPeer),           // NetObject: owner
            [Layout.Info] = f => f.Value(Info.Write),
        };
        if (Soldier is { } info && Layout.MagInfo is { } at)
            values[at] = f => f.Value(info.Write);
        if (Skills is { } skills && Layout.MagInfo is not null)
            values[Layout.Skills] = f => f.Value(w => WriteSkillWords(w, skills));
        Write(fields, Layout, values);
    }

    /// <summary>2.12 field 20: the leadership level the character inherits from a leader near it (0 none, 1 squad, 2 platoon, 3 OIC).</summary>
    public static void WriteInheritedLeadership(FieldWriter fields, CharacterFields layout, byte level)
    {
        if (layout.InheritedLeadership is { } at)
            Write(fields, layout, new Dictionary<int, Action<FieldWriter>> { [at] = f => f.U8(level) });
    }

    /// <summary>
    /// Respawns the character: the fields SimCharacter::Respawn (0x7d374c)
    /// changes, in one update. Fields 4–8 then carry the same seqno as the
    /// respawn event (field 9), which the client requires before it spawns.
    /// </summary>
    /// <remarks>
    /// <para>Field 9 is a NullFieldData owned by the server: the respawn
    /// event. It has no value, so it is the "changed" bit alone (its value
    /// reader, slot 9, is 0x22d358: it reads nothing) [C]. Zipper's server
    /// ends Respawn by marking it dirty for every peer (0x435fc4 → 0x1f3b54 on
    /// +0x364) [C]. The client's field demarshal (0xfd2868) stores the
    /// packet's seqno (+0x14) and sets bit 31 of +0x18.</para>
    /// <para>The character's Init_State (0x67bf08) and Respawn_State
    /// (0x67509c) wait for that bit, then ask CharacterMAG's slot 0x150
    /// (0x603854), which only agrees once fields 4, 5, 6, 7 and 8 have each
    /// taken a value from an update at least as new as field 9's [C]. Field 9
    /// alone was taken live (2026-10-26: seqno 0x1b, flags 0x89000000) while
    /// fields 4–8 stayed at seqno 0, and the character stayed in Init_State.</para>
    /// <para>Field 4 carries <see cref="CharacterSpawn.State"/>: Init_State's
    /// spawn sets the character's state from its state byte (0xe53ab0 →
    /// 0x6222f4), so it has to be 1 (Basic_State, on foot), as Zipper's
    /// SetCharacterState(1, 0, 0, 0) leaves it. Live 2026-10-26: with 0 the
    /// character spawned (event, HUD) and went back to Init_State; a later
    /// update with 1 changed the field but not the state. As a correction the
    /// value is in the field by the time the spawn check passes, because that
    /// check waits for field 4's seqno, which is stamped when the correction is
    /// applied. (With 1 and field 8 unreadable, the correction alone once moved
    /// the character to Basic_State without a spawn.)</para>
    /// <para>Fields 15–17 give the character its inventory. Without one, the
    /// spawned character crashed the client equipping its current item (null,
    /// from the inventory component at +0x658, slot 0x78; read at +0xc4 in
    /// 0x5ffa9c) (live, 2026-10-26). Zipper's Respawn refills the inventory
    /// too (0x88400c).</para>
    /// <para>The client then spawns the character itself at the position,
    /// facing <see cref="CharacterSpawn.Yaw"/> with <see cref="CharacterSpawn.Pitch"/>
    /// (Respawn_State 0x67509c and Init_State 0x67bf08 read both). Fields 4–7
    /// belong to the owning client, so these values reach it as corrections.</para>
    /// </remarks>
    public static void WriteRespawn(FieldWriter fields, CharacterFields layout, CharacterSpawn spawn)
    {
        Dictionary<int, Action<FieldWriter>> values = new()
        {
            [layout.State] = f => f.Value(spawn.State.Write),
            [layout.Position] = f => f.Value(spawn.Position.Write),   // "Object::Position" markup (0x189574)
            [layout.Pitch] = f => f.U8(spawn.Pitch),
            [layout.Yaw] = f => f.Value(w => w.WriteBits(spawn.Yaw, CharacterSpawn.YawBits)), // ranged_int<0,1023> (1.00 reader 0xfdfab8: 10 bits)
            [layout.DamageModel] = f => f.Value(spawn.Damage.Write),
            [layout.Respawn] = f => f.Value(_ => { }),                // NullFieldData: the respawn event
        };
        if (spawn.Inventory is { } inventory)
        {
            values[layout.InventoryArray] = f => f.Value(w =>        // NetCharacterInventoryArray (1.00 reader 0x10b71c0): five inventories
            {
                foreach (MagLoadout loadout in inventory.Loadouts)
                    loadout.Write(w);
            });
            values[layout.Inventory] = f => f.Value(inventory.Current.Write);       // NetCharacterInventory (1.00 reader 0x4574c4)
            values[layout.InventoryHandle] = f => f.Value(inventory.Handle.Write);  // NetInventoryHandle (1.00 reader 0x10b74e0)
        }
        if (spawn.Skills is { } skills)
            values[layout.Skills] = f => f.Value(w => WriteSkillWords(w, skills));
        Write(fields, layout, values);
    }

    /// <summary>The damage model and, when given, the state: what the server changes when the character is hurt or killed.</summary>
    public static void WriteDamage(FieldWriter fields, CharacterFields layout, DamageModel damage, NetCharacterState? state)
    {
        Dictionary<int, Action<FieldWriter>> values = new() { [layout.DamageModel] = f => f.Value(damage.Write) };
        if (state is { } s)
            values[layout.State] = f => f.Value(s.Write);
        Write(fields, layout, values);
    }

    /// <summary>
    /// Field 21 (2.12; MagNetCharacterRecordSkills, owned by the server): the
    /// soldier's purchased skills as the lobby's record keeps them, five u32
    /// words, bit n of word n / 32 for skill n (write 2.12 0xe026b8, read
    /// 0xe025e0: five u32s) [C]. Never sent before 2026-11-02, so the client
    /// ran every match with no skills.
    /// </summary>
    public static void WriteSkills(FieldWriter fields, CharacterFields layout, IReadOnlyList<uint> words) =>
        Write(fields, layout, new Dictionary<int, Action<FieldWriter>> { [layout.Skills] = f => f.Value(w => WriteSkillWords(w, words)) });

    private static void WriteSkillWords(ZipperBitWriter writer, IReadOnlyList<uint> words)
    {
        for (int i = 0; i < SkillWords; i++)
            writer.WriteU32(i < words.Count ? words[i] : 0);
    }

    /// <summary>The skill words MagNetCharacterRecordSkills carries (the record's m_skills, +0x74..+0x84).</summary>
    public const int SkillWords = 5;

    /// <summary>The state field alone, e.g. to put a respawned character on its feet.</summary>
    public static void WriteState(FieldWriter fields, CharacterFields layout, NetCharacterState state) =>
        Write(fields, layout, new Dictionary<int, Action<FieldWriter>> { [layout.State] = f => f.Value(state.Write) });

    /// <summary>Hands the character to its player's client.</summary>
    public void WriteOwner(FieldWriter fields) =>
        Write(fields, Layout, new Dictionary<int, Action<FieldWriter>> { [1] = f => f.U16(OwnerClient) });
}

/// <summary>
/// NetDataCharacterInfo, a markup struct: its members in order (built at
/// 0x43bc64), each read by its Member's slot 5 with no per-member bits.
/// Struct offsets from the getters.
/// </summary>
public sealed record CharacterInfo(sbyte Faction, sbyte Class, string Name, ushort Squad)
{
    // Class is a CharacterClassType: None -1, Recon 0, Commando 1, Assault 2,
    // the SOCOM 4 classes, MAG 21, MagTraining 22 (both builds; magenums.py,
    // and the class table, CharacterClasses, carries the number by name).
    // 1.00's to-string (0x17dc78) switches on value + 1, which was misread as
    // MAG 22 until 2026-10-28, so soldiers were sent as MagTraining. Only MAG
    // and MagTraining have entries in scripts/character_class.zpr; a class
    // the level's table lacks makes the client's class lookup (1.00 0x3fb594,
    // 2.12 0x38f46c, keyed on class and faction) return null, and it crashes
    // reading it (1.00 0x6c3d4 with classes 0 and 4; 2.12 0x4c778 with
    // MagTraining on mag_sver_sup_final). FactionType in MAG mode (0x17dbe0):
    // Green 0, Black 1, Red 2, All -1, the same as the lobby's faction ids.

    /// <summary>
    /// The team's width on the wire: ranged_int&lt;0,1&gt;, 1 bit, in 1.00;
    /// ranged_int&lt;0,2&gt;, 2 bits, in 2.12 (<see cref="NetStructs.CharacterInfoTeamBits"/>).
    /// Sent 1 bit wide to 2.12, every later member was read a bit off and the
    /// faction and class came out wrong (crash at 0x4c778, 2026-11-01).
    /// </summary>
    public required int TeamBits { get; init; }

    /// <summary>
    /// ranged_int at +0x0 (<see cref="TeamBits"/> wide): the character's team (0
    /// attacks, 1 defends). The character's team getter (0x437098) reads the
    /// net object's +0x14c, which is this member (the info's value starts
    /// there); the entity copies it to its own team (+0x79e, 0x620190 and
    /// 0x64c388), which the spawn screen's TeamRespawnTimer reads [C].
    /// </summary>
    public int Team { get; init; }

    /// <summary>
    /// u16 at +0x2c (net object +0x178): the client index of the player whose
    /// character it is. When the client builds the character's entity
    /// (2.12 0x4c6e8) it compares this with its own client index (object
    /// manager +0x95d6, 0x4c814 and 0x4ca00): equal makes it the local
    /// player's character, else a "CharacterRemote%04d" [C]. Sent as 0 until
    /// 2026-11-01, every character claimed client 0: a client with index 1
    /// never got a local character and stayed on the loading screen, and
    /// client 0 took the other player's character for its own too.
    /// </summary>
    public required ushort ClientIndex { get; init; }

    /// <summary>u32 at +0x30; unknown.</summary>
    public uint Unknown30 { get; init; }

    /// <summary>The player's SceNpId (36 bytes), as the lobby stored it with the soldier.</summary>
    public byte[] NpId { get; init; } = new byte[36];

    public void Write(ZipperBitWriter writer)
    {
        writer.WriteBits((uint)Team, TeamBits); // team, ranged_int +0x00
        writer.WriteU8((byte)Faction);      // FactionType (s8)  +0x04
        writer.WriteU8((byte)Class);        // CharacterClassType (s8) +0x08
        writer.WriteString(Name);           // name              +0x0c
        writer.WriteU16(ClientIndex);       // the player's client index +0x2c
        writer.WriteU16(Squad);             // squad index       +0x2e (object +0x17a, read by 0x5dd7a4)
        writer.WriteU32(Unknown30);         //                   +0x30
        for (int i = 0; i < 36; i++)        // NetNpId, 36 bytes +0x34
            writer.WriteU8(i < NpId.Length ? NpId[i] : (byte)0);
    }
}

/// <summary>
/// NetDataMagInfo (2.12, MagNetObjectCharacter field 19, markup; builder
/// 0x715690, members by Member&lt;NetDataMagInfo, getter, setter&gt;, each read
/// by its slot 5 with no per-member bits) [C]. The in-client server fills it
/// from the soldier's record when the character is made (0x754de4); the record
/// offsets are MagNetCharacterRecord's (MagCharacter.WriteRecord). Who reads
/// what [C]:
/// <list type="table">
/// <item><term>+0 u8</term><description>leadership nominations, record +0x1e0 masked by the leadership level (0x754948): bit 0 squad, 1 platoon, 2 OIC (Lua PlayerNominations)</description></item>
/// <item><term>+1 u8</term><description>the level, record +0xc (getter 0x7149d8, Lua PlayerLevel 0xa1ab8: the scoreboard and name tags)</description></item>
/// <item><term>+2 u8</term><description>the leadership level, record +0x1a4 (Lua PlayerLeadershipLevel 0xa1e9c)</description></item>
/// <item><term>+4 MagCharacterSkillSpecialty</term><description>record +0x8; 8 bits on the wire (the enum Member reads a byte, 0x703328 → 0xf711c, the same reader as NetDataCharacterInfo's faction): FieldSupport 0, RapidAssault 1, Sniper 2, DirectAction 3, Commando 4 (Lua PlayerSkillSpecialty 0xa1de8, kScoreboardStatSpecialty)</description></item>
/// <item><term>+8 u8</term><description>head id, record +0x1d8</description></item>
/// <item><term>+9 u8</term><description>voice id, record +0x1dc (also read when the character's entity is built, 0x4cac0)</description></item>
/// <item><term>+0xa u8</term><description>veteran level, record +0x224 (Lua PlayerVeteranLevel; the name tag's badge, 0xb242c: above 0 shows one)</description></item>
/// <item><term>+0xb u8</term><description>flags, record +0x228 (bits 1 and 2 pick other badges on the name tag, 0xb242c)</description></item>
/// </list>
/// Never sent before 2026-12-01: every other player's level, specialty and
/// veteran badge read 0 on the clients.
/// </summary>
public readonly record struct MagInfo(byte Nominations, byte Level, byte LeadershipLevel, byte Specialty, byte HeadId, byte VoiceId, byte VeteranLevel, byte Flags)
{
    public void Write(ZipperBitWriter writer)
    {
        writer.WriteU8(Nominations);
        writer.WriteU8(Level);
        writer.WriteU8(LeadershipLevel);
        writer.WriteU8(Specialty);
        writer.WriteU8(HeadId);
        writer.WriteU8(VoiceId);
        writer.WriteU8(VeteranLevel);
        writer.WriteU8(Flags);
    }
}

/// <summary>
/// A position as the "Object::Position" markup sends it (built at
/// 0x189574): x with an UnsignedFloatPacker, y with a FloatPacker, z with
/// an UnsignedFloatPacker, all (11, 5): an 11-bit integer part and a 5-bit
/// fraction (value = int + frac / 32); the signed packer adds a sign bit
/// first (readers 0xee55a8, 0xee57a4).
/// </summary>
public readonly record struct SpawnPosition(float X, float Y, float Z)
{
    public static SpawnPosition Read(ZipperBitReader reader)
    {
        float x = ReadUnsigned(reader);
        bool negative = reader.ReadBool();
        float y = ReadUnsigned(reader);
        return new SpawnPosition(x, negative ? -y : y, ReadUnsigned(reader));
    }

    private static float ReadUnsigned(ZipperBitReader reader) => reader.ReadBits(11) + reader.ReadBits(5) / 32f;

    public System.Numerics.Vector3 ToVector() => new(X, Y, Z);

    public void Write(ZipperBitWriter writer)
    {
        WriteUnsigned(writer, X);
        writer.WriteBool(Y < 0);
        WriteUnsigned(writer, MathF.Abs(Y));
        WriteUnsigned(writer, Z);
    }

    private static void WriteUnsigned(ZipperBitWriter writer, float value)
    {
        float v = Math.Clamp(value, 0, 2047.96875f);
        uint whole = (uint)v;
        uint frac = (uint)MathF.Round((v - whole) * 32);
        if (frac == 32) { whole++; frac = 0; }
        writer.WriteBits(whole, 11);
        writer.WriteBits(frac, 5);
    }
}

/// <summary>What a respawn sets on the character (see <see cref="CharacterObject.WriteRespawn"/>).</summary>
/// <param name="Position">The spawn point's position.</param>
/// <param name="Pitch">Field 6: the pitch to spawn with; Init_State turns it into radians as value × 0.01232 − π/2 (constants at TOC+0x2578 / +0x1e6c of 0x67bf08) [C].</param>
/// <param name="Yaw">Field 7: the heading to spawn with, in 1024ths of a turn (<see cref="YawOf"/>).</param>
/// <param name="Damage">Field 8: the damage model after the respawn.</param>
/// <param name="State">Field 4: the character state to send with the respawn.</param>
/// <param name="Inventory">Fields 15–17; null leaves them unchanged.</param>
/// <param name="Skills">The skill words (<see cref="CharacterObject.WriteSkills"/>); null leaves them unchanged.</param>
public readonly record struct CharacterSpawn(NetCharacterState State, SpawnPosition Position, byte Pitch, ushort Yaw, DamageModel Damage, CharacterInventory? Inventory = null, IReadOnlyList<uint>? Skills = null)
{
    /// <summary>Field 7's width: ranged_int&lt;0,1023&gt;.</summary>
    public const int YawBits = 10;

    /// <summary>
    /// Field 7 steps in a full turn: the client turns it into radians as
    /// value × (1/1024) × 2π (0xe53eb0 → 0x435df4, constants TOC+0x73b8 and
    /// +0x73b0) in Init_State, Respawn_State and CharacterRemoteController's
    /// update (1.00 0x64b438, every frame) [C].
    /// </summary>
    public const int YawSteps = 1 << YawBits;

    /// <summary>
    /// Field 7 for a heading in degrees, wrapped to a turn. A spawn point's
    /// RotateY is taken as the same angle (Zipper's SimCharacter::Respawn,
    /// 1.00 0x7d374c, gives the character the atan2 of the spawn point's
    /// facing) [guess: the sign and zero are untested].
    /// </summary>
    public static ushort YawOf(float degrees)
    {
        int steps = (int)MathF.Round(degrees / 360f * YawSteps) % YawSteps;
        return (ushort)(steps < 0 ? steps + YawSteps : steps);
    }

    /// <summary>The scale Init_State applies to field 6, in radians per step.</summary>
    public const float PitchStep = 0.012319971807301044f;

    /// <summary>Field 6 for a pitch in radians (0 = level, which is 128).</summary>
    public static byte PitchByte(float radians) =>
        (byte)Math.Clamp(MathF.Round((radians + MathF.PI / 2) / PitchStep), 0, 255);
}

/// <summary>
/// NetDataMAGDamageModel, a markup struct whose members are written raw with
/// no per-member bits (NullPacker). The character's registry builds it at
/// 0x43bc64 with five members, u8 +0, u16 +2, u32 +4, u32 +8, u32 +0xc
/// (getters 0xfc31e8, 0xfc3214, 0x2f4ca8, 0xe93dc, 0xf0cdcc) [C]. Another
/// registry (0x43fc18, next to the vehicle markups) builds it without +8;
/// written with that four-member layout the client's read ran past the
/// update and it took neither this field nor the respawn event after it
/// (live, 2026-10-26: health landed, seqnos stayed 0).
/// </summary>
/// <remarks>
/// MAG_DamageModel applies it (0x3f4f90; compared in 0x3e3344) [C]: the u8's
/// low nibble goes to +0xd and high nibble to +0xe; the u16's low 12 bits are
/// health in quarter points (× 0.25 at 0x1b39d5c → +0x4, the float the HUD's
/// PlayerHealth shows) and its top 4 bits go to +0xf; the u32s go to +0x88,
/// +0x8c, +0x90. Sent as 100 raw the player spawned with 25 health (live,
/// 2026-10-26).
/// </remarks>
/// <param name="Health">Health in points; on the wire as quarter points, 12 bits (0–1023.75).</param>
/// <param name="Unknown0D">Low nibble of the u8 at +0x0.</param>
/// <param name="Unknown0E">High nibble of the u8 at +0x0.</param>
/// <param name="Flags">Top 4 bits of the u16 at +0x2, the damage model's +0xf: <see cref="Incapacitated"/> (bit 1) and a bit 0 the client's damage path sets (1.00 0x3f3ddc) [C].</param>
/// <param name="Unknown04">u32 at +0x4.</param>
/// <param name="Unknown08">u32 at +0x8.</param>
/// <param name="Unknown0C">u32 at +0xc.</param>
public readonly record struct DamageModel(float Health, byte Unknown0D = 0, byte Unknown0E = 0, byte Flags = 0, uint Unknown04 = 0, uint Unknown08 = 0, uint Unknown0C = 0)
{
    /// <summary>
    /// The hit zone that plays no reaction. A vehicle's net apply keeps the
    /// u8's low nibble at +0x3c (2.12 0x3e09e0), and when its health has
    /// dropped the client pushes the rigid body by that zone unless it is 0xb
    /// (0x5e4798 → slot 0x128 → 0x607a70) [C]. At 0, a vehicle first seen
    /// damaged counted as a hit before it had a body: a null read at 0xee447c
    /// (the Deck, rejoining with a truck at 24 points, live 2026-11-06).
    /// </summary>
    public const byte NoHitZone = 0xb;

    /// <summary>A vehicle's damage model: its health, with no hit to react to (<see cref="NoHitZone"/>).</summary>
    public static DamageModel OfVehicle(float health) => new(health, NoHitZone);

    /// <summary>
    /// The incapacitated (downed) flag: MAG_DamageModel slot 15 (1.00
    /// 0x3dce9c) sets it with the bleed-out time, slot 16 clears it;
    /// SimCharacter::ApplyDamage sets it ("Target 0x%08x incapacitated",
    /// 0x939d90: SetFlags(2, fIncapacitatedTime * (1 + kCharModIncapacitatedTime)))
    /// and a resuscitation (damage kind 7, 0x3f9fd0) clears it and gives the
    /// health back. While it is set, damage goes to a separate total instead
    /// of the health (0x3f9e84) [C].
    /// </summary>
    public const byte Incapacitated = 2;

    public const float HealthStep = 0.25f;
    public const int HealthBits = 12;

    /// <summary>Health as the 12-bit quarter-point count the u16 carries.</summary>
    public ushort HealthUnits => (ushort)Math.Clamp(MathF.Round(Health / HealthStep), 0, (1 << HealthBits) - 1);

    public void Write(ZipperBitWriter writer)
    {
        writer.WriteU8((byte)((Unknown0E & 0xf) << 4 | Unknown0D & 0xf));
        writer.WriteU16((ushort)((Flags & 0xf) << HealthBits | HealthUnits));
        writer.WriteU32(Unknown04);
        writer.WriteU32(Unknown08);
        writer.WriteU32(Unknown0C);
    }
}

/// <summary>
/// NetCharacterStateData, field 4 (reader 0xfc41b0): 4 bytes on the wire,
/// the first split into the struct's +0 (top 2 bits) and +1 (low 6 bits),
/// then +2, +3, +4 [C]. SetCharacterState (0x7c8260) takes them in that
/// order; Zipper's spawn sets (1, 0, 0, 0), which leaves +0 = 0, +1 = 1.
/// </summary>
/// <param name="Posture">
/// +0, 2 bits: the character's posture, 0 standing, 1 crouched, 2 prone
/// [log: every state change people's consoles sent 2026-12-08..10. It goes
/// 0 → 1 on a crouch with the state staying Basic, is 2 whenever the state is
/// Prone, and is kept through Sprint and Dying]. Was read as a "life" field.
/// </param>
/// <param name="State">+1, 6 bits.</param>
/// <param name="Arg1">+2. Kept from the last state that set it (people's Arg1 = 1, Arg2 = 13 outlives an objective's states), so it says nothing about the posture.</param>
public readonly record struct NetCharacterState(byte Posture, byte State, byte Arg1, byte Arg2, byte Arg3)
{
    /// <summary>A character waiting for its first spawn, as read from the client (all zero, 2026-10-26).</summary>
    public static NetCharacterState AwaitingSpawn => new(0, 0, 0, 0, 0);

    /// <summary>
    /// SetCharacterState(state, 0, 0, 0), as the server sets it: state is a
    /// kPlayerState (<see cref="Battle.PlayerStates"/>): Basic on a spawned
    /// character (SimCharacter::Respawn), Dying on a dead or downed one (the
    /// kill box, 0x7d965c).
    /// </summary>
    public static NetCharacterState Of(int state, byte posture = 0) => new(posture, (byte)state, 0, 0, 0);

    public const byte Standing = 0, Crouched = 1, Prone = 2;

    /// <summary>
    /// SetCharacterState(Mounted, type, index, seat), as the server's mount
    /// sets it (2.12 0x6dea20 → 0x68dda8; setter 0x3bc68c stores the three
    /// after the state byte) [C]. The client finds the vehicle and seat from
    /// them: it keeps seat | index &lt;&lt; 8 | type &lt;&lt; 16 at character +0x69c
    /// and looks them up in 0x57df4c. Occupancy is carried only here.
    /// </summary>
    public static NetCharacterState Mounted(int state, int vehicleType, ushort vehicleIndex, int seat) =>
        new(0, (byte)state, (byte)vehicleType, (byte)vehicleIndex, (byte)seat);

    public static NetCharacterState Read(ZipperBitReader reader)
    {
        byte first = reader.ReadU8();
        return new NetCharacterState((byte)(first >> 6), (byte)(first & 0x3f), reader.ReadU8(), reader.ReadU8(), reader.ReadU8());
    }

    public void Write(ZipperBitWriter writer)
    {
        writer.WriteU8((byte)((Posture & 3) << 6 | State & 0x3f));
        writer.WriteU8(Arg1);
        writer.WriteU8(Arg2);
        writer.WriteU8(Arg3);
    }
}

/// <summary>
/// A character's inventory as fields 15–17 carry it. A NetCharacterInventory
/// has exactly the lobby's loadout layout (a u8, then for each of the 22
/// ItemSlot slots a "present" bit and a 12-bit item id; reader 0x4574c4), so
/// it is written as a <see cref="MagLoadout"/>.
/// </summary>
/// <param name="Loadouts">Field 15: the soldier's five loadouts (NetCharacterInventoryArray: five inventories at +0, +0x38, … +0xe0).</param>
/// <param name="Current">Field 16: what the character carries.</param>
/// <param name="Handle">Field 17.</param>
public sealed record CharacterInventory(IReadOnlyList<MagLoadout> Loadouts, MagLoadout Current, InventoryHandle Handle)
{
    public const int LoadoutCount = 5;
}

/// <summary>NetInventoryHandle (reader 0x10b74e0): two u8s, meaning unknown.</summary>
/// <param name="Unknown0">
/// The inventory's id: the held items (NetInventoryItem's inventoryID) carry
/// it back (a client's went 0, 1, 2, 3, 4 with ours) [live]. A client builds a
/// remote character's inventory when the handle changes; the default 0,0
/// never does (with it changing, the other players' weapons, shots and
/// switches showed, 2026-11-01). Bumped at every respawn, cycling 1..
/// <see cref="IdCycle"/>: the other client crashed in the job manager
/// (0x7ffd40) right after a remote character's id reached 4, ids 1–3 had
/// been fine; a client keeping a character's inventories in four slots by
/// id &amp; 3, of which slot 0 is never filled for a remote character, would
/// do that [guess].
/// </param>
/// <param name="Unknown1">
/// The carried loadout's index in the five-loadout array (field 15/16)
/// [live]: sent as a counter, the Deck crashed at its third spawn equipping
/// a null item (2.12 0x5475b4 reading +0xc4), when the counter reached 3, an
/// empty loadout (the MAG class has three default kits), 2026-11-01.
/// </param>
public readonly record struct InventoryHandle(byte Unknown0, byte Unknown1)
{
    /// <summary>Inventory ids go 1, 2, 3, 1, ... (see <see cref="Unknown0"/>).</summary>
    public const int IdCycle = 3;

    public void Write(ZipperBitWriter writer)
    {
        writer.WriteU8(Unknown0);
        writer.WriteU8(Unknown1);
    }
}

/// <summary>
/// NetInventoryItem, fields 11 and 12, owned by the player's client (reader
/// 0x45875c): u8 (+0), 5 bits (+1), 2 bits (+2), u8 (+3), bool (+4). Modelled
/// for reading the client's updates; the server doesn't send them.
/// </summary>
public readonly record struct NetInventoryItem(byte Unknown0, byte Unknown1, byte Unknown2, byte Unknown3, bool Unknown4)
{
    public static NetInventoryItem Read(ZipperBitReader reader) =>
        new(reader.ReadU8(), (byte)reader.ReadBits(5), (byte)reader.ReadBits(2), reader.ReadU8(), reader.ReadBool());

    /// <summary>As read: inventoryID u8, itemIndex 5 bits, ammoPool 2 bits, ammoCount u8, reloading bool (1.00 Dump's names).</summary>
    public void Write(ZipperBitWriter writer)
    {
        writer.WriteU8(Unknown0);
        writer.WriteBits(Unknown1, 5);
        writer.WriteBits(Unknown2, 2);
        writer.WriteU8(Unknown3);
        writer.WriteBool(Unknown4);
    }
}
