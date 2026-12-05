using Plugin.MagGameServer.Battle;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// How the body homes the brain's parties into MAG's squads
/// (<see cref="BotGame.PartySquads"/>), on fabricated rosters: the rule is
/// deterministic here, where the real fixture game (a fill of 3, where
/// SeatBot already puts a team's every bot in its first squad) could not
/// catch a homing bug. A party of two or more goes into ONE squad — the
/// first of its team with room for the whole of it, eight seats to a squad
/// (SquadObject.MemberSlots); everyone else keeps the squad SeatBot gave
/// them; a party that fits nowhere stays as seated.
/// </summary>
public sealed class BotPartyTests
{
    private const int MemberSlots = 8;

    /// <summary>A bot's seat with the team and squad SeatBot left it in; Game is never looked at here.</summary>
    private static MagReservation Seat(int slot, int team, int squad) =>
        new($"bot-{slot}", -(1000 + slot), $"Bot{slot}", 1, 0, DateTime.MaxValue, 0) { Game = null!, Team = team, SquadIndex = (ushort)squad };

    /// <summary>The squad search of a level whose company has four squads a team, SeatBot's own shape (the platoon's last one left free).</summary>
    private static IEnumerable<int> SquadsOf(int team)
    {
        for (int squad = team * 4; squad < team * 4 + 3; squad++)
            yield return squad;
    }

    [Fact]
    public void A_party_goes_into_one_squad_and_everyone_else_stays_where_they_were_seated()
    {
        // Twelve bots of team 0 as SeatBot seats them: eight fill squad 0,
        // four spill into squad 1. Two parties: slots 0–1 (squad 0) and
        // 8–10 (squad 1).
        List<MagReservation> seats = [.. Enumerable.Range(0, 12).Select(i => Seat(i, 0, i < 8 ? 0 : 1))];
        List<(int Party, List<MagReservation> Members)> parties =
        [
            (1, [seats[0], seats[1]]),
            (2, [seats[8], seats[9], seats[10]]),
        ];

        Dictionary<MagReservation, ushort> homed = BotGame.PartySquads(seats, parties, SquadsOf, MemberSlots);

        Assert.All(new[] { seats[0], seats[1] }, s => Assert.Equal((ushort)0, homed[s])); // squad 0 had room for two more
        Assert.All(new[] { seats[8], seats[9], seats[10] }, s => Assert.Equal((ushort)1, homed[s])); // 0 is full now, 1 had room
        Assert.Equal(5, homed.Count);
        // The seven bots that are in no party are rehomed by nobody: SeatBot's
        // squads stand for them (the caller alone applies the mapping).
        List<MagReservation> solos = [.. seats.Except(parties.SelectMany(p => p.Members))];
        Assert.All(solos, s => Assert.False(homed.ContainsKey(s)));
    }

    [Fact]
    public void Parties_are_homed_in_order_of_their_smallest_slot()
    {
        // Squad 0 has room for one party of three, no more: the party whose
        // smallest slot is first gets it, the next goes to squad 1.
        List<MagReservation> seats = [.. Enumerable.Range(0, 11).Select(i => Seat(i, 0, 0))];
        List<(int Party, List<MagReservation> Members)> parties =
        [
            (7, [seats[6], seats[7], seats[8]]),   // drawn later, but its smallest slot is first
            (5, [seats[3], seats[4], seats[5]]),
        ];

        Dictionary<MagReservation, ushort> homed = BotGame.PartySquads(seats, parties, SquadsOf, MemberSlots);

        Assert.All(parties[0].Members, s => Assert.Equal((ushort)0, homed[s]));
        Assert.All(parties[1].Members, s => Assert.Equal((ushort)1, homed[s]));
    }

    [Fact]
    public void A_party_that_fits_nowhere_stays_as_seated()
    {
        // Four full squads (eight each) and a party of four: no squad of the
        // team has room for the whole of it, so nothing is rehomed.
        List<MagReservation> seats = [];
        for (int squad = 0; squad < 4; squad++)
            for (int i = 0; i < 8; i++)
                seats.Add(Seat(seats.Count, 0, squad));
        List<MagReservation> party = [Seat(100, 0, 0), Seat(101, 0, 0), Seat(102, 0, 1), Seat(103, 0, 1)];
        seats.AddRange(party);
        ushort[] seatedAs = [.. party.Select(s => s.SquadIndex)];

        Dictionary<MagReservation, ushort> homed = BotGame.PartySquads(seats, [(1, party)], SquadsOf, MemberSlots);

        Assert.Empty(homed);
        Assert.Equal(seatedAs, party.Select(s => s.SquadIndex)); // nothing was moved either
    }

    [Fact]
    public void Parties_of_both_teams_home_in_their_own_squads_and_count_no_partied_seat()
    {
        // Team 1's seats: four in its squad 4, and a party of four that
        // SeatBot split 2+2 over squads 4 and 5. The party counts on no
        // squad while it is being rehomed, so its old squads' room is
        // counted without its own members — the four land together in
        // squad 4 (4 staying + the party's 4).
        List<MagReservation> seats = [.. Enumerable.Range(0, 4).Select(i => Seat(i, 1, 4))];
        List<MagReservation> party = [Seat(8, 1, 4), Seat(9, 1, 4), Seat(10, 1, 5), Seat(11, 1, 5)];
        seats.AddRange(party);

        Dictionary<MagReservation, ushort> homed = BotGame.PartySquads(seats, [(1, party)], SquadsOf, MemberSlots);

        Assert.All(party, s => Assert.Equal((ushort)4, homed[s]));
    }

    [Fact]
    public void Seats_are_counted_by_identity_not_by_their_equal_fields()
    {
        // MagReservation is a record, so its hash follows its fields: eight
        // seats whose fields are equal must be counted as eight (the
        // identity-keyed set in PartySquads), not collapsed to one — or a
        // full squad would look like it had room for the party.
        List<MagReservation> seats = [];
        for (int i = 0; i < 8; i++)
            seats.Add(Seat(0, 0, 0));   // every field equal: one hash, eight seats
        List<MagReservation> party = [Seat(5, 0, 0), Seat(6, 0, 0)];
        seats.AddRange(party);

        Dictionary<MagReservation, ushort> homed = BotGame.PartySquads(seats, [(1, party)], SquadsOf, MemberSlots);

        // Squad 0 is full by identity: the party goes to squad 1. Counted by
        // hash it would wrongly fit in squad 0.
        Assert.All(party, s => Assert.Equal((ushort)1, homed[s]));
    }

    [Fact]
    public void A_party_that_fits_nowhere_does_not_overfill_the_squad_it_stays_in()
    {
        // Domination 2026-12-03 (squads of 15 and 12): party 1 (slots 0-3, seated in squad 2) is homed into
        // squad 0, whose four solos left room; party 2 (slots 4-7) was seated in squad 0 too and fits nowhere,
        // so it stays there: twelve in squad 0. The spill moves the extra four out, party 1 kept together.
        List<MagReservation> seats = [.. Enumerable.Range(0, 20).Select(i => Seat(i, 0, i < 4 ? 2 : i < 12 ? 0 : 1))];
        List<(int Party, List<MagReservation> Members)> parties = [(1, [.. seats[0..4]]), (2, [.. seats[4..8]])];
        IEnumerable<int> Homing(int team) => [0, 1];
        IEnumerable<int> All(int team) => [0, 1, 2, 3];

        Dictionary<MagReservation, ushort> homed = BotGame.PartySquads(seats, parties, Homing, MemberSlots);
        foreach ((MagReservation seat, ushort squad) in homed)
            seat.SquadIndex = squad;
        Assert.Equal(12, seats.Count(s => s.SquadIndex == 0));          // the bug, before the spill

        HashSet<MagReservation> keep = new(homed.Keys, ReferenceEqualityComparer.Instance);
        foreach ((MagReservation seat, ushort squad) in BotGame.SpillOverfull(seats, All, MemberSlots, keep))
            seat.SquadIndex = squad;

        Assert.All(seats.GroupBy(s => s.SquadIndex), g => Assert.True(g.Count() <= MemberSlots, $"squad {g.Key} has {g.Count()}"));
        Assert.Single(parties[0].Members.Select(s => s.SquadIndex).Distinct());
        Assert.Equal(20, seats.Count);
    }
}
