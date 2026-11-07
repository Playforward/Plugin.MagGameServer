using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>The level objectives: their table, net object, message and steps.</summary>
public sealed class ObjectiveTests
{
    private static ObjectiveStates States(MagClientVersion version) => GameData.For(version).ObjectiveStates;

    [Fact]
    public void Both_builds_number_the_states_alike_and_2_12_adds_neutral()
    {
        foreach (MagClientVersion version in new[] { MagClientVersion.Retail, MagClientVersion.Patch212 })
        {
            ObjectiveStates states = States(version);
            Assert.Equal((0, 1, 2, 3, 4, 7), (states.Inactive, states.Deactivated, states.Activating, states.Activated, states.Deactivating, states.Completed));
        }
        Assert.False(States(MagClientVersion.Retail).States.ContainsKey("Neutral"));
        Assert.Equal(13, States(MagClientVersion.Patch212).States["Neutral"]);
    }

    [Fact]
    public void Sabotage_on_cosmodrome_starts_with_uplink_a()
    {
        IReadOnlyList<ObjectiveInfo> objectives = ObjectiveTable.For("mag_cosmodrome_final");
        Assert.Equal(10, objectives.Count);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => (ushort)i), objectives.Select(o => o.Index));
        ObjectiveInfo uplink = objectives[0];
        Assert.Equal(("OBJ_PRI_Uplink_A", "ObjectiveSecureAndHold", 1, "Deactivated"), (uplink.DisplayName, uplink.Class, uplink.OwnerTeam, uplink.InitialState));
        Assert.Equal((3000u, 20000u, 3000u), (uplink.TimeTo("activate"), uplink.TimeTo("complete"), uplink.TimeTo("deactivate")));
        Assert.Empty(ObjectiveTable.For("mag_raven_sup_final"));
    }

    [Fact]
    public void Both_builds_have_the_state_and_two_times_at_2_to_4()
    {
        foreach (MagClientVersion version in new[] { MagClientVersion.Retail, MagClientVersion.Patch212 })
        {
            ObjectiveFields layout = GameData.For(version).NetFields.Objective;
            Assert.Equal((11, 2, 3, 4), (layout.Count, layout.StateActor, layout.ActivationTime, layout.DeactivationTime));
        }
    }

    [Fact]
    public void The_state_struct_is_three_members_in_1_00_and_five_in_2_12()
    {
        Assert.Equal(["u8", "u32", "u16"], GameData.For(MagClientVersion.Retail).NetStructs.StateActor.Select(m => m.Type));
        Assert.Equal(["u8", "u32", "u16", "u8", "u8"], GameData.For(MagClientVersion.Patch212).NetStructs.StateActor.Select(m => m.Type));
    }

    [Fact]
    public void An_objective_update_writes_the_state_raw_and_the_activation_time()
    {
        GameData data = GameData.For(MagClientVersion.Patch212);
        ObjectiveFields layout = data.NetFields.Objective;
        ZipperBitWriter writer = new();
        ObjectiveObject.Write(new FieldWriter(writer), layout, data.NetStructs.StateActor, new ObjectiveState(2, 1234, 7, Team: 1), activationTime: 1234);
        ZipperBitReader reader = new(writer.ToArray());
        Assert.False(reader.ReadBool());                // active: the client made it
        Assert.False(reader.ReadBool());                // owner
        Assert.True(reader.ReadBool());                 // state actor, members raw
        Assert.Equal((2, 1234u, (ushort)7), (reader.ReadU8(), reader.ReadU32(), reader.ReadU16()));
        Assert.Equal((1, 0xff), (reader.ReadU8(), reader.ReadU8()));      // 2.12: the objective's team, then +0xb as the constructors leave it
        Assert.True(reader.ReadBool());
        Assert.Equal(1234u, reader.ReadU32());          // activation time
        for (int field = 4; field < layout.Count; field++)
            Assert.False(reader.ReadBool());
        Assert.True(reader.BitsLeft < 8);
    }

    /// <summary>
    /// Every objective of a level in one update, read back the way the
    /// client does (each object's fields by the build's layouts): the
    /// indices stay in step. Written with 1.00's three-member state, a 2.12
    /// client read the second index as 0x2020 and crashed (2026-11-02).
    /// </summary>
    [Theory]
    [InlineData(MagProtocols.Retail)]
    [InlineData(MagProtocols.Patch212)]
    public void A_level_s_objectives_read_back_in_step(uint protocol)
    {
        MagClientVersion version = MagClientVersion.ForProtocol(protocol)!;
        GameData data = GameData.For(version);
        ObjectiveFields layout = data.NetFields.Objective;
        IReadOnlyList<ObjectiveInfo> objectives = ObjectiveTable.For("mag_remote_comms_final");
        FieldUpdateBuilder builder = new(data.ObjectTypes);
        foreach (ObjectiveInfo objective in objectives)
            builder.Object(data.ObjectTypes.Objective, objective.Index, fields => ObjectiveObject.Write(fields, layout,
                data.NetStructs.StateActor, new ObjectiveState(1, 0x28568, ObjectiveState.NoActor)));
        ZipperBitReader reader = new(builder.Build(version.Messages, 0x15, 0));
        reader.ReadU16();
        FieldUpdateHeader.Read(reader, data.ObjectTypes);
        List<ushort> indices = [];
        while (reader.ReadBool())
        {
            indices.Add(reader.ReadU16());
            for (int field = 0; field < layout.Count; field++)
            {
                if (!reader.ReadBool())
                    continue;
                Assert.Equal(layout.StateActor, field);     // only the state is sent
                foreach (NetStructMember member in data.NetStructs.StateActor)
                    reader.ReadBits(member.Type switch { "u8" => 8, "u16" => 16, "u32" => 32, _ => throw new InvalidOperationException(member.Type) });
            }
        }
        Assert.Equal(objectives.Select(o => o.Index), indices);
    }

    /// <summary>
    /// The objective's team is the level's OwnerTeam, the side that defends
    /// it: sent as 0xff, the client's SetTeam made it 0, the attackers', and
    /// the defender's HUD showed the uplinks lost (2026-11-03).
    /// </summary>
    [Fact]
    public void An_uplink_belongs_to_the_defenders()
    {
        ObjectiveStates states = States(MagClientVersion.Patch212);
        ObjectiveInfo uplink = ObjectiveTable.For("mag_cosmodrome_final")[0];
        ObjectiveRun run = new(uplink, states.Deactivated);
        Assert.Equal((byte)uplink.OwnerTeam!, run.Net.Team);
        Assert.Equal(1, run.Net.Team);
    }

    [Fact]
    public void The_objective_message_is_type_object_id_then_event_actor_trigger()
    {
        MagMessageIds ids = MagClientVersion.Patch212.Messages;
        Assert.Equal(1002, ids.ObjectiveMessage);
        byte[] bytes = new NetObjectiveMessage(0x0D800001, ObjectiveEvents.Accept, 3, 1).Write(ids);
        Assert.Equal("03EA0D800001020003" + "01", Convert.ToHexString(bytes));
        ZipperBitReader reader = new(bytes);
        reader.ReadU16();
        NetObjectiveMessage read = NetObjectiveMessage.Read(reader);
        Assert.Equal((13, (ushort)1, ObjectiveEvents.Accept, (ushort)3, (byte)1), (read.ObjectiveType, read.ObjectiveIndex, read.Event, read.Actor, read.Trigger));
    }

    [Fact]
    public void An_uplink_is_armed_held_defused_and_destroyed_on_its_timers()
    {
        ObjectiveStates states = States(MagClientVersion.Patch212);
        ObjectiveRun run = new(ObjectiveTable.For("mag_cosmodrome_final")[0], states.Deactivated);
        Assert.False(run.Touched);

        run.Start(true, states, actor: 5, now: 1000);
        Assert.Equal((states.Activating, (ushort)5, 1000u), (run.State, run.Actor, run.ActivationTime));
        Assert.False(run.Advance(states, 3999));
        Assert.True(run.Advance(states, 4000));             // 3 s to activate
        Assert.Equal(states.Activated, run.State);

        run.Start(false, states, actor: 9, now: 10000);  // 14 s of the 20 left
        Assert.Equal((states.Deactivating, (ushort)9, 10000u), (run.State, run.Actor, run.DeactivationTime));
        run.Abandon(states, 11000);                          // let go: back to held, the timer resumes
        Assert.Equal((states.Activated, ObjectiveState.NoActor), (run.State, run.Actor));
        Assert.False(run.Advance(states, 24999));
        Assert.True(run.Advance(states, 25000));
        Assert.Equal(states.Completed, run.State);
        Assert.True(run.Touched);
    }

    [Fact]
    public void Letting_go_while_arming_disarms_and_a_finished_defuse_resets()
    {
        ObjectiveStates states = States(MagClientVersion.Patch212);
        ObjectiveRun run = new(ObjectiveTable.For("mag_cosmodrome_final")[0], states.Deactivated);
        run.Start(true, states, 5, 0);
        run.Abandon(states, 1000);
        Assert.Equal((states.Deactivated, ObjectiveState.NoActor, (uint?)null), (run.State, run.Actor, run.StepEndsAt));

        run.Start(true, states, 5, 2000);
        run.Advance(states, 5000);
        run.Start(false, states, 9, 6000);
        Assert.True(run.Advance(states, 9000));             // 3 s to deactivate
        Assert.Equal((states.Deactivated, (ushort)9), (run.State, run.Actor));   // the defuser stays the actor
        Assert.Equal((states.Deactivating, (ushort)9), run.Previous);            // whose step ended
    }

    /// <summary>
    /// SecureAndHold's retake (1.00 target states 0x10923f4/0x1092420,
    /// OnRelease 0x83a884): the owners deactivate a held uplink to retake it
    /// (activate time), it then holds Retaken for the complete time and goes
    /// back to Deactivated; the other side's activate on a Retaken one cancels
    /// the retake (deactivate time) back to Completed, and letting go of
    /// either step puts it back where it was.
    /// </summary>
    [Fact]
    public void A_held_uplink_can_be_retaken_and_the_retake_cancelled()
    {
        ObjectiveStates states = States(MagClientVersion.Patch212);
        ObjectiveRun run = new(ObjectiveTable.For("mag_remote_comms_final")[0], states.Completed);
        Assert.Equal("ObjectiveSecureAndHold", run.Info.Class);
        Assert.Null(run.StartTarget(activate: true, states));                  // attackers can't arm a held one

        Assert.True(run.Start(false, states, actor: 9, now: 0));               // the defenders retake it
        Assert.Equal(states.IdOf("Retaking"), run.State);
        Assert.True(run.Abandon(states, 1000));                                 // let go: still held
        Assert.Equal((states.Completed, (uint?)null), (run.State, run.StepEndsAt));

        run.Start(false, states, 9, 2000);
        Assert.True(run.Advance(states, 5000));                                 // 3 s to retake
        Assert.Equal((states.IdOf("Retaken"), (ushort)9), (run.State, run.Actor));
        Assert.Equal(25000u, run.StepEndsAt);                                   // then it holds 20 s

        Assert.Equal(states.IdOf("CancelRetaken"), run.StartTarget(activate: true, states));
        run.Start(true, states, 5, 10000);                                      // an attacker undoes it, 15 s left
        run.Abandon(states, 11000);                                             // lets go: the hold resumes
        Assert.Equal((states.IdOf("Retaken"), 26000u), (run.State, run.StepEndsAt));
        run.Start(true, states, 5, 12000);
        Assert.True(run.Advance(states, 15000));                                // 3 s to cancel
        Assert.Equal(states.Completed, run.State);

        run.Start(false, states, 9, 16000);
        run.Advance(states, 19000);
        Assert.True(run.Advance(states, 39000));                                // held the 20 s
        Assert.Equal(states.Deactivated, run.State);                            // back in play
        Assert.Equal(states.Activating, run.StartTarget(activate: true, states));
    }

    /// <summary>
    /// Repairing a destroyed roadblock (Acquisition, mag_voz_final objective
    /// 33: TimeToRepairMs 30 s, MinTimeToRepairMs 10 s): one repairer takes
    /// the full time, two half, more never under the minimum; nobody repairing
    /// leaves it destroyed with its progress kept; done, it can be armed again.
    /// </summary>
    [Fact]
    public void A_destroyed_roadblock_is_repaired_by_its_owners_repair_kits()
    {
        ObjectiveStates states = States(MagClientVersion.Patch212);
        ObjectiveInfo roadblock = ObjectiveTable.For("mag_voz_final")[33];
        Assert.Equal(("OBJ_TER_Roadblock", true, 30000u, 10000u), (roadblock.DisplayName, roadblock.CanRepair, roadblock.TimeTo("repair"), roadblock.TimeTo("minRepair")));
        ObjectiveRun run = new(roadblock, states.Completed);
        byte repairing = states.IdOf("Repairing");

        Assert.True(run.Repair(states, actor: 3, now: 0));
        Assert.Equal((repairing, (ushort)3, (byte)0), (run.State, run.Actor, run.Integrity));
        for (uint t = 500; t <= 15000; t += 500)          // one repair kit, a use every 0.5 s
        {
            run.Repair(states, 3, t);
            run.AdvanceRepair(states, t);
        }
        Assert.Equal(0.5f, run.RepairProgress, 3);
        Assert.Equal(50, run.Integrity);

        ObjectiveRun.RepairStep stopped = run.AdvanceRepair(states, 16100);   // nobody for over a second
        Assert.Equal((true, true), (stopped.State, stopped.Integrity));
        Assert.Equal(states.Completed, run.State);
        Assert.Equal(0.5f, run.RepairProgress, 3);                      // kept

        run.Repair(states, 3, 20000);
        run.Repair(states, 4, 20000);
        ObjectiveRun.RepairStep done = default;
        float three = 0, four = 0;
        for (uint t = 20500; !done.State; t += 500)       // two kits: the other half in 7.5 s
        {
            run.Repair(states, 3, t);
            run.Repair(states, 4, t);
            done = run.AdvanceRepair(states, t);
            three += done.Points.GetValueOrDefault((ushort)3);
            four += done.Points.GetValueOrDefault((ushort)4);
            Assert.True(t <= 27500);
        }
        Assert.Equal((25f, 25f), (MathF.Round(three), MathF.Round(four)));   // the other 50 points, shared
        Assert.Equal(states.IdOf("Repaired"), run.State);
        Assert.Equal(states.Activating, run.StartTarget(activate: true, states));   // it can be armed again
    }

    [Fact]
    public void Improved_repairing_counts_for_more()
    {
        ObjectiveStates states = States(MagClientVersion.Patch212);
        ObjectiveRun run = new(ObjectiveTable.For("mag_voz_final")[33], states.Completed);
        run.Repair(states, 1, 0, weight: 1.5f);           // 1 + a kCharModRepairAmount of 0.5
        uint t = 0;
        while (run.State != states.IdOf("Repaired"))
        {
            t += 500;
            run.Repair(states, 1, t, 1.5f);
            run.AdvanceRepair(states, t);
        }
        Assert.Equal(20000u, t);                          // 30 s / 1.5
    }

    [Fact]
    public void No_number_of_repairers_beats_the_minimum_repair_time()
    {
        ObjectiveStates states = States(MagClientVersion.Patch212);
        ObjectiveRun run = new(ObjectiveTable.For("mag_voz_final")[33], states.Completed);
        run.Repair(states, 1, 0);
        uint t = 0;
        while (run.State != states.IdOf("Repaired"))
        {
            t += 500;
            for (ushort actor = 1; actor <= 8; actor++)
                run.Repair(states, actor, t);
            run.AdvanceRepair(states, t);
        }
        Assert.Equal(10000u, t);
    }

    [Fact]
    public void Only_secure_and_hold_objectives_have_a_retake()
    {
        ObjectiveStates states = States(MagClientVersion.Patch212);
        ObjectiveInfo c = ObjectiveTable.For("mag_kennicott_final").Single(o => o.DisplayName == "OBJ_PRI_DATA_CENTER_C");
        Assert.Equal("ObjectiveDemolitionStructural", c.Class);
        Assert.Null(new ObjectiveRun(c, states.Completed).StartTarget(activate: false, states));
        Assert.Null(new ObjectiveRun(c, states.Completed).StartTarget(activate: true, states));
    }

    /// <summary>The state setters keep the integrity byte at 100 and drop it to 0 on Completed: a destroyed target (1.00 0x442320).</summary>
    [Fact]
    public void A_completed_objective_is_no_longer_intact()
    {
        ObjectiveStates states = States(MagClientVersion.Patch212);
        ObjectiveRun run = new(ObjectiveTable.For("mag_cosmodrome_final")[2], states.Deactivated);
        Assert.Equal(ObjectiveRun.Intact, run.Integrity);
        run.Start(true, states, 5, 0);
        run.Advance(states, 3500);
        Assert.Equal((states.Activated, ObjectiveRun.Intact), (run.State, run.Integrity));
        Assert.True(run.Advance(states, 3500 + 45000));      // the 45 s fuse
        Assert.Equal((states.Completed, (byte)0, (bool?)false), (run.State, run.Integrity, run.Repaired));
    }

    [Fact]
    public void The_integrity_and_repaired_fields_are_written_by_role()
    {
        GameData data = GameData.For(MagClientVersion.Patch212);
        ObjectiveFields layout = data.NetFields.Objective;
        Assert.Equal((5, 6), (layout.Repaired, layout.Integrity));
        ZipperBitWriter writer = new();
        ObjectiveObject.Write(new FieldWriter(writer), layout, data.NetStructs.StateActor, new ObjectiveState(7, 1, 2, Team: 1), integrity: 0, repaired: false);
        ZipperBitReader reader = new(writer.ToArray());
        reader.ReadBool(); reader.ReadBool();
        Assert.True(reader.ReadBool());
        reader.ReadBits(8); reader.ReadBits(32); reader.ReadBits(16); reader.ReadBits(8); reader.ReadBits(8);
        Assert.False(reader.ReadBool());                 // activation time
        Assert.False(reader.ReadBool());                 // deactivation time
        Assert.Equal((true, false), (reader.ReadBool(), reader.ReadBool()));   // repaired: false
        Assert.Equal((true, (byte)0), (reader.ReadBool(), reader.ReadU8()));   // integrity: 0
    }

    [Fact]
    public void The_step_ended_message_names_the_objective_as_the_client_does()
    {
        MagMessageIds ids = MagClientVersion.Patch212.Messages;
        int objectiveType = GameData.For(MagClientVersion.Patch212).ObjectTypes.Objective;
        Assert.Equal(0x0D800001u, ObjectiveObject.ObjectId(objectiveType, 1));
        byte[] bytes = new NetObjectiveMessage(ObjectiveObject.ObjectId(objectiveType, 1), ObjectiveEvents.ActivatingExit, 2, 0).Write(ids);
        Assert.Equal("03EA0D800001050002" + "00", Convert.ToHexString(bytes));
    }
}
