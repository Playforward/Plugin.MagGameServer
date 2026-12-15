using System.Numerics;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>The levels' vehicles and their net objects (docs/PROTOCOL.md, Vehicles).</summary>
public sealed class VehicleTests
{
    private static GameData Data212 => GameData.For(MagClientVersion.Patch212);
    private const string GroundVehicle = "NetObjectGroundVehicle";

    private const string Emplacement = "NetObjectDefensiveEmplacement";

    private static bool CanPlace212(VehicleData vehicle) =>
        vehicle.NetClass is { } netClass && Data212.NetFields.Vehicle(netClass) is { } layout && (layout is { Position: not null, Rotation: not null } || vehicle.IsStationary);

    private static VehicleRun Run(string type, int faction = 0) =>
        new(0, 3, 0, Data212.Vehicles.Find(type, faction)!, new SpawnPosition(100, 10, 200), Quaternion.Identity);

    private static TurretPlan Plan212 => new(Data212.ObjectTypes.SlotsOf(NetObjectTypes.TurretClass), 4, name => Data212.Items.FindByName(name) is { } item ? (ushort)item.Id : null);

    private static VehicleRun Armed(string type, int faction = 0)
    {
        ushort next = 0;
        VehicleData model = Data212.Vehicles.Find(type, faction)!.Data;
        List<TurretRun> turrets = [];
        for (int seat = 0; seat < model.Seats.Count; seat++)
            if (model.Seats[seat].IsGunner)
                turrets.Add(new TurretRun(next++, seat, [1105]));
        return new(0, 3, 0, Data212.Vehicles.Find(type, faction)!, new SpawnPosition(100, 10, 200), Quaternion.Identity, turrets: turrets);
    }

    [Fact]
    public void The_ground_vehicle_fields_are_found_by_type_in_2_12()
    {
        VehicleFields layout = Data212.NetFields.Vehicle(GroundVehicle)!;
        Assert.Equal(21, layout.Count);
        Assert.Equal(3, layout.Token);
        Assert.Equal(4, layout.Kind);
        Assert.Equal(5, layout.State);
        Assert.Equal([6, 7, 8, 9], layout.Turrets);
        Assert.Equal(10, layout.DamageModel);
        Assert.Equal(11, layout.Team);
        Assert.Equal(12, layout.SpawnPoint);
        Assert.Equal(16, layout.Position);
        Assert.Equal(17, layout.Rotation);
        Assert.Equal(19, layout.Throttle);
        // The emplacement has no position: its spawn point places it.
        VehicleFields emplacement = Data212.NetFields.Vehicle(Emplacement)!;
        Assert.Null(emplacement.Position);
        Assert.Equal(12, emplacement.SpawnPoint);
    }

    [Fact]
    public void Acquisition_on_voz_has_the_trucks_apcs_and_transports()
    {
        // Valor attacks Raven's Voz (any pair will do: the model follows each team's PMC).
        int[] factions = [0, 1];
        IReadOnlyList<VehicleRun> vehicles = Vehicles.ForLevel("mag_voz_final", Data212.Vehicles, t => factions[t], CanPlace212);

        VehicleRun[] ground = [.. vehicles.Where(v => v.NetClass == GroundVehicle)];
        Assert.Equal(8, ground.Count(v => v.Model.TypeName == "Truck"));
        Assert.Equal(4, ground.Count(v => v.Model.TypeName == "APC"));
        Assert.Equal(4, ground.Count(v => v.Model.TypeName == "Escort"));
        Assert.Equal(16, ground.Length);
        Assert.Equal(Enumerable.Range(0, 16).Select(i => (ushort)i), ground.Select(v => v.Index));

        VehicleRun truck = vehicles.First(v => v.Model.TypeName == "Truck");
        Assert.Equal(1, truck.Team);
        Assert.Equal("vehicle_fennek", truck.Model.Data.Zrb);   // Raven's
        Assert.Equal(200, truck.Health);                        // 2.12's trucks (1.00: 400)
        Assert.Equal(0xcdccf30au, truck.Model.Token);
        Assert.Equal(35.49f + 1, truck.Position.Y, 0.01f);      // raised by Placement_Y_Offset

        VehicleRun apc = vehicles.First(v => v.Model.TypeName == "APC");
        Assert.Equal(0, apc.Team);
        Assert.Equal("vehicle_stryker", apc.Model.Data.Zrb);    // Valor's
    }

    [Fact]
    public void A_level_rotation_turns_about_y()
    {
        Vector3 forward = Vector3.UnitZ;
        Vector3 Turned(float x, float y, float z) => Vector3.Transform(forward, Vehicles.RotationOf(new Vector3(x, y, z)));

        Vector3 quarter = Turned(0, 90, 0);
        Assert.Equal(1, quarter.X, 0.001f);
        Assert.Equal(0, quarter.Z, 0.001f);

        // (180, a, 180) faces the other way from (0, a, 0), and stays upright.
        Vector3 back = Turned(180, 0, 180);
        Assert.Equal(-1, back.Z, 0.001f);
        Assert.Equal(1, Vector3.Transform(Vector3.UnitY, Vehicles.RotationOf(new Vector3(180, 38.62f, 180))).Y, 0.001f);
    }

    [Fact]
    public void Rotation_is_four_signed_2_8_fixed_point_components()
    {
        ZipperBitWriter writer = new();
        VehicleObject.WriteRotation(writer, new Quaternion(0.5f, -0.25f, 0, 1));
        ZipperBitReader reader = new(writer.ToArray());

        (bool, ulong, ulong) Next() => (reader.ReadBool(), reader.ReadBits(2), reader.ReadBits(8));
        Assert.Equal((false, 0ul, 128ul), Next());  // x 0.5
        Assert.Equal((true, 0ul, 64ul), Next());    // y -0.25
        Assert.Equal((false, 0ul, 0ul), Next());    // z
        Assert.Equal((false, 1ul, 0ul), Next());    // w 1
    }

    [Fact]
    public void The_kind_byte_has_the_pmc_in_its_low_two_bits()
    {
        Assert.Equal(2, VehicleObject.KindByte(2, 0));
        Assert.Equal(0b101, VehicleObject.KindByte(1, 1));
    }

    [Fact]
    public void Creating_a_vehicle_writes_what_it_is_and_where_and_leaves_the_rest()
    {
        VehicleFields layout = Data212.NetFields.Vehicle(GroundVehicle)!;
        ZipperBitWriter writer = new();
        VehicleSpawn spawn = new(0xcdccf30a, 1, 0, 200, 1, new SpawnPosition(343.25f, 36.49f, 707.03f), Quaternion.Identity, 41);
        VehicleObject.WriteCreate(new FieldWriter(writer), layout, spawn);
        ZipperBitReader r = new(writer.ToArray());

        Assert.True(r.ReadBool()); Assert.True(r.ReadBool());                      // 0 active
        Assert.True(r.ReadBool()); Assert.Equal(FieldUpdateHeader.ServerPeer, r.ReadU16()); // 1 owner
        Assert.False(r.ReadBool());                                               // 2 update_rate
        Assert.True(r.ReadBool()); Assert.Equal(0xcdccf30au, r.ReadU32());         // 3 token
        Assert.True(r.ReadBool()); Assert.Equal(1, r.ReadU8());                   // 4 Raven, variant 0
        Assert.True(r.ReadBool()); Assert.Equal(VehicleObject.Spawned, r.ReadU8()); // 5 state
        for (int turret = 0; turret < 4; turret++)
        {
            Assert.True(r.ReadBool()); Assert.Equal(VehicleObject.NoTurret, r.ReadU16()); // 6-9 turrets
        }
        Assert.True(r.ReadBool());                                                // 10 damage model
        Assert.Equal(DamageModel.NoHitZone, r.ReadU8());
        Assert.Equal(800ul, r.ReadBits(16) & 0xfff);                              // 200 hit points in quarters
        r.ReadBits(96);
        Assert.True(r.ReadBool()); Assert.Equal(1, r.ReadU8());                   // 11 team
        Assert.True(r.ReadBool()); Assert.Equal(41, r.ReadU16());                 // 12 spawn point
        for (int field = 13; field <= 15; field++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool()); Assert.Equal(343ul, r.ReadBits(11));            // 16 position
        r.ReadBits(5 + 1 + 16 + 16);
        Assert.True(r.ReadBool());                                                // 17 rotation
        r.ReadBits(3 * 11);
        Assert.Equal((false, 1ul, 0ul), (r.ReadBool(), r.ReadBits(2), r.ReadBits(8))); // w 1
        for (int field = 18; field <= 20; field++)
            Assert.False(r.ReadBool());
    }

    [Fact]
    public void A_bunker_is_made_at_its_spawn_point_without_a_position()
    {
        int[] factions = [0, 1];
        IReadOnlyList<VehicleRun> vehicles = Vehicles.ForLevel("mag_canal_final", Data212.Vehicles, t => factions[t], CanPlace212);

        VehicleRun bunker = vehicles.First(v => v.SpawnPoint == 50);
        Assert.Equal(Emplacement, bunker.NetClass);
        Assert.Equal(1, bunker.Team);
        Assert.True(bunker.Model.Data.IsSpawningVehicle);
        Assert.True(bunker.Model.Data.IsStationary);
        Assert.Equal(16, vehicles.Count(v => v.NetClass == Emplacement));

        ZipperBitWriter writer = new();
        VehicleObject.WriteCreate(new FieldWriter(writer), Data212.NetFields.Vehicle(Emplacement)!,
            new VehicleSpawn(bunker.Model.Token, 1, 0, 175, 1, bunker.Position, bunker.Rotation, bunker.SpawnPoint));
        ZipperBitReader r = new(writer.ToArray());
        r.ReadBits(2);                                                            // 0 active
        r.ReadBits(1 + 16);                                                       // 1 owner
        r.ReadBits(1);                                                            // 2
        r.ReadBits(1 + 32 + 1 + 8 + 1 + 8);                                       // 3 token, 4 kind, 5 state
        r.ReadBits(4 * (1 + 16));                                                 // 6-9 turrets
        r.ReadBits(1 + 8 + 16 + 96);                                              // 10 damage model
        r.ReadBits(1 + 8);                                                        // 11 team
        Assert.True(r.ReadBool()); Assert.Equal(50, r.ReadU16());                 // 12 spawn point
    }

    [Fact]
    public void Helicopters_and_planes_still_are_not_made()
    {
        int[] factions = [0, 1];
        List<string> skipped = [];
        IReadOnlyList<VehicleRun> vehicles = Vehicles.ForLevel("mag_canal_final", Data212.Vehicles, t => factions[t], CanPlace212, skipped.Add);
        Assert.DoesNotContain(vehicles, v => v.Model.TypeName is "Helo" or "LALO");
        Assert.Contains(skipped, s => s.Contains("Helo"));
    }

    [Fact]
    public void No_level_has_more_vehicles_of_a_class_than_the_build_has_slots()
    {
        foreach (string level in SpawnPoints.Levels)
            foreach (var group in Vehicles.ForLevel(level, Data212.Vehicles, t => t, CanPlace212).GroupBy(v => v.NetClass))
                Assert.True(group.Count() <= Data212.ObjectTypes.SlotsOf(group.Key), $"{level}: {group.Count()} {group.Key}");
    }

    [Fact]
    public void Seats_come_from_the_model_one_entry_per_seat()
    {
        VehicleData truck = Data212.Vehicles.Find("Truck", 0)!.Data;
        Assert.Equal(10, truck.Seats.Count);            // driver, turret, eight passengers
        Assert.True(truck.Seats[0].IsDriver);
        Assert.True(truck.Seats[1].IsGunner);
        Assert.False(truck.Seats[2].IsGunner);
        Assert.Equal(13, Data212.Vehicles.Find("DefensiveEmplacement", 0)!.Data.Seats.Count);
    }

    [Fact]
    public void Mount_requests_read_as_the_deck_sent_them()
    {
        // 23:58:06, after the 0x228: vehicle 0x0100000A, seat 0, character 0x03800001.
        NetMountSeat mount = NetMountSeat.Read(new ZipperBitReader(Convert.FromHexString("0100000A0000000003800001")));
        Assert.Equal(1, mount.Vehicle.Type);
        Assert.Equal(10, mount.Vehicle.Index);
        Assert.Equal(0u, mount.Seat);
        Assert.Equal(3, mount.Character.Type);
        Assert.Equal(1, mount.Character.Index);
    }

    [Fact]
    public void A_mounted_state_names_the_vehicle_and_seat_after_the_state_byte()
    {
        ZipperBitWriter writer = new();
        NetCharacterState.Mounted(14, 1, 10, 2).Write(writer);
        Assert.Equal([14, 1, 10, 2], writer.ToArray());
        Assert.Equal(14, Data212.PlayerStates.Mounted);
    }

    [Fact]
    public void The_driver_takes_the_vehicle_and_gives_it_up()
    {
        VehicleRun truck = Run("Truck");
        Assert.Equal(FieldUpdateHeader.ServerPeer, truck.Owner);

        Assert.Null(truck.Mount(5, 0, 2));              // a passenger alone takes it too
        Assert.Equal(5, truck.Owner);
        Assert.Null(truck.Mount(7, 0, 0));              // the driver takes it from them
        Assert.Equal(7, truck.Owner);
        Assert.Null(truck.Mount(9, 0, 3));              // another passenger doesn't
        Assert.Equal(7, truck.Owner);

        Assert.True(truck.Leave(7));
        Assert.Equal(5, truck.Owner);                   // the first still aboard
        Assert.True(truck.Leave(5));
        Assert.True(truck.Leave(9));
        Assert.Equal(FieldUpdateHeader.ServerPeer, truck.Owner);
        Assert.False(truck.Leave(9));
    }

    [Fact]
    public void Seats_are_refused_as_the_vehicle_would()
    {
        VehicleRun truck = Run("Truck");
        Assert.NotNull(truck.Mount(1, 1, 0));           // the other team's
        Assert.NotNull(truck.Mount(1, 0, 99));          // no such seat
        Assert.NotNull(truck.Mount(1, 0, 1));           // a turret seat, with no turret object in this build

        Assert.Null(truck.Mount(1, 0, 0));
        Assert.NotNull(truck.Mount(2, 0, 0));           // taken
        Assert.Null(truck.Mount(1, 0, 2));              // changing seats keeps them aboard once
        Assert.Equal(1, truck.Aboard);
        Assert.Equal(2, truck.SeatOf(1));
    }

    [Fact]
    public void Max_occupancy_counts_though_the_list_has_more_seats()
    {
        VehicleRun truck = Run("Truck");               // ten seats listed, four allowed
        Assert.Null(truck.Mount(1, 0, 0));
        Assert.Null(truck.Mount(2, 0, 2));
        Assert.Null(truck.Mount(3, 0, 3));
        Assert.Null(truck.Mount(4, 0, 4));
        Assert.NotNull(truck.Mount(5, 0, 5));
        Assert.Null(truck.LastFreeSeat());
    }

    [Fact]
    public void Spawning_into_a_bunker_takes_the_last_free_seat()
    {
        VehicleRun bunker = Run("DefensiveEmplacement");
        Assert.Equal(12, bunker.LastFreeSeat());
        Assert.Null(bunker.Mount(1, 0, 12));
        Assert.Equal(11, bunker.LastFreeSeat());
    }

    [Fact]
    public void A_truck_has_no_dismount_points_so_its_rider_stands_beside_it()
    {
        VehicleRun truck = Run("Truck");
        truck.Position = new SpawnPosition(300, 20, 400);
        SpawnPosition beside = truck.DismountPosition();
        Assert.Equal(300 + VehicleRun.DismountOffset, beside.X, 0.01f);
        Assert.Equal(400, beside.Z, 0.01f);
    }

    [Fact]
    public void A_bunker_is_left_by_its_own_dismount_points()
    {
        VehicleRun bunker = new(0, 50, 0, Data212.Vehicles.Find("DefensiveEmplacement", 0)!, new SpawnPosition(100, 16, 200), Quaternion.Identity);
        Assert.Equal(6, bunker.Model.Data.DismountPoints!.Count);

        SpawnPosition first = bunker.DismountPosition();                       // "-6.5 -2 1" in green_defensive_emplacement.zpr
        Assert.Equal(93.5f, first.X, 0.01f);
        Assert.Equal(14, first.Y, 0.01f);
        Assert.Equal(201, first.Z, 0.01f);
        Assert.Equal(106.5f, bunker.DismountPosition(3).X, 0.01f);             // the one asked for
        Assert.Equal(93.5f, bunker.DismountPosition(uint.MaxValue).X, 0.01f);  // "any"
    }

    [Fact]
    public void A_dismount_point_turns_with_the_vehicle()
    {
        VehicleRun bunker = new(0, 50, 0, Data212.Vehicles.Find("DefensiveEmplacement", 0)!, new SpawnPosition(100, 16, 200), Vehicles.RotationOf(new Vector3(0, 90, 0)));
        SpawnPosition first = bunker.DismountPosition();                       // (-6.5, -2, 1) turned 90° about y
        Assert.Equal(101, first.X, 0.01f);
        Assert.Equal(206.5f, first.Z, 0.01f);
    }

    [Fact]
    public void Each_turret_seat_gets_its_own_object_with_its_weapons()
    {
        int[] factions = [0, 1];
        IReadOnlyList<VehicleRun> vehicles = Vehicles.ForLevel("mag_canal_final", Data212.Vehicles, t => factions[t], CanPlace212, null, Plan212);

        Assert.Equal(vehicles.SelectMany(v => v.Turrets).Select(t => t.Index), Enumerable.Range(0, vehicles.Sum(v => v.Turrets.Count)).Select(i => (ushort)i));

        VehicleRun apc = vehicles.First(v => v.Model.TypeName == "APC" && v.Team == 0);
        Assert.Equal(4, apc.Turrets.Count);                                    // the main gun and three gunports
        Assert.Equal(1, apc.Turrets[0].Seat);
        Assert.Equal((ushort)1106, apc.Turrets[0].Items[0]);                   // stryker_maingun
        Assert.Equal(apc.Turrets[1].Items, apc.Turrets[2].Items);              // gunports share their weapon, not their object

        VehicleRun bunker = vehicles.First(v => v.SpawnPoint == 50);
        Assert.Equal(2, bunker.Turrets.Single().Items.Count);                  // the minigun and the rockets
    }

    [Fact]
    public void Every_turret_weapon_is_an_item_of_the_build()
    {
        foreach (VehicleData model in Data212.Vehicles.Types.SelectMany(t => t.Factions.Values).SelectMany(m => m))
            foreach (VehicleTurretData turret in model.Turrets ?? [])
                foreach (string? weapon in new[] { turret.Weapon1, turret.Weapon2 }.Where(w => !string.IsNullOrEmpty(w)))
                    Assert.True(Data212.Items.FindByName(weapon) is not null, $"{model.Name}: {weapon}");
    }

    [Fact]
    public void No_level_has_more_turrets_than_the_build_has_slots()
    {
        foreach (string level in SpawnPoints.Levels)
        {
            List<string> skipped = [];
            Vehicles.ForLevel(level, Data212.Vehicles, t => t, CanPlace212, skipped.Add, Plan212);
            Assert.DoesNotContain(skipped, s => s.Contains("turret slot"));
        }
    }

    [Fact]
    public void A_gunner_takes_the_gun_and_changing_seats_hands_it_back()
    {
        VehicleRun truck = Armed("Truck");
        TurretRun gun = truck.Turrets.Single();

        Assert.Null(truck.Mount(5, 0, 0));                                     // the driver
        Assert.Equal(FieldUpdateHeader.ServerPeer, gun.Operator);
        Assert.Null(truck.Mount(5, 0, gun.Seat));                              // changes to the gun
        Assert.Equal(5, gun.Operator);
        Assert.Equal(1, truck.Aboard);
        Assert.Equal(5, truck.Owner);                                          // still alone, still simulating it
        Assert.Null(truck.Mount(5, 0, 2));                                     // and on to a passenger seat
        Assert.Equal(FieldUpdateHeader.ServerPeer, gun.Operator);

        Assert.Null(truck.Mount(7, 0, gun.Seat));
        Assert.True(truck.Leave(7));
        Assert.Equal(FieldUpdateHeader.ServerPeer, gun.Operator);
    }

    [Fact]
    public void Spawning_into_a_full_bunker_still_finds_its_gun()
    {
        VehicleRun bunker = Armed("DefensiveEmplacement");
        Assert.Equal(12, bunker.LastFreeSeat());
        for (ushort seat = 1; seat <= 12; seat++)
            Assert.Null(bunker.Mount((ushort)(100 + seat), 0, seat == 12 ? 0 : seat));
        Assert.Null(bunker.LastFreeSeat());                                    // MaxOccupancy 12
    }

    [Fact]
    public void A_turret_is_made_with_its_weapons_and_three_inventory_slots()
    {
        TurretFields layout = Data212.NetFields.Turret!;
        Assert.Equal(9, layout.Count);
        Assert.Equal(2, layout.Operator);
        Assert.Equal(3, layout.Yaw);
        Assert.Equal(4, layout.Pitch);
        Assert.Equal(5, layout.Inventory);

        ZipperBitWriter writer = new();
        TurretObject.WriteCreate(new FieldWriter(writer), layout, [1107, 1108], FieldUpdateHeader.ServerPeer);
        ZipperBitReader r = new(writer.ToArray());
        Assert.True(r.ReadBool()); Assert.True(r.ReadBool());                  // 0 active
        Assert.True(r.ReadBool()); Assert.Equal(FieldUpdateHeader.ServerPeer, r.ReadU16()); // 1 owner
        Assert.True(r.ReadBool()); Assert.Equal(FieldUpdateHeader.ServerPeer, r.ReadU16()); // 2 turret_owner
        Assert.False(r.ReadBool()); Assert.False(r.ReadBool());                // 3, 4
        Assert.True(r.ReadBool());                                             // 5 inventory
        Assert.Equal(1, r.ReadU8());
        Assert.True(r.ReadBool()); Assert.Equal(1107ul, r.ReadBits(12));
        Assert.True(r.ReadBool()); Assert.Equal(1108ul, r.ReadBits(12));
        Assert.False(r.ReadBool());                                            // the third slot is empty
        for (int field = 6; field <= 8; field++)
            Assert.False(r.ReadBool());
    }

    [Fact]
    public void A_vehicle_names_its_turrets()
    {
        VehicleFields layout = Data212.NetFields.Vehicle(GroundVehicle)!;
        ZipperBitWriter writer = new();
        VehicleObject.WriteCreate(new FieldWriter(writer), layout,
            new VehicleSpawn(0xcdccf30a, 1, 0, 200, 1, new SpawnPosition(1, 2, 3), Quaternion.Identity, 41, Turrets: [7, 9]));
        ZipperBitReader r = new(writer.ToArray());
        r.ReadBits(2 + 1 + 16 + 1);                                            // 0 active, 1 owner, 2
        r.ReadBits(1 + 32 + 1 + 8 + 1 + 8);                                    // 3 token, 4 kind, 5 state
        Assert.True(r.ReadBool()); Assert.Equal(7, r.ReadU16());
        Assert.True(r.ReadBool()); Assert.Equal(9, r.ReadU16());
        Assert.True(r.ReadBool()); Assert.Equal(VehicleObject.NoTurret, r.ReadU16());
    }

    [Fact]
    public void A_gunners_update_reads_at_each_floats_own_width()
    {
        NetObjectTypes types = Data212.ObjectTypes;
        CharacterFields character = Data212.NetFields.Character;
        TurretFields layout = Data212.NetFields.Turret!;
        int type = types.IdOf(NetObjectTypes.TurretClass);

        ZipperBitWriter writer = new();
        new FieldUpdateHeader(1, 0, 1, 1u << type, 0).Write(writer, types);
        FieldWriter fields = new(writer);
        writer.WriteBool(true);
        writer.WriteU16(3);
        TurretObject.Write(fields, layout, new Dictionary<int, Action<FieldWriter>>
        {
            [layout.Yaw] = f => f.Value(w => w.WriteBits(0x5AB, TurretObject.YawBits)),
            [layout.Pitch] = f => f.Value(w => w.WriteBits(0x2CD, TurretObject.PitchBits)),
            [8] = f => f.U8(9),
        });
        writer.WriteBool(false);

        ClientUpdate update = ClientUpdate.Read(new ZipperBitReader(writer.ToArray()), types, character, null, (type, layout));

        Assert.True(update.Complete, update.StoppedAt);
        ClientObjectUpdate turret = update.Objects.Single();
        Assert.Equal(0x5ABu, turret.TurretYaw);
        Assert.Equal(0x2CDu, turret.TurretPitch);
        Assert.Equal(9, turret.Bytes[8]);
    }

    [Fact]
    public void A_drivers_update_reads_through_to_the_character_after_it()
    {
        NetObjectTypes types = Data212.ObjectTypes;
        CharacterFields character = Data212.NetFields.Character;
        VehicleFields ground = Data212.NetFields.Vehicle(GroundVehicle)!;
        int vehicleType = types.IdOf(GroundVehicle);
        Dictionary<int, VehicleFields> vehicles = new() { [vehicleType] = ground };

        ZipperBitWriter writer = new();
        new FieldUpdateHeader(1, 0, 1, (1u << vehicleType) | (1u << types.Character), 0).Write(writer, types);
        FieldWriter fields = new(writer);

        writer.WriteBool(true);
        writer.WriteU16(10);
        Quaternion turned = new(0, 0.5f, 0, 0.75f);
        VehicleObject.Write(fields, ground, new Dictionary<int, Action<FieldWriter>>
        {
            [ground.Position!.Value] = f => f.Value(new SpawnPosition(343.25f, 36.5f, 707).Write),
            [ground.Rotation!.Value] = f => f.Value(w => VehicleObject.WriteRotation(w, turned)),
            [18] = f => f.Bool(true),
            [ground.Throttle!.Value] = f => f.Value(w => VehicleObject.WriteThrottle(w, 0x155)),
            [20] = f => f.Bool(false),
        });
        writer.WriteBool(false);

        writer.WriteBool(true);
        writer.WriteU16(1);
        CharacterObject.Write(fields, character, new Dictionary<int, Action<FieldWriter>> { [character.Pitch] = f => f.U8(77) });
        writer.WriteBool(false);

        ClientUpdate update = ClientUpdate.Read(new ZipperBitReader(writer.ToArray()), types, character, vehicles);

        Assert.True(update.Complete, update.StoppedAt);
        ClientObjectUpdate vehicle = update.Objects.Single(o => o.Type == vehicleType);
        Assert.Equal(10, vehicle.Index);
        Assert.Equal(343.25f, vehicle.Position!.Value.X);
        Assert.Equal(turned, vehicle.Rotation);
        Assert.Equal(0x155u, vehicle.Throttle);
        Assert.True(vehicle.Flags[18]);
        Assert.False(vehicle.Flags[20]);
        Assert.Equal((byte)77, update.Objects.Single(o => o.Type == types.Character).Pitch);
    }

    [Fact]
    public void Armour_stops_small_arms_and_lets_a_share_of_rockets_through()
    {
        VehicleArmor trucks = Data212.Vehicles.ArmorOf(Data212.Vehicles.Find("Truck", 0)!.Data)!;
        Assert.Equal(25, trucks.Rating);
        Assert.Equal(0, trucks.Reduce(10), 0.01f);                     // a pistol
        Assert.Equal(40 * 0.08f, trucks.Reduce(40), 0.01f);            // a minigun
        Assert.Equal(88, trucks.Reduce(1100), 0.01f);                  // a rocket

        Assert.Equal(65, Data212.Vehicles.ArmorOf(Data212.Vehicles.Find("APC", 0)!.Data)!.Rating);
        Assert.Equal(50, Data212.Vehicles.ArmorOf(Data212.Vehicles.Find("DefensiveEmplacement", 0)!.Data)!.Rating);
    }

    [Fact]
    public void A_vehicle_first_seen_damaged_plays_no_hit_reaction()
    {
        // The Deck rejoined twice with a truck at 24 of 200 and crashed each time: a fresh
        // client takes the drop from full as a hit, and the truck had no rigid body yet.
        VehicleFields layout = Data212.NetFields.Vehicle(GroundVehicle)!;
        ZipperBitWriter writer = new();
        VehicleObject.WriteCreate(new FieldWriter(writer), layout,
            new VehicleSpawn(0xcdccf30a, 1, 0, 24, 1, new SpawnPosition(1, 2, 3), Quaternion.Identity, 41));
        ZipperBitReader r = new(writer.ToArray());
        r.ReadBits(2 + 1 + 16 + 1 + (1 + 32) + (1 + 8) + (1 + 8) + 4 * (1 + 16));  // fields 0-9
        Assert.True(r.ReadBool());
        Assert.Equal(0xb, r.ReadU8() & 0xf);                                       // the zone nibble
        Assert.Equal(24 * 4ul, r.ReadBits(16) & 0xfff);                            // still the real health

        writer = new();
        VehicleObject.WriteDamage(new FieldWriter(writer), layout, 112, null);
        r = new(writer.ToArray());
        for (int field = 0; field < layout.DamageModel; field++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool());
        Assert.Equal(0xb, r.ReadU8() & 0xf);
    }

    [Fact]
    public void A_truck_is_destroyed_once_and_comes_back_whole_at_home()
    {
        VehicleRun truck = Run("Truck");
        truck.Position = new SpawnPosition(300, 20, 400);
        Assert.Null(truck.Mount(1, 0, 0));

        Assert.False(truck.Hurt(100));
        Assert.Equal(100, truck.Health);
        Assert.True(truck.Hurt(100));
        Assert.True(truck.Destroyed);
        Assert.False(truck.Hurt(100));
        Assert.NotNull(truck.Mount(2, 0, 2));                          // nobody gets in
        Assert.Null(truck.LastFreeSeat());

        truck.Leave(1);
        truck.Respawn();
        Assert.False(truck.Destroyed);
        Assert.Equal(200, truck.Health);
        Assert.Equal(100, truck.Position.X);
        Assert.Null(truck.Mount(2, 0, 0));
    }

    [Fact]
    public void A_vehicle_is_taken_away_and_made_again_by_its_active_field()
    {
        VehicleFields layout = Data212.NetFields.Vehicle(GroundVehicle)!;
        ZipperBitWriter writer = new();
        VehicleObject.WriteActive(new FieldWriter(writer), layout, false);
        ZipperBitReader r = new(writer.ToArray());
        Assert.True(r.ReadBool()); Assert.False(r.ReadBool());
        for (int field = 1; field < layout.Count; field++)
            Assert.False(r.ReadBool());
    }

    [Fact]
    public void A_vehicle_being_made_again_is_whole_only_once_it_is_back()
    {
        VehicleRun truck = Run("Truck");
        Assert.True(truck.Hurt(1000));
        truck.RespawnAt = 5000;
        truck.Returning = true;
        Assert.True(truck.Destroyed);
        Assert.Null(truck.LastFreeSeat());
        truck.Respawn();
        Assert.False(truck.Returning);
        Assert.Null(truck.RespawnAt);
        Assert.NotNull(truck.LastFreeSeat());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_soldier_with_no_loadouts_gets_their_PMCs_kits(int faction)
    {
        CharacterClasses classes = Data212.CharacterClasses;
        IReadOnlyList<MagLoadout> kits = classes.Find(faction, classes.Mag)!.DefaultLoadouts.Select(k => new MagLoadout { Items = [.. k] }).ToList();
        MagCharacter soldier = new();
        Assert.True(soldier.TakeDefaultLoadouts(kits));
        // The client counts on until a loadout has no primary (0x6c12c on): this is the menu's size.
        int counted = soldier.Loadouts.TakeWhile(l => l.Items[0] != MagLoadout.Empty).Count();
        Assert.InRange(counted, 1, CharacterInventory.LoadoutCount);
        Assert.Equal(kits.Count, counted);
        Assert.False(soldier.TakeDefaultLoadouts(kits));                // their own stay theirs
    }

    [Fact]
    public void A_soldier_with_a_loadout_of_their_own_keeps_it()
    {
        MagCharacter soldier = new();
        soldier.Loadouts[2].Items[0] = 1079;
        Assert.False(soldier.TakeDefaultLoadouts([new MagLoadout { Items = [.. Enumerable.Repeat((ushort)7, MagLoadout.Slots)] }]));
        Assert.Equal(MagLoadout.Empty, soldier.Loadouts[0].Items[0]);
    }

    [Fact]
    public void A_vehicle_can_be_hurt_by_wire_values()
    {
        VehicleFields layout = Data212.NetFields.Vehicle(GroundVehicle)!;
        ZipperBitWriter writer = new();
        VehicleObject.WriteDamage(new FieldWriter(writer), layout, 0, VehicleObject.Dead);
        ZipperBitReader r = new(writer.ToArray());
        for (int field = 0; field < layout.State; field++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool()); Assert.Equal(VehicleObject.Dead, r.ReadU8());
        for (int field = layout.State + 1; field < layout.DamageModel; field++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool());                                     // the damage model
    }

    private static ProjectileAmmo Rocket => Data212.Ammo.FindProjectile("rocket_green_dumb")!;

    private static FireGrenade FiredAlong(Quaternion aim) =>
        new(new Vector3(100, 50, 100), aim, Vector3.Zero, 1, 1, 0xffffffff, 0x03800001, 0, 0);

    private static PendingRocket FiredAt(Quaternion aim, float ground = 0) =>
        Grenades.Launch(FiredAlong(aim), Rocket, null!, 0, ground);

    [Fact]
    public void A_rocket_does_not_go_off_where_it_was_fired()
    {
        // 01:14:12: two of these went off 1.1 m from the firer and killed them.
        Assert.True(Rocket.DetonatesOnImpact);
        Assert.True(Rocket.IsRocket);
        Assert.Equal(0, Rocket.DetonationTimer);

        PendingRocket rocket = FiredAt(Quaternion.Identity);
        Assert.Null(rocket.Fly(1, []));
        Assert.Equal(180, rocket.At(1).Z, 0.01f);                      // 80 m/s along +Z, no drop
        Assert.Equal(50, rocket.At(1).Y, 0.01f);
    }

    [Fact]
    public void A_rocket_stops_at_what_it_hits_and_only_there()
    {
        PendingRocket rocket = FiredAt(Quaternion.Identity);
        RocketTarget truck = new(new Vector3(100, 50, 140), 3.5f);
        RocketTarget beside = new(new Vector3(110, 50, 120), 3.5f);

        Vector3? at = rocket.Fly(1, [beside, truck]);

        Assert.NotNull(at);
        Assert.Equal(136.5f, at!.Value.Z, 1.5f);
    }

    [Fact]
    public void A_rocket_fired_from_beside_a_bunker_does_not_hit_it_at_once()
    {
        PendingRocket rocket = FiredAt(Quaternion.Identity);
        Assert.Null(rocket.Fly(1, [new RocketTarget(new Vector3(100, 50, 103), 6.5f)]));
    }

    [Fact]
    public void A_rocket_is_not_skipped_past_a_target_by_a_slow_tick()
    {
        PendingRocket rocket = FiredAt(Quaternion.Identity);
        Assert.NotNull(rocket.Fly(5, [new RocketTarget(new Vector3(100, 50, 140), 0.5f)]));
    }

    [Fact]
    public void A_rocket_ends_at_its_range_or_the_ground()
    {
        Assert.Equal(150, FiredAt(Quaternion.Identity).Range);
        Vector3? far = FiredAt(Quaternion.Identity).Fly(5, []);
        Assert.Equal(250, far!.Value.Z, 2f);

        Quaternion down = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 4);
        Vector3? ground = FiredAt(down, 40).Fly(5, []);
        Assert.Equal(40, ground!.Value.Y);
    }

    [Fact]
    public void Charges_wait_for_their_trigger()
    {
        Assert.Contains(Data212.Ammo.Projectile.Ammo, a => a.DetonatesOnTrigger);
        Assert.DoesNotContain(Data212.Ammo.Projectile.Ammo, a => a.DetonatesOnTrigger && a.DetonatesOnImpact);
    }

    [Fact]
    public void A_blast_hurts_a_vehicle_by_its_ammos_vehicle_damage()
    {
        Assert.Equal(1100, Grenades.VehicleDamage(Rocket, 0), 0.01f);
        Assert.Equal(550, Grenades.VehicleDamage(Rocket, Rocket.HalfDamageRadius), 0.01f);
        Assert.Equal(0, Grenades.VehicleDamage(Rocket, Rocket.FullDamageRadius));
    }

    [Fact]
    public void Deferred_work_waits_for_its_time_and_runs_in_order()
    {
        DeferredActions later = new();
        List<string> ran = [];
        later.Add(2000, () => ran.Add("second"));
        later.Add(1500, () => ran.Add("first"));

        later.RunDue(1000);
        Assert.Empty(ran);
        later.RunDue(2000);
        Assert.Equal(["first", "second"], ran);
        later.RunDue(3000);
        Assert.Equal(2, ran.Count);                    // once each
    }

    [Fact]
    public void Deferred_work_can_add_more_for_the_next_tick()
    {
        DeferredActions later = new();
        int ran = 0;
        later.Add(1000, () => later.Add(1000, () => ran++));
        later.RunDue(1000);
        Assert.Equal(0, ran);
        later.RunDue(1000);
        Assert.Equal(1, ran);
    }

    [Fact]
    public void A_dead_vehicle_leaves_its_seat_free_to_empty()
    {
        // Destroying a vehicle doesn't take anyone out by itself: EjectDying still finds them aboard.
        VehicleRun bunker = Armed("DefensiveEmplacement");
        Assert.Null(bunker.Mount(1, 0, 12));
        Assert.True(bunker.Hurt(1000));
        Assert.Equal(12, bunker.SeatOf(1));
        Assert.True(bunker.Leave(1));
    }

    [Fact]
    public void Shooting_a_bunker_knocks_out_its_turret_without_killing_passengers_or_closing_spawn()
    {
        VehicleRun bunker = Armed("DefensiveEmplacement");
        float max = bunker.Model.Data.MaxHitpoints!.Value;
        Assert.Null(bunker.Mount(1, 0, 0));   // gunner
        Assert.Null(bunker.Mount(2, 0, 12));  // passenger spawning inside

        Assert.True(bunker.HurtTurret(max + 10));
        Assert.True(bunker.TurretDestroyed);
        Assert.False(bunker.Destroyed);
        Assert.Equal(0, bunker.Health);
        Assert.Equal([1], bunker.GunnerOccupants);

        // Passenger spawning still works while the roof turret cannot be manned until repaired.
        Assert.True(bunker.Leave(1));
        Assert.Equal(11, bunker.LastFreeSeat());
        Assert.Equal("the turret is destroyed", bunker.Mount(3, 0, 0));

        float partial = bunker.Repair(50, max);
        Assert.Equal(50, partial);
        Assert.True(bunker.TurretDestroyed);
        bunker.Repair(max, max);
        Assert.False(bunker.TurretDestroyed);
        Assert.Null(bunker.Mount(3, 0, 0));
    }
}
