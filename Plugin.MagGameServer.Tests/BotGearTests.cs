using BotBrain.Core;
using BotBrain.Protocol;
using Plugin.MagGameServer.Battle;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Tests;

/// <summary>MAG's gear as the brain is told about it (BotGear.cs, BotBrain WO-v2-equipment).</summary>
public sealed class BotGearTests
{
    private static readonly GameData Data = GameData.For(MagClientVersion.Patch212);
    // 2.12, the build the test server runs: 1.00's skill table has no modifiers extracted (its Resuscitation is empty).
    private static readonly MagSkillTable Table = MagSkillTable.Embedded(MagClientVersion.Patch212);

    [Fact]
    public void The_manifest_describes_gear_by_use_and_effects_with_the_item_files_numbers()
    {
        List<ItemSpec> items = BotGear.Manifest(Data, 30);
        ItemSpec firstAid = items.Single(i => i.Id == BotGear.FirstAid);
        Assert.Equal("self", firstAid.Use);
        Assert.Equal(["heal"], firstAid.Effects!);
        Assert.Equal(0.5f, firstAid.HealShare);   // active_items.lua: 50 % over 3 s
        Assert.Equal(3f, firstAid.EffectS);
        Assert.Equal(7f, firstAid.CooldownS);     // its cooldownTime
        ItemSpec medkit = items.Single(i => i.Id == BotGear.Medkit);
        Assert.Equal("ally", medkit.Use);
        Assert.Contains("revive", medkit.Effects!);
        Assert.Equal(1f, medkit.HealShare);
        ItemSpec frag = items.Single(i => i.Id == BotGear.Frag);
        Assert.Equal(2, frag.Count);               // two a life
        Assert.Equal(3f, frag.FuseS);
        Assert.Equal(9f, frag.BlastM);
        Assert.Equal(30f, items.Single(i => i.Id == BotGear.Smoke).EffectS); // the cloud's m_fDuration
        // No item's name or MAG id reaches the brain: only small manifest ids.
        Assert.All(items, i => Assert.InRange(i.Id, 1, 63));
        // Passive gear and the resupply point (2026-12-10), with passive_items.lua's numbers.
        ItemSpec tracker = items.Single(i => i.Id == BotGear.MotionTracker);
        Assert.Equal("passive", tracker.Use);
        Assert.Equal(["reveal"], tracker.Effects!);
        Assert.Equal(20f, tracker.ReachM);
        Assert.Empty(items.Single(i => i.Id == BotGear.ExplosiveDetector).Targets!); // mines only, not people
        Assert.Equal(["jam"], items.Single(i => i.Id == BotGear.SatelliteJammer).Effects!);
        ItemSpec supply = items.Single(i => i.Id == BotGear.SupplyPoint);
        Assert.Null(supply.Use);
        Assert.Equal(["resupply"], supply.Effects!);
        Assert.True(supply.AreaM > 0);
    }

    [Fact]
    public void The_heavy_kit_takes_passive_gear_by_armory_level_and_supply_points_load_per_level()
    {
        ushort[] heavy = Data.CharacterClasses.Find(0, Data.CharacterClasses.Mag)!.DefaultLoadouts[2];
        Assert.Equal(MagLoadout.Empty, heavy[5]);
        Assert.Equal(MagLoadout.Empty, BotGear.HeavyWithSensor(heavy, Data.Items, 1).Items[5]);
        Assert.Equal("acoustic_locator", Data.Items.Find(BotGear.HeavyWithSensor(heavy, Data.Items, 6).Items[5])!.Name);
        Assert.Equal("explosive_detector", Data.Items.Find(BotGear.HeavyWithSensor(heavy, Data.Items, 30).Items[5])!.Name);
        Assert.Equal("satellite_jammer", Data.Items.Find(BotGear.HeavyWithSensor(heavy, Data.Items, 40).Items[5])!.Name);
        Assert.Contains(BotGear.SatelliteJammer, BotGear.Option(BotGear.HeavyWithSensor(heavy, Data.Items, 40), Data.Items, "heavy", canRevive: true).Items);

        IReadOnlyList<BotGame.SupplyPoint> sver = BotGame.SupplyPointsOf("mag_sver_sup_final");
        Assert.Equal(3, sver.Count);
        BotGame.SupplyPoint s = sver[0];
        Assert.Equal(10f, s.Percent);
        Assert.True(BotGame.InsideSupply(s, s.MagAt));
        Assert.False(BotGame.InsideSupply(s, s.MagAt + new System.Numerics.Vector3(s.Scale.X, 0, 0)));
        // A ring of crates: any side within the radius, not the box's corner.
        float r = MathF.Min(s.Scale.X, s.Scale.Z) / 2;
        Assert.True(BotGame.InsideSupply(s, s.MagAt + new System.Numerics.Vector3(0, 0, -0.95f * r)));
        Assert.False(BotGame.InsideSupply(s, s.MagAt + new System.Numerics.Vector3(0.8f * r, 0, 0.8f * r)));
        Assert.Empty(BotGame.SupplyPointsOf("no_such_level"));
    }

    [Fact]
    public void Each_kit_is_offered_as_its_gun_class_and_gear_and_the_medic_without_the_skill_cannot_revive()
    {
        for (int faction = 0; faction < 3; faction++)
        {
            List<ushort[]> defaults = Data.CharacterClasses.Find(faction, Data.CharacterClasses.Mag)!.DefaultLoadouts;
            ChoiceOption Kit(int i) => BotGear.Option(new MagLoadout { Items = [.. defaults[i]] }, Data.Items, "kit", canRevive: true);
            Assert.Equal([BotGear.Rifle, BotGear.Frag, BotGear.FirstAid], Kit(0).Items);
            Assert.Equal([BotGear.Sniper, BotGear.Smoke, BotGear.FirstAid], Kit(1).Items);
            Assert.Equal([BotGear.MachineGun, BotGear.Rocket, BotGear.RepairKit], Kit(2).Items);
            (MagLoadout medic, MagLoadout engineer) = BotGear.FieldSupport(defaults, Data.Items);
            Assert.Equal([BotGear.Rifle, BotGear.Medkit, BotGear.Smoke], BotGear.Option(medic, Data.Items, "medic", true).Items);
            Assert.Null(BotGear.Option(medic, Data.Items, "medic", true).Without);
            Assert.Equal(["revive"], BotGear.Option(medic, Data.Items, "medic", false).Without!);
            Assert.Equal([BotGear.Rifle, BotGear.RepairKit, BotGear.Frag], BotGear.Option(engineer, Data.Items, "engineer", true).Items);
            (_, MagLoadout seasoned) = BotGear.FieldSupport(defaults, Data.Items, level: 20);
            Assert.Equal([BotGear.Rifle, BotGear.RepairKit, BotGear.Flash], BotGear.Option(seasoned, Data.Items, "engineer", true).Items);
        }
    }

    /// <summary>A medic at heart buys the Resuscitation skill before anything else, so its medkit can revive; others' skills are as before.</summary>
    [Fact]
    public void A_medic_at_heart_buys_resuscitation_first()
    {
        int medics = 0;
        for (ulong seed = 0; seed < 400; seed++)
        {
            Persona persona = Persona.Generate(seed);
            if (GearHabits.Of(persona).Medic < BotPersona.GearMinded)
                continue;
            medics++;
            (uint[] bits, _) = BotPersona.BuySkills(persona, 1, 0, Table);
            MagSkill first = Table.Skills.First(s => s.Factions.FirstOrDefault(f => f.Available)?.Modifiers.ContainsKey("kCharModResuscitatePercent") == true);
            Assert.True((bits[first.Id >> 5] & (1u << (first.Id & 31))) != 0, $"{persona.Name} (medic {GearHabits.Of(persona).Medic:F2}) has no Resuscitation at level 1");
        }
        Assert.True(medics > 40, $"only {medics} of 400 personas are medics at heart");
    }

    /// <summary>E0b: a projectile's token is the client's string hash (crc32 of the lowercased name), checked on a vehicle type's known token.</summary>
    [Fact]
    public void Projectile_tokens_use_the_clients_string_hash()
    {
        Assert.Equal(0x4dd03111u, Plugin.MagGameServer.Protocol.ProjectileObject.TokenOf("APC"));
        Assert.Equal(Plugin.MagGameServer.Protocol.ProjectileObject.TokenOf("apc"), Plugin.MagGameServer.Protocol.ProjectileObject.TokenOf("APC"));
    }

    /// <summary>E0b: the flying grenade other consoles are shown follows the arc to the very point the server sets it off.</summary>
    [Fact]
    public void A_thrown_grenades_shown_position_ends_where_it_goes_off()
    {
        ProjectileAmmo frag = Data.Ammo.FindProjectile("grenade_frag_green_ammo")!;
        Plugin.MagGameServer.Protocol.FireGrenade thrown = new(new System.Numerics.Vector3(10, 101.5f, 20),
            System.Numerics.Quaternion.CreateFromYawPitchRoll(0.3f, -0.4f, 0), default, 4, 1f, 0xffffffff, 0x03800000, 0, 0);
        System.Numerics.Vector3 end = Grenades.Detonation(thrown, frag, 100);
        Assert.Equal(end, Grenades.PositionAt(thrown, frag, 100, frag.DetonationTimer + 1));
        Assert.Equal(thrown.Position, Grenades.PositionAt(thrown, frag, 100, 0));
        System.Numerics.Vector3 mid = Grenades.PositionAt(thrown, frag, 100, 0.3f);
        Assert.True(System.Numerics.Vector3.Distance(mid, thrown.Position) > 3f);
    }

    [Fact]
    public void A_seat_healing_itself_can_be_hashed_compared_and_printed()
    {
        // The 2026-11-23 stack overflow: a self-heal points the seat at itself
        // (Healing.Healer), and the record's generated hash walked that loop
        // when the healer hurt someone (Attackers.Add).
        MagReservation medic = new("key-a", 1, "Medic", 1, 1, DateTime.MaxValue, 1) { Game = null! };
        MagReservation other = new("key-a", 1, "Medic", 1, 1, DateTime.MaxValue, 1) { Game = null! };
        medic.Healing = new HealInProgress(10, 50, medic, 0);
        medic.DownedBy = other;
        other.DownedBy = medic;
        HashSet<MagReservation> attackers = [medic, other];
        Assert.Equal(2, attackers.Count);          // same values, two seats
        Assert.NotEqual(medic, other);
        Assert.Equal(medic, medic);
        Assert.Contains("Medic", medic.ToString());
        Assert.Contains("Medic", medic.Healing.ToString());
        medic.Health = 3;                          // the hash no longer moves with the fields
        Assert.Contains(medic, attackers);
    }
}
