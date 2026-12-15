using System.Numerics;
using BotBrain.Protocol;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;

namespace Plugin.MagGameServer.Tests;

/// <summary>Leaders in the MAG body (MagGameComponent.Leaders.cs, BotGame.Leaders.cs): appointment, platoons, the 0x217 messages, the squad object's fields and strikes.</summary>
public sealed class BotLeaderTests
{
    /// <summary>A seat; its soldier at <paramref name="level"/> (bots 70 by default, people 15: every leader role needs 15).</summary>
    private static MagReservation Seat(int n, int team, int squad, bool bot = true, int? level = null) =>
        new($"p-{n}", bot ? -(1000 + n) : n + 1, $"P{n}", 1, 0, DateTime.MaxValue, 0)
        {
            Game = null!, Team = team, SquadIndex = (ushort)squad, IsBot = bot, CharacterCreated = true, ClientIndex = (ushort)n,
            Character = new MagCharacter { Name = $"P{n}", Level = (byte)(level ?? (bot ? 70 : 15)) },
        };

    /// <summary>Strong standing for every seat: at level 70, 528 leadership points, enough for any role.</summary>
    private static void Veterans(MagGameComponent.GameLeaders leaders, IEnumerable<MagReservation> seats)
    {
        foreach (MagReservation s in seats)
            leaders.Standing[s] = 0.8f;
    }

    /// <summary>
    /// The wiki's requirements [data]: every leader role needs level 15, a
    /// platoon leader 100 leadership points, an OIC 350. A person below 15
    /// never leads, even a squad of people only; a squad with nobody at 15
    /// has no leader; a squad leader short of the points never leads the
    /// platoon (owner, 2026-12-03: "I should not be squad leader or leader of
    /// any kind since im not level 15").
    /// </summary>
    [Fact]
    public void Leaders_need_level_15_and_the_wikis_leadership_points()
    {
        MagGameComponent.GameLeaders leaders = new();
        List<MagReservation> people = [Seat(0, 0, 0, bot: false, level: 12), Seat(1, 0, 0, bot: false, level: 9)];
        MagGameComponent.Appoint(leaders, people, 1, PlatoonOf);
        Assert.DoesNotContain(people, s => leaders.Rank.GetValueOrDefault(s) >= Ranks.SquadLeader);

        leaders = new();
        List<MagReservation> rookies = [.. Enumerable.Range(0, 8).Select(i => Seat(i, 0, 0, level: 14))];
        MagGameComponent.Appoint(leaders, rookies, 1, PlatoonOf);
        Assert.DoesNotContain(rookies, s => leaders.Rank.GetValueOrDefault(s) >= Ranks.SquadLeader);

        // Level 20 at average standing: 24 points, a squad leader and no more.
        leaders = new();
        List<MagReservation> squad = [.. Enumerable.Range(0, 8).Select(i => Seat(i, 0, 0, level: 20))];
        MagGameComponent.Appoint(leaders, squad, 1, PlatoonOf);
        Assert.Single(squad, s => leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader);
        Assert.DoesNotContain(squad, s => leaders.Rank.GetValueOrDefault(s) >= Ranks.PlatoonLeader);

        // Points: level 40 at standing 0.5 is 150 (a platoon leader, not an OIC).
        leaders = new();
        MagReservation captain = Seat(0, 0, 0, level: 40);
        leaders.Standing[captain] = 0.5f;
        Assert.Equal(150, MagGameComponent.LeadershipPointsOf(leaders, captain));
        Assert.Equal(0, MagGameComponent.LeadershipPointsOf(leaders, Seat(1, 0, 0, bot: false, level: 70)));
    }

    /// <summary>MAG 2.12's shape: 16 squads a company, 4 to a platoon.</summary>
    private static int PlatoonOf(ushort squad) => squad % 16 / 4;

    /// <summary>
    /// Every squad gets one squad leader, every platoon one platoon leader
    /// picked from its squad leaders, and a team of three platoons or more an
    /// OIC; the squad that gave up its leader to the platoon gets another of
    /// its own (in MAG the platoon leader is in a squad but doesn't lead it);
    /// a second pass changes nothing, and a leader who leaves is replaced.
    /// </summary>
    [Fact]
    public void Every_squad_and_platoon_gets_a_leader_and_three_platoons_an_oic()
    {
        MagGameComponent.GameLeaders leaders = new();
        // Team 0: 12 squads of 8 (three platoons); team 1: 4 squads (one platoon).
        List<MagReservation> seats = [];
        for (int squad = 0; squad < 12; squad++)
            for (int i = 0; i < 8; i++)
                seats.Add(Seat(seats.Count, 0, squad));
        for (int squad = 16; squad < 20; squad++)
            for (int i = 0; i < 8; i++)
                seats.Add(Seat(seats.Count, 1, squad));
        Veterans(leaders, seats);
        List<ushort> changed = MagGameComponent.Appoint(leaders, seats, 2, PlatoonOf);
        Assert.Equal(16, changed.Count);
        foreach (IGrouping<ushort, MagReservation> squad in seats.GroupBy(s => s.SquadIndex))
            Assert.Single(squad, s => leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader);
        // The platoon leaders' and the OIC's squads keep a squad leader of their own.
        foreach (MagReservation boss in seats.Where(s => leaders.Rank.GetValueOrDefault(s) >= Ranks.PlatoonLeader))
            Assert.Single(seats, s => s.SquadIndex == boss.SquadIndex && leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader);
        Assert.Equal(3, seats.Count(s => s.Team == 0 && leaders.Rank.GetValueOrDefault(s) >= Ranks.PlatoonLeader));
        Assert.Single(seats, s => s.Team == 0 && leaders.Rank.GetValueOrDefault(s) == Ranks.Commander);
        Assert.Single(seats, s => s.Team == 1 && leaders.Rank.GetValueOrDefault(s) == Ranks.PlatoonLeader);
        Assert.DoesNotContain(seats, s => s.Team == 1 && leaders.Rank.GetValueOrDefault(s) == Ranks.Commander);
        Assert.Empty(MagGameComponent.Appoint(leaders, seats, 2, PlatoonOf));
        MagReservation gone = seats.First(s => s.SquadIndex == 5 && leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader);
        seats.Remove(gone);
        Assert.Equal([(ushort)5], MagGameComponent.Appoint(leaders, seats, 2, PlatoonOf));
        Assert.Single(seats, s => s.SquadIndex == 5 && leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader);
    }

    /// <summary>The pick is weighted by standing (squared): over many squads the strong lead far more often than the weak, but not always. A bot leads a squad that has one (owner, 2026-12-03: the person wants targets called); a squad of people only is led by one of them.</summary>
    [Fact]
    public void Leaders_are_picked_by_standing_and_a_bot_leads_where_there_is_one()
    {
        int strong = 0, weak = 0, people = 0, squads = 400;
        for (int k = 0; k < squads; k++)
        {
            MagGameComponent.GameLeaders leaders = new();
            List<MagReservation> squad = [.. Enumerable.Range(0, 7).Select(i => Seat(i, 0, 0)), Seat(7, 0, 0, bot: false)];
            for (int i = 0; i < 7; i++)
                leaders.Standing[squad[i]] = i == 0 ? 0.9f : i == 1 ? 0.1f : 0.4f;
            MagGameComponent.Appoint(leaders, squad, 1, PlatoonOf);
            // The first pick (one squad is its platoon: the pick leads the platoon when it has the points,
            // and the squad gets a second; without them it stays the squad's leader).
            MagReservation leader = squad.SingleOrDefault(s => leaders.Rank.GetValueOrDefault(s) >= Ranks.PlatoonLeader)
                ?? squad.Single(s => leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader);
            strong += leader == squad[0] ? 1 : 0;
            weak += leader == squad[1] ? 1 : 0;
            people += leader == squad[7] ? 1 : 0;
        }
        Assert.InRange(strong, squads / 5, squads * 2 / 3);
        Assert.InRange(weak, 0, squads / 25);
        Assert.Equal(0, people);

        MagGameComponent.GameLeaders alone = new();
        List<MagReservation> humans = [Seat(0, 0, 0, bot: false), Seat(1, 0, 0, bot: false)];
        MagGameComponent.Appoint(alone, humans, 1, PlatoonOf);
        Assert.Contains(humans, s => alone.Rank.GetValueOrDefault(s) >= Ranks.SquadLeader);
    }

    /// <summary>Bots fill each platoon's squads but its last, platoon by platoon, then the last squads: one platoon in a 32-a-side mode (as before), two in Interdiction's 64, four in Domination's 128.</summary>
    [Fact]
    public void Bots_fill_every_platoon_the_mode_needs()
    {
        Assert.Equal(1, MagGameComponent.PlatoonsFor(32, 4, 4));
        Assert.Equal(2, MagGameComponent.PlatoonsFor(64, 4, 4));
        Assert.Equal(4, MagGameComponent.PlatoonsFor(128, 4, 4));
        Assert.Equal([0, 1, 2, 3], MagGameComponent.SquadFillOrder(0, 16, 4, 1));
        Assert.Equal([16, 17, 18, 20, 21, 22, 19, 23], MagGameComponent.SquadFillOrder(1, 16, 4, 2));
        Assert.Equal(16, MagGameComponent.SquadFillOrder(0, 16, 4, 4).Count);
    }

    private static ZipperBitReader Record(params byte[] body)
    {
        ZipperBitWriter w = new();
        w.WriteU16(0x217);
        foreach (byte b in body)
            w.WriteU8(b);
        ZipperBitReader r = new(w.ToArray());
        r.ReadU16();
        return r;
    }

    /// <summary>2.12 sends both NetMessageSquadTaggedObject and NetMessageSquadPlatoonFrago as 0x217: four bytes of body is a mark (u32 handle), six a platoon order (u32 handle, u16 squad).</summary>
    [Fact]
    public void A_0x217_record_is_a_mark_or_a_platoon_order_by_its_length()
    {
        Assert.Equal((false, 0x0D800002u, (ushort)0), MagGameComponent.ReadSquadOrder(6, Record(0x0D, 0x80, 0x00, 0x02)));
        Assert.Equal((true, 0x0D800001u, (ushort)17), MagGameComponent.ReadSquadOrder(8, Record(0x0D, 0x80, 0x00, 0x01, 0x00, 0x11)));
        Assert.Equal((false, uint.MaxValue, (ushort)0), MagGameComponent.ReadSquadOrder(6, Record(0xFF, 0xFF, 0xFF, 0xFF)));
        Assert.Null(MagGameComponent.ReadSquadOrder(4, Record(0x01, 0x02)));
    }

    /// <summary>
    /// The squad object with a leader, a mark and a platoon order, field by
    /// field in 2.12's order: active, owner, eight members, the leader u16, the
    /// spawn u16, an unchanged u16, the mark u32, three unchanged (Vector, bool,
    /// bool), the platoon order u32. Without them it is written as before.
    /// </summary>
    [Fact]
    public void The_squad_object_carries_its_leader_mark_and_platoon_order_in_212s_field_order()
    {
        ZipperBitWriter w = new();
        new SquadObject { Index = 3, Members = [5, 9], SpawnPoint = 7, Leader = 9, Tag = 0x0D800001, PlatoonFrago = 0x0D800002, HasPlatoonFrago = true }
            .Write(new FieldWriter(w));
        ZipperBitReader r = new(w.ToArray());
        Assert.True(r.ReadBool()); Assert.True(r.ReadBool());           // active
        Assert.True(r.ReadBool()); r.ReadU16();                          // owner
        Assert.True(r.ReadBool()); Assert.Equal(5, r.ReadU16());         // members
        Assert.True(r.ReadBool()); Assert.Equal(9, r.ReadU16());
        for (int i = 2; i < SquadObject.MemberSlots; i++)
            Assert.False(r.ReadBool());
        Assert.True(r.ReadBool()); Assert.Equal(9, r.ReadU16());         // leader
        Assert.True(r.ReadBool()); Assert.Equal(7, r.ReadU16());         // spawn point
        Assert.False(r.ReadBool());                                      // u16 +0x304
        Assert.True(r.ReadBool()); Assert.Equal(0x0D800001u, r.ReadU32()); // mark
        Assert.False(r.ReadBool()); Assert.False(r.ReadBool()); Assert.False(r.ReadBool());
        Assert.True(r.ReadBool()); Assert.Equal(0x0D800002u, r.ReadU32()); // platoon order

        // 1.00 has no platoon order field: it stops after the mark.
        ZipperBitWriter old = new();
        new SquadObject { Index = 3, Members = [5], SpawnPoint = 7, Tag = 1, PlatoonFrago = 2, HasPlatoonFrago = false }.Write(new FieldWriter(old));
        ZipperBitWriter plain = new();
        new SquadObject { Index = 3, Members = [5], SpawnPoint = 7 }.Write(new FieldWriter(plain));
        Assert.True(old.ToArray().Length > plain.ToArray().Length);
        Assert.True(old.ToArray().Length < w.ToArray().Length);
    }

    /// <summary>
    /// The platoon and company objects in 2.12's field order: active and owner
    /// only when created, then 8 (company: 9) unchanged ability data, the
    /// leader u16, and the 4 (company: 3) unchanged fields after it.
    /// </summary>
    [Fact]
    public void Platoon_and_company_objects_carry_the_leader_after_their_ability_data()
    {
        foreach ((UnitObject unit, int abilities, int after) in new[]
        {
            (UnitObject.Platoon(2, 41, create: true), 8, 4),
            (UnitObject.Company(1, 41, create: true), 9, 3),
        })
        {
            ZipperBitWriter w = new();
            unit.Write(new FieldWriter(w));
            ZipperBitReader r = new(w.ToArray());
            Assert.True(r.ReadBool()); Assert.True(r.ReadBool());                       // active
            Assert.True(r.ReadBool()); Assert.Equal(FieldUpdateHeader.ServerPeer, r.ReadU16()); // owner
            for (int i = 0; i < abilities; i++)
                Assert.False(r.ReadBool());                                              // ability data
            Assert.True(r.ReadBool()); Assert.Equal(41, r.ReadU16());                    // leader
            for (int i = 0; i < after; i++)
                Assert.False(r.ReadBool());                                              // masks, s8
            Assert.Equal(2 + 17 + abilities + 17 + after, w.BitLength);
        }
        ZipperBitWriter update = new();
        UnitObject.Platoon(2, UnitObject.NoLeader, create: false).Write(new FieldWriter(update));
        ZipperBitReader u = new(update.ToArray());
        Assert.False(u.ReadBool()); Assert.False(u.ReadBool());                         // active, owner unchanged
        for (int i = 0; i < 8; i++)
            Assert.False(u.ReadBool());
        Assert.True(u.ReadBool()); Assert.Equal(0xffff, u.ReadU16());
    }

    /// <summary>
    /// Each platoon with a player in it is led by its platoon leader (or the
    /// OIC, who leads its own platoon), none where nobody is appointed; each
    /// company by its OIC. Net indexes are squad / 4 and squad / 16.
    /// </summary>
    [Fact]
    public void Platoon_and_company_leaders_are_the_appointed_characters()
    {
        MagGameComponent.GameLeaders leaders = new();
        List<MagReservation> seats = [];
        for (int squad = 0; squad < 12; squad++)
            for (int i = 0; i < 2; i++)
                seats.Add(Seat(seats.Count, 0, squad));
        for (int i = 0; i < 2; i++)
            seats.Add(Seat(seats.Count, 1, 20));
        Veterans(leaders, seats);
        MagGameComponent.Appoint(leaders, seats.Where(s => s.Team == 0).ToList(), 2, PlatoonOf);
        (Dictionary<ushort, ushort> platoons, Dictionary<ushort, ushort> companies) = MagGameComponent.UnitLeaders(leaders, seats, 4, 16);
        Assert.Equal([0, 1, 2, 5], platoons.Keys.Order().Select(k => (int)k));
        Assert.Equal([0, 1], companies.Keys.Order().Select(k => (int)k));
        for (ushort p = 0; p < 3; p++)
        {
            MagReservation pl = Assert.Single(seats, s => s.SquadIndex / 4 == p && leaders.Rank.GetValueOrDefault(s) >= Ranks.PlatoonLeader);
            Assert.Equal(pl.CharacterIndex, platoons[p]);
        }
        MagReservation oic = Assert.Single(seats, s => leaders.Rank.GetValueOrDefault(s) == Ranks.Commander);
        Assert.Equal(oic.CharacterIndex, companies[0]);
        Assert.Equal(UnitObject.NoLeader, platoons[5]);   // team 1: nobody appointed
        Assert.Equal(UnitObject.NoLeader, companies[1]);
    }

    /// <summary>Each leader's own cooldown per ability, and the team's 20 s after any strike; another team is not held up.</summary>
    [Fact]
    public void Strikes_keep_their_own_and_the_shared_cooldown()
    {
        MagGameComponent.GameLeaders leaders = new();
        MagReservation a = Seat(1, 0, 0), b = Seat(2, 0, 1), enemy = Seat(3, 1, 16);
        MagGameComponent.LeaderAbility cluster = MagGameComponent.AbilitiesFor(MagGameTypes.Acquisition, 0).First(x => x.Label == "cluster bombs");
        Assert.True(MagGameComponent.TryStrike(leaders, a, cluster, default, 1000));
        Assert.False(MagGameComponent.TryStrike(leaders, b, cluster, default, 1000 + 19_000));  // the team's 20 s
        Assert.True(MagGameComponent.TryStrike(leaders, enemy, cluster, default, 1000 + 1_000)); // the other team is free
        Assert.True(MagGameComponent.TryStrike(leaders, b, cluster, default, 1000 + 21_000));
        Assert.False(MagGameComponent.TryStrike(leaders, a, cluster, default, 1000 + 60_000));  // its own 300 s
        Assert.True(MagGameComponent.TryStrike(leaders, a, cluster, default, 1000 + 301_000));
        Assert.Equal(4, leaders.Strikes.Count);
        Assert.Equal(1000u + 9_000, leaders.Strikes[0].LandAt); // cluster bombs land 9 s after the call [data]
    }

    /// <summary>
    /// Leadership perks as the game's table has them (character_leadership_abilities):
    /// near a squad leader its four, near a platoon leader those and four more, near
    /// the OIC all eleven; applied by the server: a strike's blast, the time to arm a
    /// charge (owner, 2026-12-04: "start perks").
    /// </summary>
    [Fact]
    public void Leadership_perks_stack_by_level_and_the_server_applies_them()
    {
        Assert.Empty(MagGameComponent.PerksOf(0));
        Assert.Equal(4, MagGameComponent.PerksOf(1).Count);
        Assert.Equal(8, MagGameComponent.PerksOf(2).Count);
        Assert.Equal(11, MagGameComponent.PerksOf(3).Count);
        Assert.Equal(0.25, MagGameComponent.PerksOf(1)["kCharModIncapacitatedTime"], 3);   // Stay With Me
        Assert.Equal(-0.2, MagGameComponent.PerksOf(2)["kCharModExplosiveDamageTaken"], 3); // Battle Hardened
        Assert.Equal(-0.3, MagGameComponent.PerksOf(2)["kCharModDemolitionTime"], 3);      // Cut the Blue Wire
        Assert.Equal(-0.1, MagGameComponent.PerksOf(3)["kCharModDamageTaken"], 3);         // Take the Pain
        Assert.Equal(0.25, MagGameComponent.PerksOf(3)["kCharModIncapacitatedTime"], 3);  // still there at the top

        MagGameComponent.LeaderAbility cluster = MagGameComponent.AbilitiesFor(MagGameTypes.Acquisition, 0).First(x => x.Label == "cluster bombs");
        MagReservation caller = Seat(1, 0, 0), bot = Seat(2, 1, 16);
        float plain = MagGameComponent.StrikeDamage(bot, caller, cluster, 5);
        bot.Perks = MagGameComponent.PerksOf(2);
        Assert.Equal(plain * 0.8f, MagGameComponent.StrikeDamage(bot, caller, cluster, 5), 2);
        Assert.Equal(1f + (float)bot.Perks["kCharModIncapacitatedTime"], 1f + bot.Modifier("kCharModIncapacitatedTime"), 3);
    }

    /// <summary>
    /// The squad that holds its platoon's leader is the one whose announced
    /// abilities crash a client (2026-12-04, five crash dumps): the server can
    /// tell it from the ranks.
    /// </summary>
    [Fact]
    public void The_platoon_leaders_squad_is_known_by_rank()
    {
        MagGameComponent.GameLeaders leaders = new();
        List<MagReservation> seats = [.. Enumerable.Range(0, 16).Select(i => Seat(i, 0, i / 8))];
        Veterans(leaders, seats);
        MagGameComponent.Appoint(leaders, seats, 1, PlatoonOf);
        MagReservation pl = seats.Single(s => leaders.Rank.GetValueOrDefault(s) >= Ranks.PlatoonLeader);
        ushort other = (ushort)(pl.SquadIndex == 0 ? 1 : 0);
        Assert.True(MagGameComponent.SquadHoldsPlatoonLeader(leaders, seats, pl.SquadIndex));
        Assert.False(MagGameComponent.SquadHoldsPlatoonLeader(leaders, seats, other));
    }

    /// <summary>A strike hurts the other side's bots by distance, never its own side, and people only when <see cref="MagGameComponent.StrikesHurtPeople"/> is on (off by default: the client is not told a strike is coming).</summary>
    [Fact]
    public void Strikes_hurt_the_other_sides_bots_and_people_only_when_switched_on()
    {
        MagGameComponent.LeaderAbility cluster = MagGameComponent.AbilitiesFor(MagGameTypes.Acquisition, 0).First(x => x.Label == "cluster bombs");
        MagReservation caller = Seat(1, 0, 0), bot = Seat(2, 1, 16), mate = Seat(3, 0, 0), person = Seat(4, 1, 16, bot: false);
        Assert.False(MagGameComponent.StrikesHurtPeople);
        Assert.Equal(150f, MagGameComponent.StrikeDamage(bot, caller, cluster, 5));
        Assert.InRange(MagGameComponent.StrikeDamage(bot, caller, cluster, 25), 1f, 149f);
        Assert.Equal(0f, MagGameComponent.StrikeDamage(bot, caller, cluster, 31));
        Assert.Equal(0f, MagGameComponent.StrikeDamage(mate, caller, cluster, 5));
        Assert.Equal(0f, MagGameComponent.StrikeDamage(person, caller, cluster, 5));
        try
        {
            MagGameComponent.StrikesHurtPeople = true;
            Assert.Equal(150f, MagGameComponent.StrikeDamage(person, caller, cluster, 5));
        }
        finally
        {
            MagGameComponent.StrikesHurtPeople = false;
        }
    }

    /// <summary>The leaders' abilities by mode and side, from 2.12's global_ability_properties (Data/v212/mag-abilities.json): the orders always; each mode's command lists per team [data]; Sabotage's lists are empty [data].</summary>
    [Fact]
    public void Each_mode_and_side_gets_its_command_abilities()
    {
        static string[] Labels(string mode, int team) => [.. MagGameComponent.AbilitiesFor(mode, team).Select(a => a.Label)];
        string[] orders = ["squad FRAGO", "platoon FRAGO", "mark vehicle"];
        Assert.Equal(orders, Labels(MagGameTypes.Sabotage, 0));
        Assert.Equal([.. orders, "cluster bombs", "recon UAV", "precision strike", "strafing run"], Labels(MagGameTypes.Acquisition, 0));
        Assert.Equal([.. orders, "mortar barrage", "guided artillery", "sensor", "gas"], Labels(MagGameTypes.Acquisition, 1));
        Assert.Equal([.. orders, "mortar barrage", "guided artillery", "gas"], Labels(MagGameTypes.Interdiction, 0));
        Assert.Equal(Labels(MagGameTypes.Interdiction, 0), Labels(MagGameTypes.Interdiction, 1));
        // Each command ability carries its 2.12 MagAbilityType; squad leaders' and platoon leaders' are told apart by rank.
        Assert.Equal([(1, false), (5, false), (3, true), (7, true)],
            MagGameComponent.AbilitiesFor(MagGameTypes.Acquisition, 0).Where(a => a.Type > 0).Select(a => (a.Type, a.Platoon)));
        // One id per kind on both sides, in the manifest's ability range (CommandKind separates abilities from items and seats).
        List<MagGameComponent.LeaderAbility> both = [.. MagGameComponent.AbilitiesFor(MagGameTypes.Acquisition, 0), .. MagGameComponent.AbilitiesFor(MagGameTypes.Acquisition, 1)];
        Assert.All(both, a => Assert.InRange(a.Id, MagGameComponent.AbilityBase, ushort.MaxValue));
        Assert.All(both.GroupBy(a => a.Id), g => Assert.Single(g.Select(a => a.Label).Distinct()));
        AbilitySpec spec = MagGameComponent.AbilitiesFor(MagGameTypes.Acquisition, 0).First(a => a.Label == "precision strike").Spec(0);
        Assert.Equal((Ranks.PlatoonLeader, 300f, 9.2f), (spec.Rank, spec.CooldownS, spec.DelayS));
        Assert.Equal([0], spec.Teams!);
    }

    [Fact]
    public void Domination_structures_have_wide_enough_reach_for_bots_to_plant()
    {
        foreach (string subType in new[] { "Fortification", "Gate", "Bridge", "AntiAircraft", "SensorNetwork", "Mortar", "MotorPool", "DefensiveEmplacement" })
            Assert.True(BotObjectives.StructureReach(subType) >= 6f, $"{subType} reach was {BotObjectives.StructureReach(subType)}");
    }

    [Fact]
    public void Domination_three_platoons_appoints_an_oic_below_commander_points()
    {
        MagGameComponent.GameLeaders leaders = new();
        List<MagReservation> seats = [];
        for (int squad = 0; squad < 12; squad++)
            for (int i = 0; i < 4; i++)
                seats.Add(Seat(seats.Count, 0, squad, level: 35)); // at standing 0.5: 120 pts (>= 100 PL, < 350 OIC)
        foreach (MagReservation s in seats)
            leaders.Standing[s] = 0.5f;

        MagGameComponent.Appoint(leaders, seats, 2, PlatoonOf);

        Assert.Single(seats, s => s.Team == 0 && leaders.Rank.GetValueOrDefault(s) == Ranks.Commander);
        Assert.Equal(3, seats.Count(s => s.Team == 0 && leaders.Rank.GetValueOrDefault(s) >= Ranks.PlatoonLeader));
        foreach (IGrouping<ushort, MagReservation> squad in seats.GroupBy(s => s.SquadIndex))
            Assert.Single(squad, s => leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader);
    }

    [Fact]
    public void Domination_oic_strategic_assets_jam_refresh_and_modify_spawn_waves()
    {
        List<MagGameComponent.LeaderAbility> a0 = MagGameComponent.AbilitiesFor(MagGameTypes.Domination, 0);
        List<MagGameComponent.LeaderAbility> a1 = MagGameComponent.AbilitiesFor(MagGameTypes.Domination, 1);

        Assert.Contains(a0, a => a is { Label: "signals jamming", Rank: Ranks.Commander, Strategic: true, Effect: "jam" });
        Assert.Contains(a0, a => a is { Label: "satellite sweep", Rank: Ranks.Commander, Strategic: true, Effect: "reveal", Target: "point" });
        Assert.Contains(a0, a => a is { Label: "tactical strike", Rank: Ranks.Commander, Strategic: true, Effect: "refresh" });
        Assert.Contains(a0, a => a is { Label: "blockade", Rank: Ranks.Commander, Strategic: true, Effect: "respawn_slow" });
        Assert.DoesNotContain(a0, a => a.Label == "rapid redeploy");
        Assert.Contains(a1, a => a is { Label: "rapid redeploy", Rank: Ranks.Commander, Strategic: true, Effect: "respawn_fast" });
        Assert.DoesNotContain(a1, a => a.Label == "blockade");

        MagGameComponent.GameLeaders leaders = new();
        MagReservation oic0 = Seat(0, 0, 0), sl0 = Seat(1, 0, 1), sl1 = Seat(2, 1, 16), oic1 = Seat(3, 1, 17);
        leaders.Rank[oic0] = Ranks.Commander;
        leaders.Rank[sl0] = Ranks.SquadLeader;
        leaders.Rank[sl1] = Ranks.SquadLeader;
        leaders.Rank[oic1] = Ranks.Commander;

        MagGameComponent.LeaderAbility jam0 = a0.First(a => a.Effect == "jam");
        MagGameComponent.LeaderAbility cluster = a0.First(a => a.Label == "cluster bombs");
        MagGameComponent.LeaderAbility mortar1 = a1.First(a => a.Label == "mortar barrage");
        Assert.True(MagGameComponent.ApplyStrategic(leaders, null, oic0, jam0, 1000));
        Assert.False(MagGameComponent.TryStrike(leaders, sl1, mortar1, default, 10_000)); // enemy jammed
        Assert.True(MagGameComponent.TryStrike(leaders, sl0, cluster, default, 10_000));   // own team unaffected
        Assert.True(MagGameComponent.TryStrike(leaders, sl1, mortar1, default, 1000 + (uint)(jam0.DurationS * 1000)));

        // Tactical Strike clears friendly tactical cooldowns + team shared cooldown while keeping strategic cooldowns intact.
        MagGameComponent.LeaderAbility refresh0 = a0.First(a => a.Effect == "refresh");
        Assert.False(MagGameComponent.TryStrike(leaders, sl0, cluster, default, 20_000)); // still on 300 s cooldown
        Assert.True(MagGameComponent.ApplyStrategic(leaders, null, oic0, refresh0, 20_000));
        Assert.True(MagGameComponent.TryStrike(leaders, sl0, cluster, default, 21_000));  // refreshed
        Assert.False(MagGameComponent.ApplyStrategic(leaders, null, oic0, refresh0, 25_000)); // strategic itself stays on cooldown

        // Blockade (+10 s to team 1) and Rapid Redeploy (-10 s to team 1) stack/cancel cleanly and expire.
        GameTypeRules dom = GameData.For(MagClientVersion.Patch212).GameTypes.Find(MagGameTypes.Domination)!;
        GameLevelData canal = dom.Levels.First(l => l.Level == "mag_canal_final");
        MagGame game = new(1, dom, canal, GameLevels.Valor, GameLevels.Sver, startTime: 1000);
        uint baseInterval = canal.SpawnInterval(1);
        uint firstDue = game.NextWave(1);
        MagGameComponent.LeaderAbility blockade = a0.First(a => a.Effect == "respawn_slow");
        MagGameComponent.LeaderAbility rapid = a1.First(a => a.Effect == "respawn_fast");

        Assert.True(MagGameComponent.ApplyStrategic(leaders, game, oic0, blockade, firstDue));
        Assert.Contains(1, game.AdvanceWaves(firstDue));
        Assert.Equal(firstDue + baseInterval + (uint)MagGameComponent.StrategicWaveDeltaMs, game.NextWave(1));

        uint secondDue = game.NextWave(1);
        Assert.True(MagGameComponent.ApplyStrategic(leaders, game, oic1, rapid, secondDue));
        Assert.Contains(1, game.AdvanceWaves(secondDue));
        Assert.Equal(secondDue + baseInterval, game.NextWave(1));

        uint afterExpiry = secondDue + (uint)(MathF.Max(blockade.DurationS, rapid.DurationS) * 1000f) + 1000u;
        MagGameComponent.SyncSpawnWaveDeltas(leaders, game, afterExpiry);
        Assert.Equal(0, leaders.WaveDelta[1]);
    }
}
