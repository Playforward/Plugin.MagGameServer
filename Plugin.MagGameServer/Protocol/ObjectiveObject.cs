using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetObjectGameObjective's fields by role (11 in both builds: active, owner,
/// NetFieldStateActor, u32, u32, bool, u8, u8, u32, int, u32; registration
/// 1.00 0x44fe28, entries at +0xfc, +0x14c, +0x184, +0x1bc, +0x1ec, +0x21c,
/// +0x24c, +0x284, +0x2bc).
/// </summary>
public sealed class ObjectiveFields(IReadOnlyList<NetField> fields)
{
    public IReadOnlyList<NetField> Fields { get; } = fields;
    public int Count => Fields.Count;

    /// <summary>NetFieldStateActor, markup: the state, when it changed and who did it (<see cref="ObjectiveState"/>).</summary>
    public int StateActor => Fields.Single(f => f.Type == "NetFieldStateActor").Index;

    /// <summary>
    /// The first u32 after the state (+0x14c, value +0x168): the net time the
    /// objective started activating. SetStateActivating and SetStateActivated
    /// (1.00 0x4418f8, 0x442958) set it from their time argument when it
    /// differs [C].
    /// </summary>
    public int ActivationTime => U32After(StateActor, 0);

    /// <summary>The second (+0x184, value +0x1a0): the net time it started deactivating (SetStateDeactivating 0x441c7c) [C].</summary>
    public int DeactivationTime => U32After(StateActor, 1);

    /// <summary>
    /// The bool after the times (+0x1bc, 1.00): the state setters clear it on
    /// Completed (0x442320) and on one of Inactive's (0x441fc8), and set it on
    /// Repaired (0x4415a0) [C]. Whether the objective stands repaired [guess].
    /// </summary>
    public int Repaired => Fields.First(f => f.Index > StateActor && f.Type == "bool").Index;

    /// <summary>
    /// The first u8 (+0x1ec, 1.00): 100 from the constructor and every state
    /// setter that touches it, 0 from Completed's (0x442320) [C]: how intact
    /// the objective is, so a demolition target blows up at 0 [guess].
    /// </summary>
    public int Integrity => Fields.First(f => f.Index > StateActor && f.Type == "u8").Index;

    /// <summary>
    /// The int (+0x284, value +0x2a0): the sequence the objective is playing,
    /// an index into its Sequences list. This is what visibly changes a
    /// structure: a demolition target has no mesh of its own; entering
    /// Completed plays sequence 1, which blows it up, and Repaired puts it back.
    /// Zipper's server sets it on entering a state, from the state's
    /// SequenceIndex, unless that is -2 (2.12 0x6a408c → setter 0x3bbf04) [C].
    /// Every client update of the objective passes it to Objective slot 0xc0
    /// (0x3a5b78), which starts the sequence if the index changed [C].
    /// </summary>
    public int Sequence => Fields.Single(f => f.Type == "i").Index;

    /// <summary>The u32 after it (+0x2bc, value +0x2d8): when the sequence started; the setter stamps the net time (0x3bbf04) [C].</summary>
    public int SequenceTime => Fields.First(f => f.Index > Sequence && f.Type == "u32").Index;

    private int U32After(int field, int nth) =>
        Fields.Where(f => f.Index > field && f.Type == "u32").Skip(nth).First().Index;
}

/// <summary>
/// NetFieldStateActor, a markup struct written raw, its members in the
/// build's order (<see cref="NetStructs.StateActor"/>): u8 state
/// (kObjectiveState, <see cref="Battle.ObjectiveStates"/>), u32 the net
/// time the state last changed, u16 the acting character's index; 2.12
/// adds u8 +0xa, the objective's team, and u8 +0xb (getters 0xd0c1e8,
/// 0xd0c1f0). The client (ClientObjective's net resolve, 2.12 0x506a24)
/// passes the team to zGameObjective::Objective slot 24 (0x3a00f4), which
/// stores it at +0x40 and turns anything above 2 into 0, and copies +0xb
/// to the Objective's +0x42 [C]. The Objective's constructor (0x3a6514)
/// starts them at 1 and 0xff [C]. The setter (1.00 0xfc6ccc) stamps the
/// time only when the state changes; the net object's constructor (2.12
/// 0x3c8d18) leaves no actor and 0xff in both bytes [C].
/// </summary>
/// <remarks>
/// Live, 2026-11-02: written with 1.00's three members, a 2.12 client read
/// the next objective's header as the two bytes and crashed. Then, sent as
/// 0xff, the team became 0: on Cosmodrome (team 0 attacking) the
/// defender's HUD showed the uplinks red, held by the attackers, and
/// offered the defender "activate".
/// </remarks>
/// <param name="Team">The team the objective belongs to (the level's OwnerTeam; the side that defends it).</param>
/// <param name="ControlTeam">+0xb, the team a script has reserved it for, copied to the client Objective's +0x42 (<see cref="Battle.ObjectiveRun.ControlTeam"/>); 0xff for none.</param>
public readonly record struct ObjectiveState(byte State, uint ChangedAt, ushort Actor, byte Team = ObjectiveState.DefaultTeam, byte ControlTeam = 0xff)
{
    /// <summary>The actor of an objective nobody is working on.</summary>
    public const ushort NoActor = 0xffff;

    /// <summary>The team zGameObjective::Objective starts with (constructor 2.12 0x3a65f4) [C].</summary>
    public const byte DefaultTeam = 1;

    public void Write(ZipperBitWriter writer, IReadOnlyList<NetStructMember> members)
    {
        if (members is not [{ Type: "u8" }, { Type: "u32" }, { Type: "u16" }, ..])
            throw new InvalidOperationException($"{NetStructs.StateActorName} doesn't start with u8 state, u32 time, u16 actor in this build");
        writer.WriteU8(State);
        writer.WriteU32(ChangedAt);
        writer.WriteU16(Actor);
        if (members.Count > 3)
            WriteU8(writer, members[3], Team);
        if (members.Count > 4)
            WriteU8(writer, members[4], ControlTeam);
        foreach (NetStructMember member in members.Skip(5))
            WriteNone(writer, member);
    }

    private static void WriteU8(ZipperBitWriter writer, NetStructMember member, byte value)
    {
        if (member.Type != "u8")
            throw new InvalidOperationException($"{NetStructs.StateActorName} member at {member.RegisteredAt} is {member.Type}, not the u8 expected");
        writer.WriteU8(value);
    }

    /// <summary>A member the server doesn't know, as the client's constructor leaves it (all bits set).</summary>
    private static void WriteNone(ZipperBitWriter writer, NetStructMember member)
    {
        switch (member.Type)
        {
            case "u8": writer.WriteU8(0xff); break;
            case "u16": writer.WriteU16(0xffff); break;
            case "u32": writer.WriteU32(0xffffffff); break;
            default: throw new InvalidOperationException($"{NetStructs.StateActorName} member of type {member.Type} at {member.RegisteredAt} has no default");
        }
    }
}

/// <summary>The fields of one objective the server changes.</summary>
public static class ObjectiveObject
{
    /// <summary>
    /// Writes the state, the activation and deactivation times when given,
    /// and the integrity and repaired flag the state setters keep (see
    /// <see cref="ObjectiveFields.Integrity"/>). Active and owner are left
    /// alone: each client creates its objectives' net objects itself at
    /// level load (ClientObjective::Initialize, 1.00 0x59e7a8) and a second
    /// activation re-creates an object.
    /// </summary>
    public static void Write(FieldWriter fields, ObjectiveFields layout, IReadOnlyList<NetStructMember> stateMembers, ObjectiveState state,
        uint? activationTime = null, uint? deactivationTime = null, byte? integrity = null, bool? repaired = null,
        int? sequence = null, uint? sequenceTime = null)
    {
        for (int i = 0; i < layout.Count; i++)
        {
            if (i == layout.StateActor)
                fields.Value(writer => state.Write(writer, stateMembers));
            else if (i == layout.ActivationTime && activationTime is { } activation)
                fields.U32(activation);
            else if (i == layout.DeactivationTime && deactivationTime is { } deactivation)
                fields.U32(deactivation);
            else if (i == layout.Integrity && integrity is { } intact)
                fields.U8(intact);
            else if (i == layout.Repaired && repaired is { } flag)
                fields.Bool(flag);
            else if (i == layout.Sequence && sequence is { } playing)
                fields.U32(unchecked((uint)playing));
            else if (i == layout.SequenceTime && sequenceTime is { } started)
                fields.U32(started);
            else
                fields.Unchanged();
        }
    }

    /// <summary>The object id the client gives objective <paramref name="index"/>: its type in the top byte, 0x800000, its index (seen live: 0x0D800000 for objective 0).</summary>
    public static uint ObjectId(int objectiveType, ushort index) => ((uint)objectiveType << 24) | 0x800000u | index;
}

/// <summary>
/// What a <see cref="NetObjectiveMessage"/> says, by its u8 (+6). No names
/// for these are in the client; the values are the ones its senders store
/// (1.00) [C].
/// </summary>
public static class ObjectiveEvents
{
    /// <summary>Client: start working the objective (arm, capture) at a trigger (ClientObjective::StartActivating 0x5b9ec4).</summary>
    public const byte StartActivating = 0;
    /// <summary>Client: start undoing it (defuse) (ClientObjective::StartDeactivating 0x5bf7ac).</summary>
    public const byte StartDeactivating = 1;
    /// <summary>Server: the request is accepted (SimObjective::AcceptObjectiveInteraction 0x8048e0); also the answer to every ActionRelease (HandleReleaseAction 0x807638), which the client waits for before the objective can be worked again.</summary>
    public const byte Accept = 2;
    /// <summary>Server: the request is refused (SimObjective::DenyObjectiveInteraction 0x805b64).</summary>
    public const byte Deny = 3;
    /// <summary>Client: the player let go of the action button (ClientObjective::OnActionRelease 0x5b0760; its u8 is the objective's field 7).</summary>
    public const byte ActionRelease = 4;
    /// <summary>
    /// Server: tells the actor's client to stop working the objective
    /// (SimObjective::InformClientOnActivatingExit 0x80ee80, sent "to client
    /// %u" as the objective leaves the step; the client's
    /// OnActivatingExitMessage: "local player told to stop activating") [C].
    /// Without it the player kept arming or defusing after the step was done
    /// (live, 2026-11-03).
    /// </summary>
    public const byte ActivatingExit = 5;
}

/// <summary>
/// NetMessageObjectiveMessage (1002 in both builds), an object message: after
/// the u16 type comes the u32 id of the objective it is about (0x12dcd4,
/// written by the sender 0x148658 for ids 1000–1499), then the body (marshal
/// 1.00 0x452d30): u8 event (+6, <see cref="ObjectiveEvents"/>), u16 actor
/// (+8: the character's index; the client makes it a handle with
/// | 0x03800000), u8 (+10: the trigger's index in the objective's trigger
/// list when starting) [C]. The id is the objective's object id: its type in
/// the top byte, its index in the low 16 bits (ClientObjective::Initialize,
/// 1.00 0x59c5c0) [C].
/// </summary>
public sealed record NetObjectiveMessage(uint Objective, byte Event, ushort Actor, byte Trigger)
{
    public int ObjectiveType => (int)(Objective >> 24);
    public ushort ObjectiveIndex => (ushort)Objective;

    /// <summary>Reads the message after its type.</summary>
    public static NetObjectiveMessage Read(ZipperBitReader reader) =>
        new(reader.ReadU32(), reader.ReadU8(), reader.ReadU16(), reader.ReadU8());

    public byte[] Write(MagMessageIds ids)
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.ObjectiveMessage);
        writer.WriteU32(Objective);
        writer.WriteU8(Event);
        writer.WriteU16(Actor);
        writer.WriteU8(Trigger);
        return writer.ToArray();
    }
}
