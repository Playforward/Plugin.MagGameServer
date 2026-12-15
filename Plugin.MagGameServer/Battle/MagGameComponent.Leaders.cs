using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BotBrain.Protocol;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.Medius.Transport;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Leaders (BotBrain's leadership, World.Leaders.cs): the server appoints a
/// leader for every squad, a platoon leader for every platoon and, in a team
/// of three platoons or more, an OIC, weighted by leadership standing (a
/// bot's is what the brain reported at seating; a person's is
/// <see cref="PersonStanding"/> [guess]). People can lead.
/// <para>What the clients are told [C for the layout, guess for the effect
/// on screen]: the squad's leader in MagNetObjectSquad's u16 at +0x29c (a
/// character index; the client reads it as handle 0x03800000 | index), the
/// squad leader's mark in its u32 at +0x338, and the platoon leader's
/// order to the squad in its u32 at +0x430 (2.12 only); the platoon leader
/// in the platoon object's u16 "leader" and the OIC in the company object's
/// (2.12 only, <see cref="UnitObject"/>, <see cref="SendUnits"/>).</para>
/// <para>Orders both ways: NetMessageSquadTaggedObject (u32 object handle,
/// 4 bytes) from a squad leader's client marks an objective or an enemy
/// vehicle for the squad; NetMessageSquadPlatoonFrago (u32 handle, u16 squad,
/// 6 bytes) from a platoon leader's client points one of its platoon's
/// squads. 2.12's client builds both with type 0x217 (the in-client server
/// matched 0x218 for the FRAGO, which no client sends), so they are told
/// apart by length. A bot leader's order goes through the same two setters.
/// Every order reaches the brain as an order event.</para>
/// </summary>
public sealed partial class MagGameComponent
{
    /// <summary>A person's leadership standing, against the bots' 0–1 [guess: people put themselves forward more than the average bot].</summary>
    internal const float PersonStanding = 0.6f;
    /// <summary>
    /// Whether a strike hurts people too [owner question]. Since 2026-12-01 the
    /// clients are told of every strike (the squad's or platoon's ability data,
    /// <see cref="Announce"/>) and should show it; whether the client then
    /// hurts its own player from the effect it runs is not read, so turning this
    /// on could hurt people twice. Off: strikes hurt bots only, until the owner
    /// has seen one land.
    /// </summary>
    internal static bool StrikesHurtPeople = false;
    /// <summary>Ability ids in the manifest: clear of the gear (1–20), the guns (200 on) and the seat command (255).</summary>
    internal const int AbilityBase = 240;

    internal sealed class GameLeaders
    {
        public readonly Dictionary<MagReservation, int> Rank = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<MagReservation, float> Standing = new(ReferenceEqualityComparer.Instance);
        /// <summary>Per squad: the squad leader's mark and the platoon leader's order (object handles, 0xFFFFFFFF none).</summary>
        public readonly Dictionary<ushort, uint> Tag = [], Frago = [];
        /// <summary>When each leader may use each ability again, and each team's next strike (server ms).</summary>
        public readonly Dictionary<(MagReservation, int), uint> ReadyAt = new(new SeatAbilityComparer());
        public readonly Dictionary<int, uint> TeamStrikeAt = [];
        public readonly Random Random = new();
        public readonly List<(uint LandAt, MagReservation By, LeaderAbility Ability, Vector3 At)> Strikes = [];
        /// <summary>The leader last sent for each platoon and company (net index), so only changes go out.</summary>
        public readonly Dictionary<ushort, ushort> PlatoonSent = [], CompanySent = [];
        /// <summary>Per viewer: the squad, platoon and company objects created on its client (type &lt;&lt; 16 | index).</summary>
        public readonly ConditionalWeakTable<MagReservation, HashSet<int>> Created = new();
        /// <summary>
        /// Per viewer: squads created on its client after their platoon object
        /// was. The client gives a squad's strike callout its platoon only in
        /// MagClientPlatoon::LevelLoaded (0x762c8 → 0x7582c → 0x79854), for the
        /// squads that exist then; the platoon entity is a level object, and
        /// when that runs relative to the platoon object is not settled, so
        /// these are not announced to (0x45610 would crash) [C: the path].
        /// With <see cref="ClientSwitches.AllSquadsAtClaim"/> every squad goes
        /// before every platoon, so none is late. See
        /// <see cref="ClientSwitches.SquadsCreatedOnce"/>.
        /// </summary>
        public readonly ConditionalWeakTable<MagReservation, HashSet<ushort>> LateSquads = new();
        /// <summary>Each squad's and platoon's activeTypesMask as last sent (bit type − 1), and the abilities running, to clear when over.</summary>
        public readonly Dictionary<ushort, ushort> SquadActive = [], PlatoonActive = [];
        public readonly List<(uint EndsAt, bool Platoon, ushort Unit, int Type)> Running = [];
        /// <summary>The inherited leadership level last sent per seat (character field 20).</summary>
        public readonly Dictionary<MagReservation, byte> Aura = new(ReferenceEqualityComparer.Instance);
        /// <summary>OIC strategic effects per team (server ms): active expiry for enemy jamming, defender blockade (+10 s wave) and rapid redeploy (-10 s wave), plus last applied wave delta.</summary>
        public readonly uint[] JammedUntil = new uint[MagGame.MaxTeams];
        public readonly uint[] BlockadeUntil = new uint[MagGame.MaxTeams];
        public readonly uint[] RapidRedeployUntil = new uint[MagGame.MaxTeams];
        public readonly int[] WaveDelta = new int[MagGame.MaxTeams];
    }

    private sealed class SeatAbilityComparer : IEqualityComparer<(MagReservation, int)>
    {
        public bool Equals((MagReservation, int) a, (MagReservation, int) b) => ReferenceEquals(a.Item1, b.Item1) && a.Item2 == b.Item2;
        public int GetHashCode((MagReservation, int) k) => HashCode.Combine(RuntimeHelpers.GetHashCode(k.Item1), k.Item2);
    }

    private readonly ConditionalWeakTable<MagGame, GameLeaders> _leaders = new();

    internal GameLeaders LeadersOf(MagGame game) => _leaders.GetValue(game, _ => new GameLeaders());

    /// <summary>A seat's platoon within its team (squads number on through the company).</summary>
    private int PlatoonOf(ushort squad) => (squad % types.SquadsPerCompany) / types.SquadsPerPlatoon;

    internal int RankOf(MagGame game, MagReservation seat) => LeadersOf(game).Rank.GetValueOrDefault(seat);

    /// <summary>The squad's leader, its character index for the squad object, or null.</summary>
    internal MagReservation? SquadLeaderOf(MagGame game, ushort squad)
    {
        GameLeaders leaders = LeadersOf(game);
        lock (leaders)
            // Its own squad leader; a platoon leader or the OIC leads it only when nobody else is in it.
            return game.Seats.Where(s => s.SquadIndex == squad && s.CharacterCreated && leaders.Rank.GetValueOrDefault(s) >= Ranks.SquadLeader)
                .OrderBy(s => leaders.Rank[s] == Ranks.SquadLeader ? 0 : 1).ThenByDescending(s => leaders.Rank[s]).FirstOrDefault();
    }

    /// <summary>
    /// Appoints whatever is missing: a leader for every squad that has none
    /// (or whose leader left), a platoon leader for every platoon, and an OIC
    /// for a team of three platoons or more. Picks are random, weighted by
    /// standing squared. Returns the squads whose leader changed.
    /// </summary>
    internal List<ushort> AppointLeaders(MagGame game)
    {
        GameLeaders leaders = LeadersOf(game);
        List<ushort> changed;
        lock (leaders)
            changed = Appoint(leaders, [.. game.Seats.Where(s => s.CharacterCreated)], game.TeamCount, PlatoonOf);
        foreach (ushort squad in changed)
        {
            Log.Information("{Tag} game {Game}: {Leader} leads squad {Squad}", Tag, game.Id, SquadLeaderOf(game, squad)?.AccountName, squad);
            SendSquadToAll(game, squad);
        }
        SendUnits(game, null);
        return changed;
    }

    /// <summary>
    /// The leader of every platoon and company with a seated player in it, by
    /// net index (platoon = squad / squads a platoon, company = squad / squads a
    /// company): the character index of its highest-ranked player at platoon
    /// leader or above (the OIC leads its own platoon too), for a company the
    /// OIC, else <see cref="UnitObject.NoLeader"/>. The caller holds the lock.
    /// </summary>
    internal static (Dictionary<ushort, ushort> Platoons, Dictionary<ushort, ushort> Companies) UnitLeaders(
        GameLeaders leaders, IEnumerable<MagReservation> seated, int squadsPerPlatoon, int squadsPerCompany)
    {
        Dictionary<ushort, ushort> platoons = [], companies = [];
        foreach (MagReservation seat in seated.OrderByDescending(s => leaders.Rank.GetValueOrDefault(s)))
        {
            int rank = leaders.Rank.GetValueOrDefault(seat);
            ushort platoon = (ushort)(seat.SquadIndex / squadsPerPlatoon), company = (ushort)(seat.SquadIndex / squadsPerCompany);
            platoons.TryAdd(platoon, rank >= Ranks.PlatoonLeader ? seat.CharacterIndex : UnitObject.NoLeader);
            companies.TryAdd(company, rank >= Ranks.Commander ? seat.CharacterIndex : UnitObject.NoLeader);
        }
        return (platoons, companies);
    }

    /// <summary>
    /// Tells the clients who leads each platoon and who is the OIC, in the
    /// platoon and company objects (<see cref="UnitObject"/>, 2.12 layouts
    /// only). With <paramref name="newcomer"/>, that client is sent every
    /// unit, created afresh; without, every client is sent the units whose
    /// leader changed since the last send. Each object goes in an update of
    /// its own.
    /// </summary>
    internal void SendUnits(MagGame game, MagReservation? newcomer)
    {
        if (settings.Version.Messages.Table.IdOf("NetMessageSquadPlatoonFrago") is null
            || types.TryIdOf(UnitObject.PlatoonClass) is not { } platoonType || types.TryIdOf(UnitObject.CompanyClass) is not { } companyType)
            return; // 1.00: its platoon and company layouts are not read
        GameLeaders leaders = LeadersOf(game);
        List<(int Type, ushort Index, ushort Leader)> units = [];
        List<MagReservation> viewers;
        lock (leaders)
        {
            (Dictionary<ushort, ushort> platoons, Dictionary<ushort, ushort> companies) =
                UnitLeaders(leaders, game.Seats.Where(s => s.CharacterCreated), types.SquadsPerPlatoon, types.SquadsPerCompany);
            foreach ((int type, Dictionary<ushort, ushort> now, Dictionary<ushort, ushort> sent) in
                new[] { (platoonType, platoons, leaders.PlatoonSent), (companyType, companies, leaders.CompanySent) })
            {
                foreach (ushort emptied in sent.Keys.Where(k => !now.ContainsKey(k) && sent[k] != UnitObject.NoLeader).ToList())
                    now[emptied] = UnitObject.NoLeader; // everyone left it: its old leader is gone
                foreach ((ushort index, ushort leader) in now)
                {
                    bool changedSince = !sent.TryGetValue(index, out ushort old) || old != leader;
                    sent[index] = leader;
                    if (newcomer is not null || changedSince)
                        units.Add((type, index, leader));
                }
                if (newcomer is not null && ClientSwitches.AllSquadsAtClaim) // the units nobody is in yet, so none is created later
                    foreach (ushort index in UnitIndexes(game.TeamCount, types.SquadsPerCompany, type == platoonType ? types.SquadsPerPlatoon : types.SquadsPerCompany))
                        if (!now.ContainsKey(index))
                            units.Add((type, index, sent.GetValueOrDefault(index, UnitObject.NoLeader)));
            }
            if (newcomer is not null && !ClientSwitches.SquadsCreatedOnce)
                leaders.Created.AddOrUpdate(newcomer, []); // with the switch, ForgetCreated did this before the newcomer's squads went
            viewers = newcomer is not null ? [newcomer]
                : [.. game.Seats.Where(s => s.Connection is not null && s.CharacterCreated)];
        }
        foreach ((int type, ushort index, ushort leader) in units)
        {
            if (newcomer is null)
                Log.Information("{Tag} game {Game}: {Unit} {Index} led by character {Leader}", Tag, game.Id,
                    type == platoonType ? "platoon" : "company", index, leader == UnitObject.NoLeader ? "none" : leader);
            foreach (MagReservation viewer in viewers)
            {
                if (viewer.Connection is not { } connection)
                    continue;
                bool create;
                lock (leaders)
                    create = leaders.Created.GetOrCreateValue(viewer).Add(type << 16 | index);
                UnitObject unit = type == platoonType ? UnitObject.Platoon(index, leader, create) : UnitObject.Company(index, leader, create);
                Reply(connection, BuildUpdate(viewer, new FieldUpdateBuilder(types).Object(type, index, unit.Write)));
            }
        }
    }

    /// <summary>The appointment rule itself (see <see cref="AppointLeaders"/>), on the seats given; the caller holds the lock.</summary>
    internal static List<ushort> Appoint(GameLeaders leaders, List<MagReservation> seated, int teamCount, Func<ushort, int> platoonOf)
    {
        List<ushort> changed = [];
        {
            foreach (MagReservation gone in leaders.Rank.Keys.Where(k => !seated.Contains(k)).ToList())
                leaders.Rank.Remove(gone);
            for (int team = 0; team < teamCount; team++)
            {
                List<MagReservation> mine = [.. seated.Where(s => s.Team == team)];
                AppointSquadLeaders(leaders, mine, changed);
                List<IGrouping<int, MagReservation>> platoons = [.. mine.GroupBy(s => platoonOf(s.SquadIndex))];
                foreach (IGrouping<int, MagReservation> platoon in platoons)
                {
                    if (platoon.Any(s => leaders.Rank.GetValueOrDefault(s) >= Ranks.PlatoonLeader))
                        continue;
                    List<MagReservation> candidates = [.. platoon.Where(s => leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader
                        && LeadershipPointsOf(leaders, s) >= PlatoonLeaderPoints)];
                    if (candidates.Count > 0)
                        leaders.Rank[Pick(leaders, candidates)] = Ranks.PlatoonLeader;
                }
                if (platoons.Count >= 3 && !mine.Any(s => leaders.Rank.GetValueOrDefault(s) >= Ranks.Commander))
                {
                    List<MagReservation> candidates = [.. mine.Where(s => leaders.Rank.GetValueOrDefault(s) == Ranks.PlatoonLeader
                        && LeadershipPointsOf(leaders, s) >= CommanderPoints)];
                    if (candidates.Count == 0)
                    {
                        MagReservation? best = mine
                            .Where(s => leaders.Rank.GetValueOrDefault(s) == Ranks.PlatoonLeader)
                            .OrderByDescending(s => LeadershipPointsOf(leaders, s))
                            .ThenByDescending(s => leaders.Standing.GetValueOrDefault(s, 0.4f))
                            .FirstOrDefault()
                            ?? mine
                            .Where(s => leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader && LevelOf(s) >= LeaderLevel)
                            .OrderByDescending(s => LeadershipPointsOf(leaders, s))
                            .ThenByDescending(s => leaders.Standing.GetValueOrDefault(s, 0.4f))
                            .FirstOrDefault();
                        if (best is not null)
                            candidates = [best];
                    }
                    if (candidates.Count > 0)
                        leaders.Rank[Pick(leaders, candidates)] = Ranks.Commander;
                }
                // A squad whose leader was just made platoon leader (or OIC) gets a squad leader of its own:
                // in MAG the platoon leader is in a squad but doesn't lead it (owner, live 2026-12-01).
                AppointSquadLeaders(leaders, mine, changed);
            }
        }
        return changed;
    }

    /// <summary>
    /// A squad leader for every squad with no one at exactly that rank, from
    /// its members below it. A squad of one platoon leader (or OIC) is led by
    /// that one (<see cref="SquadLeaderOf"/>).
    /// </summary>
    private static void AppointSquadLeaders(GameLeaders leaders, List<MagReservation> team, List<ushort> changed)
    {
        foreach (IGrouping<ushort, MagReservation> squad in team.GroupBy(s => s.SquadIndex))
        {
            if (squad.Any(s => leaders.Rank.GetValueOrDefault(s) == Ranks.SquadLeader))
                continue;
            List<MagReservation> members = [.. squad.Where(s => leaders.Rank.GetValueOrDefault(s) < Ranks.SquadLeader && LevelOf(s) >= LeaderLevel)];
            if (members.Count == 0)
                continue; // nobody at level 15: the squad has no leader, as in MAG with no volunteer
            // A bot leads where there is one: the person wants a leader calling the targets (owner, live
            // Domination 2026-12-03, made squad leader by the draw and hearing no orders). A squad of
            // people only is still led by one of them.
            if (members.Any(s => s.IsBot))
                members.RemoveAll(s => !s.IsBot);
            leaders.Rank[Pick(leaders, members)] = Ranks.SquadLeader;
            if (!changed.Contains(squad.Key))
                changed.Add(squad.Key);
        }
    }

    /// <summary>
    /// The wiki (RE-Work/mag/wiki, Squad Leader / Platoon Leader / Officer in
    /// Charge § Requirements) [data]: every leader role needs level 15, a
    /// platoon leader 100 leadership points and an OIC 350; squad leaders earn
    /// them (3 a defeat, 8 a minor victory, 10 a major one). Patch 1.05 put the
    /// points total into the automatic pick's "preference formula".
    /// </summary>
    internal const int LeaderLevel = 15, PlatoonLeaderPoints = 100, CommanderPoints = 350;

    private static int LevelOf(MagReservation s) => s.Character?.Level ?? 0;

    /// <summary>
    /// A seat's leadership points. A person's are not kept yet (their record
    /// sends 0, MagCharacter.WriteRecord), so a person leads a squad at most.
    /// A bot's stand for a career of leading: 12 for each level past 15, by
    /// its leadership standing [guess: a level-35 bot of average standing has
    /// about 96, a level-60 strong one about 430].
    /// </summary>
    internal static int LeadershipPointsOf(GameLeaders leaders, MagReservation s) =>
        !s.IsBot ? 0 : (int)(Math.Max(0, LevelOf(s) - LeaderLevel) * 12 * leaders.Standing.GetValueOrDefault(s, 0.4f));

    private static MagReservation Pick(GameLeaders leaders, List<MagReservation> from)
    {
        float Weight(MagReservation s)
        {
            float w = s.IsBot ? leaders.Standing.GetValueOrDefault(s, 0.4f) : PersonStanding;
            // 1.05: the leadership points total joins the preference formula [data]; how much it weighs is a [guess].
            return (0.02f + w * w) * (1f + LeadershipPointsOf(leaders, s) / (float)CommanderPoints);
        }
        double roll = leaders.Random.NextDouble() * from.Sum(Weight);
        foreach (MagReservation s in from)
        {
            roll -= Weight(s);
            if (roll <= 0)
                return s;
        }
        return from[^1];
    }

    /// <summary>Where a seat stands in the chain, for the brain's unit event: squad, platoon, rank.</summary>
    internal (ushort Squad, int Platoon, int Rank) UnitOf(MagGame game, MagReservation seat) =>
        (seat.SquadIndex, PlatoonOf(seat.SquadIndex), RankOf(game, seat));

    /// <summary>The squad as the clients should have it, with its leader, mark and platoon order.</summary>
    private void Lead(MagGame game, ushort squad, SquadObject s)
    {
        GameLeaders leaders = LeadersOf(game);
        s.Leader = SquadLeaderOf(game, squad)?.CharacterIndex;
        lock (leaders)
        {
            s.Tag = leaders.Tag.TryGetValue(squad, out uint tag) ? tag : null;
            s.PlatoonFrago = leaders.Frago.TryGetValue(squad, out uint frago) ? frago : null;
        }
        s.HasPlatoonFrago = settings.Version.Messages.Table.IdOf("NetMessageSquadPlatoonFrago") is not null;
    }

    private void SendSquadToAll(MagGame game, ushort squad)
    {
        SquadObject squadObject = SquadOf(game, squad);
        foreach (MagReservation viewer in game.Seats)
            if (viewer.Connection is { } connection && viewer.CharacterCreated)
                Reply(connection, SquadUpdateFor(viewer, squadObject));
    }

    // ---- Squads created once per client (ClientSwitches.SquadsCreatedOnce) ----

    /// <summary>
    /// A squad's update for one client. With <see cref="ClientSwitches.SquadsCreatedOnce"/>,
    /// active and owner go only the first time that client is sent the squad
    /// (<see cref="SquadObject.Create"/>); without, every time, as before.
    /// </summary>
    internal byte[] SquadUpdateFor(MagReservation viewer, SquadObject squad)
    {
        squad.Create = !ClientSwitches.SquadsCreatedOnce || NoteSquadCreated(viewer, squad.Index);
        return BuildUpdate(viewer, new FieldUpdateBuilder(types).Object(types.Squad, squad.Index, squad.Write));
    }

    /// <summary>
    /// With <see cref="ClientSwitches.AllSquadsAtClaim"/>: creates every squad
    /// of the game other than the player's own (sent just before) on the
    /// claiming client, each in an update of its own, before
    /// <see cref="SendUnits"/> creates the platoons.
    /// </summary>
    private void SendAllSquadsAtClaim(ScertConnection connection, MagReservation seat)
    {
        int created = 0;
        foreach (ushort squad in ClaimSquads(seat.Game.TeamCount, types.SquadsPerCompany, seat.SquadIndex).Skip(1))
        {
            SquadObject squadObject = SquadOf(seat.Game, squad);
            byte[] update = SquadUpdateFor(seat, squadObject);
            if (squadObject.Create)
                created++;
            Reply(connection, update);
        }
        Log.Information("{Tag} {Connection}: created {Count} other squads on {Account}'s client at its claim", Tag, connection, created, seat.AccountName);
    }

    /// <summary>Every squad index of a game with <paramref name="teams"/> sides, <paramref name="own"/> first (<see cref="ClientSwitches.AllSquadsAtClaim"/>).</summary>
    internal static IEnumerable<ushort> ClaimSquads(int teams, int squadsPerCompany, ushort own)
    {
        yield return own;
        for (int squad = 0; squad < teams * squadsPerCompany; squad++)
            if (squad != own)
                yield return (ushort)squad;
    }

    /// <summary>Every platoon (or company) index of a game with <paramref name="teams"/> sides, <paramref name="squadsPerUnit"/> squads to a unit.</summary>
    internal static IEnumerable<ushort> UnitIndexes(int teams, int squadsPerCompany, int squadsPerUnit) =>
        Enumerable.Range(0, teams * squadsPerCompany / Math.Max(1, squadsPerUnit)).Select(i => (ushort)i);

    private int SquadKey(ushort squad) => types.Squad << 16 | squad;

    private int? PlatoonKey(ushort squad) =>
        types.TryIdOf(UnitObject.PlatoonClass) is { } platoonType ? platoonType << 16 | squad / types.SquadsPerPlatoon : null;

    /// <summary>Whether this is the first time <paramref name="viewer"/> is sent <paramref name="squad"/> (see <see cref="NoteCreated"/>).</summary>
    private bool NoteSquadCreated(MagReservation viewer, ushort squad)
    {
        GameLeaders leaders = LeadersOf(viewer.Game);
        lock (leaders)
            return NoteCreated(leaders, viewer, SquadKey(squad), PlatoonKey(squad), squad);
    }

    /// <summary>
    /// Records that <paramref name="squad"/> is being sent to <paramref name="viewer"/>
    /// and returns whether that creates it there (the first time). A squad
    /// created after its platoon on that client goes into
    /// <see cref="GameLeaders.LateSquads"/>. The caller holds the lock.
    /// </summary>
    internal static bool NoteCreated(GameLeaders leaders, MagReservation viewer, int squadKey, int? platoonKey, ushort squad)
    {
        HashSet<int> created = leaders.Created.GetOrCreateValue(viewer);
        if (!created.Add(squadKey))
            return false;
        if (platoonKey is { } platoon && created.Contains(platoon))
            leaders.LateSquads.GetOrCreateValue(viewer).Add(squad);
        return true;
    }

    /// <summary>
    /// Whether <paramref name="viewer"/>'s client can be told of a squad
    /// ability without crashing: the squad was created there before its
    /// platoon, and the platoon was created, so the platoon's init gave the
    /// squad's strike callout its platoon (0x762c8 → 0x7582c → 0x79854 →
    /// 0x45318) and nothing has re-created the squad since [C]. The caller
    /// holds the lock.
    /// </summary>
    internal static bool SquadCalloutReady(GameLeaders leaders, MagReservation viewer, int squadKey, int? platoonKey, ushort squad)
    {
        HashSet<int> created = leaders.Created.GetOrCreateValue(viewer);
        return platoonKey is { } platoon && created.Contains(squadKey) && created.Contains(platoon)
            && !leaders.LateSquads.GetOrCreateValue(viewer).Contains(squad);
    }

    /// <summary>A client that (re)enters starts with no objects: forget what was created on it.</summary>
    internal void ForgetCreated(MagReservation viewer)
    {
        GameLeaders leaders = LeadersOf(viewer.Game);
        lock (leaders)
        {
            leaders.Created.AddOrUpdate(viewer, []);
            leaders.LateSquads.AddOrUpdate(viewer, []);
        }
    }

    // ---- Orders from people ----

    /// <summary>NetMessageSquadTaggedObject or NetMessageSquadPlatoonFrago from a person's client: told apart by length (both are 0x217 in 2.12).</summary>
    private void SquadOrder(ScertConnection connection, ZipperBitReader reader, byte[] data)
    {
        if (ReservationOf(connection) is not { Game: { } game } seat)
            return;
        switch (ReadSquadOrder(data.Length, reader))
        {
            case (true, uint handle, ushort squad):
            {
                bool ok = SetPlatoonFrago(game, seat, squad, handle);
                Log.Information("{Tag} {Connection}: {Account} gave squad {Squad} the platoon order {Handle:X8} ({Result})", Tag, connection, seat.AccountName, squad, handle, ok ? "taken" : "refused");
                break;
            }
            case (false, uint handle, _):
            {
                bool ok = SetSquadTag(game, seat, handle);
                Log.Information("{Tag} {Connection}: {Account} marked {Handle:X8} for squad {Squad} ({Result})", Tag, connection, seat.AccountName, handle, seat.SquadIndex, ok ? "taken" : "refused");
                break;
            }
        }
    }

    /// <summary>
    /// A 0x217 record (<paramref name="length"/> bytes with its u16 type; the
    /// reader just past the type): 4 bytes of body is a squad leader's mark
    /// (u32 handle), 6 a platoon order (u32 handle, u16 squad). Null for anything shorter.
    /// </summary>
    internal static (bool Platoon, uint Handle, ushort Squad)? ReadSquadOrder(int length, ZipperBitReader reader)
    {
        int body = length - 2;
        if (body >= 6)
        {
            uint handle = reader.ReadU32();
            return (true, handle, reader.ReadU16());
        }
        return body >= 4 ? (false, reader.ReadU32(), (ushort)0) : null;
    }

    /// <summary>The object types a squad leader may mark (the in-client server's check, 0x3de534 and type 13) [C].</summary>
    private bool Markable(uint handle)
    {
        if (handle == uint.MaxValue)
            return true;
        int type = (int)(handle >> 24);
        return type == types.Objective || type is 1 or 2 or 0x0e or 0x16 or 0x25;
    }

    /// <summary>A squad leader marks an objective or an enemy vehicle for its squad (0xFFFFFFFF clears it). Refused from anyone but the squad's leader.</summary>
    internal bool SetSquadTag(MagGame game, MagReservation issuer, uint handle)
    {
        GameLeaders leaders = LeadersOf(game);
        if (SquadLeaderOf(game, issuer.SquadIndex) != issuer || !Markable(handle))
            return false;
        lock (leaders)
        {
            if (leaders.Tag.TryGetValue(issuer.SquadIndex, out uint old) && old == handle)
                return true;
            leaders.Tag[issuer.SquadIndex] = handle;
        }
        Log.Information("{Tag} game {Game}: {Leader} tagged squad {Squad} -> {Handle:X8}", Tag, game.Id, issuer.AccountName, issuer.SquadIndex, handle);
        SendSquadToAll(game, issuer.SquadIndex);
        BotsOf(game)?.OnSquadOrder(issuer, issuer.SquadIndex, handle);
        return true;
    }

    /// <summary>A platoon leader (or the OIC) points a squad of its platoon at an objective (0xFFFFFFFF clears it).</summary>
    internal bool SetPlatoonFrago(MagGame game, MagReservation issuer, ushort squad, uint handle)
    {
        GameLeaders leaders = LeadersOf(game);
        if (RankOf(game, issuer) < Ranks.PlatoonLeader || squad / types.SquadsPerCompany != issuer.SquadIndex / types.SquadsPerCompany
            || (RankOf(game, issuer) < Ranks.Commander && PlatoonOf(squad) != PlatoonOf(issuer.SquadIndex)) || !Markable(handle))
            return false;
        lock (leaders)
        {
            if (leaders.Frago.TryGetValue(squad, out uint old) && old == handle)
                return true;
            leaders.Frago[squad] = handle;
        }
        Log.Information("{Tag} game {Game}: PL {Leader} FRAGO squad {Squad} -> {Handle:X8}", Tag, game.Id, issuer.AccountName, squad, handle);
        SendSquadToAll(game, squad);
        BotsOf(game)?.OnSquadOrder(issuer, squad, handle);
        return true;
    }

    // ---- Command abilities ----

    /// <summary>
    /// One command ability as the server runs it (Data/v212/mag-abilities.json
    /// [data], radii and damage where the table has none [guess]). <see cref="Type"/>
    /// is 2.12's MagAbilityType (0 for the orders), which is also its slot in the
    /// squad's or platoon's ability data (type − 1).
    /// </summary>
    internal sealed record LeaderAbility(int Id, string Effect, string Target, int Rank, float CooldownS, float DelayS, float DurationS,
        float RadiusM, float Damage, string Label, int Type = 0, bool Strategic = false)
    {
        public AbilitySpec Spec(int team) => new()
        {
            Id = Id, Effect = Effect, Target = Target, Rank = Rank, Teams = [team], CooldownS = CooldownS, DelayS = DelayS,
            DurationS = DurationS, RadiusM = RadiusM, Damage = Damage, Label = Label,
            Targets = Effect == "reveal" && Target == "entity" ? ["vehicle"] : null,
        };

        /// <summary>A platoon leader's ability (it goes in the platoon object), not a squad leader's.</summary>
        public bool Platoon => Rank >= Ranks.PlatoonLeader;
    }

    /// <summary>The level scripts' names for the ability types 1-8 (CommandAbility_Enable_/Disable_*), by <see cref="LeaderAbility.Type"/> − 1.</summary>
    private static readonly string[] ScriptAbilityNames =
        ["ClusterBomb", "MortarBarrage", "PrecisionStrike", "Sensor", "ReconUAV", "GasBombardment", "StrafingRun", "GuidedArtillery"];

    /// <summary>
    /// Whether the level's scripts leave <paramref name="ability"/> on for the
    /// caller's platoon: false only when a script last switched it off for that
    /// platoon object (CommandAbility_Disable_*: Domination's
    /// AntiaircraftControl takes the attackers' ClusterBomb, PrecisionStrike,
    /// ReconUAV and StrafingRun away until their AA objective is done [data]).
    /// Bots called cluster bombs the script had switched off (2026-12-03).
    /// </summary>
    private bool ScriptAllows(MagGame game, MagReservation caller, LeaderAbility ability)
    {
        if (ability.Type is < 1 or > 8 || SquadSpawns.PlatoonNameOf(game.Level, caller.SquadIndex, types) is not { } platoon)
            return true;
        return ScriptingFor(game).AbilityEnabled(platoon, ScriptAbilityNames[ability.Type - 1]) != false;
    }

    /// <summary>MAG's shared cooldown after any command ability (CommandGlobalCoolDown_ms) [data].</summary>
    internal const float StrikeSharedCooldownS = 20;

    /// <summary>2.12's MagAbilityType values (enumvalues.py; registration 0x6f3448..0x6f35d4) [C].</summary>
    internal static class AbilityTypes
    {
        public const int ClusterBomb = 1, MortarBarrage = 2, PrecisionStrike = 3, Sensor = 4, ReconUav = 5, GasBombardment = 6,
            StrafingRun = 7, GuidedArtillery = 8;
    }

    private static readonly Lazy<JsonDocument> Abilities = new(() =>
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Plugin.MagGameServer.Data.v212.mag-abilities.json")
            ?? throw new InvalidOperationException("v212/mag-abilities.json is not embedded");
        return JsonDocument.Parse(stream);
    });

    /// <summary>
    /// The abilities a team's leaders have in a game type: the squad leader's
    /// mark and the platoon leader's order always, a vehicle mark, and the
    /// mode's command abilities for team <paramref name="team"/> from 2.12's
    /// global_ability_properties (gameTypesByName: m_gameTypeAbilities by game
    /// type name, TeamAbilities0/1 = team 0/1) [data]. Acquisition: team 0 cluster
    /// bombs and the recon UAV (squad), precision strike and strafing run
    /// (platoon); team 1 mortar barrage and guided artillery (squad), sensor and
    /// gas (platoon). Interdiction: both teams mortar barrage and guided
    /// artillery (squad), gas (platoon). Domination as Acquisition; Sabotage,
    /// Escalation and Suppression none. Strategic assets (Domination's OIC) are
    /// not built.
    /// </summary>
    internal static List<LeaderAbility> AbilitiesFor(string gameType, int team)
    {
        List<LeaderAbility> list =
        [
            new(AbilityBase, "order", "objective", Ranks.SquadLeader, 1, 0, 0, 0, 0, "squad FRAGO"),
            new(AbilityBase + 1, "order", "objective", Ranks.PlatoonLeader, 1, 0, 0, 0, 0, "platoon FRAGO"),
            new(AbilityBase + 2, "reveal", "entity", Ranks.SquadLeader, 10, 0, 0, 0, 0, "mark vehicle"),
        ];
        JsonElement root = Abilities.Value.RootElement;
        if (!root.GetProperty("gameTypesByName").TryGetProperty(gameType, out JsonElement mode))
            return list;
        JsonElement teams = mode.GetProperty("teams");
        if (team < 0 || team >= teams.GetArrayLength())
            return list;
        JsonElement side = teams[team];
        // One id per ability kind (AbilityBase + 2 + its MagAbilityType); the side's lists say who has it.
        foreach ((string listName, int rank) in new[] { ("squadCommands", Ranks.SquadLeader), ("platoonCommands", Ranks.PlatoonLeader) })
            foreach (JsonElement action in side.GetProperty(listName).EnumerateArray())
                if (Command(root, action.GetInt32(), rank) is { } a && list.All(x => x.Id != a.Id))
                    list.Add(a);
        if (side.TryGetProperty("strategic", out JsonElement strategic))
            foreach (JsonElement action in strategic.EnumerateArray())
                if (StrategicCommand(root, action.GetInt32()) is { } a && list.All(x => x.Id != a.Id))
                    list.Add(a);
        return list;
    }

    /// <summary>An OIC strategic asset from 2.12's strategic tables (Ids AbilityBase + 20 + kStrategicType*).</summary>
    private static LeaderAbility? StrategicCommand(JsonElement root, int strategicType)
    {
        JsonElement tables = root.GetProperty("tables");
        float Ms(string table, string field, float fallback) =>
            tables.TryGetProperty(table, out JsonElement t) && t.TryGetProperty(field, out JsonElement v) && v.ValueKind == JsonValueKind.Number
                ? v.GetSingle() / 1000f : fallback;
        int id = AbilityBase + 20 + strategicType;
        return strategicType switch
        {
            1 => new(id, "reveal", "point", Ranks.Commander, Ms("StrategicSensorSweepPropsTable", "CoolDown_ms", 600f), 0f,
                Ms("StrategicSensorSweepPropsTable", "Duration_ms", 120f), 120f, 0f, "satellite sweep", Strategic: true),
            3 => new(id, "respawn_slow", "none", Ranks.Commander, Ms("StrategicBlockadePropsTable", "CoolDown_ms", 600f), 0f,
                Ms("StrategicBlockadePropsTable", "Duration_ms", 120f), 0f, 0f, "blockade", Strategic: true),
            6 => new(id, "jam", "none", Ranks.Commander, Ms("StrategicSignalsJammingPropsTable", "CoolDown_ms", 600f), 0f,
                Ms("StrategicSignalsJammingPropsTable", "Duration_ms", 120f), 0f, 0f, "signals jamming", Strategic: true),
            7 => new(id, "respawn_fast", "none", Ranks.Commander, Ms("StrategicRapidRedeployPropsTable", "CoolDown_ms", 600f), 0f,
                Ms("StrategicRapidRedeployPropsTable", "Duration_ms", 120f), 0f, 0f, "rapid redeploy", Strategic: true),
            8 => new(id, "refresh", "none", Ranks.Commander, Ms("StrategicTacticalStrikePropsTable", "CoolDown_ms", 600f), 0f,
                Ms("StrategicTacticalStrikePropsTable", "Duration_ms", 20f), 0f, 0f, "tactical strike", Strategic: true),
            _ => null,
        };
    }

    /// <summary>A command ability's numbers by 2.12 MagAbilityType [data where the tables have them].</summary>
    private static LeaderAbility? Command(JsonElement root, int type, int rank)
    {
        JsonElement tables = root.GetProperty("tables");
        float Ms(string table, string field) => tables.GetProperty(table).TryGetProperty(field, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() / 1000f : 0f;
        // A number of the table's first per-PMC entry (PropsList.*Props0.*Props); the PMCs' entries agree on everything but the timing of cluster bombs.
        float Prop(string table, string field, float fallback)
        {
            if (!tables.GetProperty(table).TryGetProperty("PropsList", out JsonElement props))
                return fallback;
            foreach (JsonProperty entry in props.EnumerateObject())
                foreach (JsonProperty inner in entry.Value.EnumerateObject())
                    return inner.Value.TryGetProperty(field, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : fallback;
            return fallback;
        }
        float Cooldown(string table) => Ms(table, "CoolDown_ms") is > 0 and var c ? c : 300f;
        int id = AbilityBase + 2 + type;
        LeaderAbility? a = type switch
        {
            // Cluster bombs: 30 blasts of 150 within 30 m (full to 20), 0.08–0.1 s apart [data].
            AbilityTypes.ClusterBomb => new(id, "strike", "point", rank, Cooldown("ClusterBombPropsTable"), Ms("ClusterBombPropsTable", "Delay_ms"),
                Prop("ClusterBombPropsTable", "NumExplosions", 30) * Prop("ClusterBombPropsTable", "TimeBetweenExplosions_ms", 100) / 1000f,
                Prop("ClusterBombPropsTable", "Radius", 30), Prop("ClusterBombPropsTable", "Damage", 150), "cluster bombs"),
            // Mortar barrage: 10 blasts of 150 within 30 m, 0.75 s apart [data].
            AbilityTypes.MortarBarrage => new(id, "strike", "point", rank, Cooldown("MortarBarragePropsTable"), Ms("MortarBarragePropsTable", "Delay_ms"),
                Prop("MortarBarragePropsTable", "NumExplosions", 10) * Prop("MortarBarragePropsTable", "TimeBetweenExplosions_ms", 750) / 1000f,
                Prop("MortarBarragePropsTable", "Radius", 30), Prop("MortarBarragePropsTable", "Damage", 150), "mortar barrage"),
            // Precision strike (the bunker buster): the table has only times [data]; the blast [guess].
            AbilityTypes.PrecisionStrike => new(id, "strike", "point", rank, Cooldown("PrecisionStrikePropsTable"), Ms("PrecisionStrikePropsTable", "Delay_ms"), 1f, 12f, 300f, "precision strike"),
            // Sensor and recon UAV: show the enemy within 50 m for 60 s [data]; the brain does not use them yet.
            AbilityTypes.Sensor => new(id, "reveal", "point", rank, Cooldown("AbilitySensorPropsTable"), Ms("AbilitySensorPropsTable", "Delay_ms"),
                Prop("AbilitySensorPropsTable", "Duration_ms", 60000) / 1000f, Prop("AbilitySensorPropsTable", "AttackerRadius", 50), 0f, "sensor"),
            AbilityTypes.ReconUav => new(id, "reveal", "point", rank, Cooldown("AbilityReconUAVPropsTable"), Ms("AbilityReconUAVPropsTable", "Delay_ms"),
                Prop("AbilityReconUAVPropsTable", "Duration_ms", 60000) / 1000f, Prop("AbilityReconUAVPropsTable", "AttackerRadius", 50), 0f, "recon UAV"),
            // Gas: 30 a second within 20 m for 30 s [data]; counted as one blast of what a person takes in 5 s [guess].
            AbilityTypes.GasBombardment => new(id, "strike", "point", rank, Cooldown("GasBombardmentPropsTable"), Ms("GasBombardmentPropsTable", "Delay_ms"),
                Prop("GasBombardmentPropsTable", "Duration_ms", 30000) / 1000f, Prop("GasBombardmentPropsTable", "GasFullDamageRadius", 20),
                5 * Prop("GasBombardmentPropsTable", "GasDamagePerSecond", 30), "gas"),
            // Strafing run: 150 a bomblet, 20 m, along 180 m for 2.2 s [data]; taken as a 20 m circle [guess].
            AbilityTypes.StrafingRun => new(id, "strike", "point", rank, Cooldown("StrafingRunPropsTable"), Ms("StrafingRunPropsTable", "Delay_ms"),
                Prop("StrafingRunPropsTable", "StrafeDuration_ms", 2200) / 1000f, Prop("StrafingRunPropsTable", "BombletFullDamageRadius", 20),
                Prop("StrafingRunPropsTable", "BombletDamage", 150), "strafing run"),
            // Guided artillery: the table has only times [data]; the blast [guess].
            AbilityTypes.GuidedArtillery => new(id, "strike", "point", rank, Cooldown("GuidedArtilleryPropsTable"), Ms("GuidedArtilleryPropsTable", "Delay_ms"), 3f, 15f, 200f, "guided artillery"),
            _ => null,
        };
        return a is null ? null : a with { Type = type };
    }

    /// <summary>
    /// A leader calls a strike at a point (MAG space). Refused (false) for a
    /// rank too low, an ability its side does not have, its side's mortar
    /// battery down, its own cooldown or the team's shared one. Lands after the
    /// ability's delay; every client is told (<see cref="Announce"/>).
    /// </summary>
    internal bool CallStrike(MagGame game, MagReservation caller, int abilityId, Vector3 at)
    {
        LeaderAbility? ability = AbilitiesFor(game.GameType, caller.Team).FirstOrDefault(a => a.Id == abilityId && a.Effect == "strike");
        return ability is not null && UseAbility(game, caller, ability, at);
    }

    /// <summary>
    /// A command ability used (a strike or a reveal at a point): the checks of
    /// <see cref="CallStrike"/>, then the cooldowns, the strike queued to land,
    /// and the squad's or platoon's ability data sent to every client.
    /// </summary>
    internal bool UseAbility(MagGame game, MagReservation caller, LeaderAbility ability, Vector3 at)
    {
        if (ability.Strategic)
            return UseStrategicAbility(game, caller, ability, at);
        if (ability.Type == 0 || RankOf(game, caller) < ability.Rank)
            return false;
        if (ability.Effect == "strike" && StrikesOff(game, caller.Team))
            return false; // its mortar battery is down (MagGameComponent.Armour.cs)
        if (!ScriptAllows(game, caller, ability))
            return false; // the level's script has it off for this platoon (Domination's air strikes until the AA battery falls)
        GameLeaders leaders = LeadersOf(game);
        uint now = server.Now;
        lock (leaders)
            if (!TryStrike(leaders, caller, ability, at, now))
                return false;
        Log.Information("{Tag} game {Game}: {Caller} called {Strike} at {At}", Tag, game.Id, caller.AccountName, ability.Label, at);
        Announce(game, caller, ability, at, now);
        return true;
    }

    internal const int StrategicWaveDeltaMs = 10_000;

    /// <summary>Executes an OIC strategic asset (Signals Jamming, Satellite Sweep, Tactical Strike refresh, Blockade, Rapid Redeploy).</summary>
    internal bool UseStrategicAbility(MagGame game, MagReservation caller, LeaderAbility ability, Vector3 at)
    {
        if (!ability.Strategic || RankOf(game, caller) < ability.Rank)
            return false;
        GameLeaders leaders = LeadersOf(game);
        uint now = server.Now;
        lock (leaders)
            if (!ApplyStrategic(leaders, game, caller, ability, now))
                return false;
        Log.Information("{Tag} game {Game}: OIC {Caller} activated strategic asset {Ability} at {At}", Tag, game.Id, caller.AccountName, ability.Label, at);
        return true;
    }

    /// <summary>Applies an OIC strategic asset's cooldown and effect under <paramref name="leaders"/>' lock.</summary>
    internal static bool ApplyStrategic(GameLeaders leaders, MagGame? game, MagReservation caller, LeaderAbility ability, uint now)
    {
        if (!ability.Strategic || (uint)caller.Team >= MagGame.MaxTeams)
            return false;
        if (leaders.ReadyAt.TryGetValue((caller, ability.Id), out uint ready) && unchecked((int)(now - ready)) < 0)
            return false;
        leaders.ReadyAt[(caller, ability.Id)] = now + (uint)(ability.CooldownS * 1000);
        uint durationMs = (uint)Math.Max(1000f, ability.DurationS * 1000f);
        switch (ability.Effect)
        {
            case "jam":
                for (int t = 0; t < MagGame.MaxTeams; t++)
                    if (t != caller.Team)
                        leaders.JammedUntil[t] = now + durationMs;
                break;
            case "refresh":
                foreach ((MagReservation, int) key in leaders.ReadyAt.Keys.Where(k => k.Item1.Team == caller.Team && k.Item2 < AbilityBase + 20).ToList())
                    leaders.ReadyAt.Remove(key);
                leaders.TeamStrikeAt.Remove(caller.Team);
                break;
            case "respawn_slow":
                for (int t = 0; t < MagGame.MaxTeams; t++)
                    if (t != caller.Team)
                        leaders.BlockadeUntil[t] = now + durationMs;
                SyncSpawnWaveDeltas(leaders, game, now);
                break;
            case "respawn_fast":
                leaders.RapidRedeployUntil[caller.Team] = now + durationMs;
                SyncSpawnWaveDeltas(leaders, game, now);
                break;
            case "reveal":
                break;
            default:
                return false;
        }
        return true;
    }

    internal static void SyncSpawnWaveDeltas(GameLeaders leaders, MagGame? game, uint now)
    {
        int teams = game?.TeamCount ?? MagGame.MaxTeams;
        for (int t = 0; t < teams && t < MagGame.MaxTeams; t++)
        {
            int delta = (leaders.BlockadeUntil[t] != 0 && unchecked((int)(now - leaders.BlockadeUntil[t])) < 0 ? StrategicWaveDeltaMs : 0)
                + (leaders.RapidRedeployUntil[t] != 0 && unchecked((int)(now - leaders.RapidRedeployUntil[t])) < 0 ? -StrategicWaveDeltaMs : 0);
            if (leaders.WaveDelta[t] != delta)
            {
                leaders.WaveDelta[t] = delta;
                game?.SetSpawnWaveDeltaMs(t, delta);
            }
        }
    }

    /// <summary>The cooldown rule (the caller holds the lock): blocked while enemy Signals Jamming is active, then per-leader and team cooldowns.</summary>
    internal static bool TryStrike(GameLeaders leaders, MagReservation caller, LeaderAbility ability, Vector3 at, uint now)
    {
        if (!ability.Strategic && (uint)caller.Team < MagGame.MaxTeams
            && leaders.JammedUntil[caller.Team] != 0 && unchecked((int)(now - leaders.JammedUntil[caller.Team])) < 0)
            return false;
        if (leaders.ReadyAt.TryGetValue((caller, ability.Id), out uint ready) && unchecked((int)(now - ready)) < 0)
            return false;
        if (leaders.TeamStrikeAt.TryGetValue(caller.Team, out uint team) && unchecked((int)(now - team)) < 0)
            return false;
        leaders.ReadyAt[(caller, ability.Id)] = now + (uint)(ability.CooldownS * 1000);
        leaders.TeamStrikeAt[caller.Team] = now + (uint)(StrikeSharedCooldownS * 1000);
        if (ability.Effect == "strike")
            leaders.Strikes.Add((now + (uint)(ability.DelayS * 1000), caller, ability, at));
        return true;
    }

    /// <summary>
    /// Tells every client an ability was used, the way the in-client server
    /// does (squad 0x7598c4, platoon 0x757470) [C]: the caller's squad (a
    /// squad leader's ability) or platoon (a platoon leader's) gets its ability
    /// slot type − 1 = {target, squad, now, not a request} and bit type − 1 set
    /// in its activeTypesMask, in one update. A client runs an ability whose
    /// bit is newly set and whose slot just changed (squad 0x7b158 → 0x79360 →
    /// 0x36cfd4; platoon 0x78434) [C], which is when its strike or UAV shows
    /// [guess: the effects themselves are not traced]. The bit is cleared when
    /// the ability is over (<see cref="EndAbilities"/>), so the next use is new again.
    /// </summary>
    private void Announce(MagGame game, MagReservation caller, LeaderAbility ability, Vector3 at, uint now)
    {
        if (!ClientSwitches.AbilitySlots)
            return;
        // The aircraft (cluster bombs, precision strike, recon UAV, strafing run) crash a client that is told
        // of one: live 2026-12-04 00:25:20, cluster bombs legitimately called after the AA fell, the PS3's
        // mage_g.self faulted reading 0x1a off a null pointer at 0x45750 (lv2 dump). The artillery (mortar
        // barrage, gas, guided artillery) and the sensor go out and were seen to work.
        if (ClientSwitches.AircraftStrikes is false && ability.Type is AbilityTypes.ClusterBomb or AbilityTypes.PrecisionStrike
                or AbilityTypes.ReconUav or AbilityTypes.StrafingRun)
            return;
        if (settings.Version.Messages.Table.IdOf("NetMessageSquadPlatoonFrago") is null || ability.Type is < 1 or > AbilityData.Slots)
            return; // 1.00: its ability slots are not read
        GameLeaders leaders = LeadersOf(game);
        ushort unit = ability.Platoon ? (ushort)(caller.SquadIndex / types.SquadsPerPlatoon) : caller.SquadIndex;
        ushort mask;
        lock (leaders)
        {
            if (!ClientSwitches.SquadsCreatedOnce && !ability.Platoon && SquadHoldsPlatoonLeader(leaders, game.Seats, unit))
            {
                Log.Information("{Tag} game {Game}: {Caller}'s {Strike} not announced: squad {Squad} holds its platoon's leader", Tag, game.Id,
                    caller.AccountName, ability.Label, unit);
                return;
            }
            Dictionary<ushort, ushort> active = ability.Platoon ? leaders.PlatoonActive : leaders.SquadActive;
            mask = (ushort)(active.GetValueOrDefault(unit) | 1 << (ability.Type - 1));
            active[unit] = mask;
            uint endsAt = now + (uint)((ability.DelayS + Math.Max(ability.DurationS, 1f)) * 1000);
            leaders.Running.RemoveAll(r => r.Platoon == ability.Platoon && r.Unit == unit && r.Type == ability.Type);
            leaders.Running.Add((endsAt, ability.Platoon, unit, ability.Type));
        }
        AbilityData data = new(at, caller.SquadIndex, now);
        SendAbility(game, ability.Platoon, unit, new Dictionary<int, AbilityData> { [ability.Type - 1] = data }, mask);
    }

    /// <summary>
    /// Whether a squad holds its platoon's leader. Used only with
    /// <see cref="ClientSwitches.SquadsCreatedOnce"/> off. It was taken for the
    /// strike crash's cause (2026-12-04 08:50), but the log refutes it: on
    /// 2026-12-04 00:24 squads 20 and 25 held their platoons' leaders and their
    /// mortars went through, and squad 4, announced just before that crash,
    /// did not. GameSquad+0x18 >> 4 in 0x79360 is the squad's company, not the
    /// platoon leader [C]. The caller holds the lock.
    /// </summary>
    internal static bool SquadHoldsPlatoonLeader(GameLeaders leaders, IEnumerable<MagReservation> seats, ushort squad) =>
        seats.Any(s => s.SquadIndex == squad && leaders.Rank.GetValueOrDefault(s) >= Ranks.PlatoonLeader);

    /// <summary>Abilities whose time is over: their active bit cleared on every client (the slot left as it is).</summary>
    internal void EndAbilities(MagGame game)
    {
        GameLeaders leaders = LeadersOf(game);
        uint now = server.Now;
        List<(bool Platoon, ushort Unit, ushort Mask)> ended = [];
        lock (leaders)
        {
            foreach (var r in leaders.Running.Where(r => unchecked((int)(now - r.EndsAt)) >= 0).ToList())
            {
                leaders.Running.Remove(r);
                Dictionary<ushort, ushort> active = r.Platoon ? leaders.PlatoonActive : leaders.SquadActive;
                ushort mask = (ushort)(active.GetValueOrDefault(r.Unit) & ~(1 << (r.Type - 1)));
                active[r.Unit] = mask;
                ended.Add((r.Platoon, r.Unit, mask));
            }
            SyncSpawnWaveDeltas(leaders, game, now);
        }
        foreach ((bool platoon, ushort unit, ushort mask) in ended)
            SendAbility(game, platoon, unit, new Dictionary<int, AbilityData>(), mask);
    }

    /// <summary>A squad's or platoon's ability slots and active mask to every client in the game.</summary>
    private void SendAbility(MagGame game, bool platoon, ushort unit, IReadOnlyDictionary<int, AbilityData> slots, ushort mask)
    {
        int? platoonType = types.TryIdOf(UnitObject.PlatoonClass);
        if (platoon && platoonType is null)
            return;
        GameLeaders leaders = LeadersOf(game);
        int unitTeam = platoon ? unit / Math.Max(1, types.SquadsPerCompany / types.SquadsPerPlatoon) : unit / types.SquadsPerCompany;
        foreach (MagReservation viewer in game.Seats)
        {
            if (viewer.Connection is not { } connection || !viewer.CharacterCreated)
                continue;
            // Not to the unit's own side: every crash (lv2 dump 2026-12-04: 0x45610 reads a null speaker entity
            // at GameSquad+0x14a) came as the viewer's own side's ability was announced; the other side's went
            // through [guess: the friendly callout needs an entity our server never sets up].
            if (!ClientSwitches.OwnTeamAbilities && viewer.Team == unitTeam)
                continue;
            FieldUpdateBuilder update = new(types);
            if (platoon)
            {
                bool create;
                ushort? leader = null;
                lock (leaders)
                {
                    create = leaders.Created.GetOrCreateValue(viewer).Add(platoonType!.Value << 16 | unit);
                    if (create) // first sight of this platoon on that client: its leader too
                        leader = leaders.PlatoonSent.GetValueOrDefault(unit, UnitObject.NoLeader);
                }
                UnitObject o = UnitObject.PlatoonAbilities(unit, leader, create, slots, mask);
                update.Object(platoonType!.Value, unit, o.Write);
            }
            else
            {
                if (ClientSwitches.SquadsCreatedOnce && slots.Count > 0)
                {
                    // The client would run it with no platoon in the squad's strike callout and crash (0x45610).
                    bool ready;
                    lock (leaders)
                        ready = SquadCalloutReady(leaders, viewer, SquadKey(unit), PlatoonKey(unit), unit);
                    if (!ready)
                    {
                        Log.Information("{Tag} {Connection}: squad {Squad}'s ability not announced to {Account}: its platoon was created on that client before the squad, or never",
                            Tag, connection, unit, viewer.AccountName);
                        continue;
                    }
                }
                SquadObject squad = SquadOf(game, unit);
                squad.Abilities = slots;
                squad.ActiveTypes = mask;
                squad.Create = !ClientSwitches.SquadsCreatedOnce || NoteSquadCreated(viewer, unit);
                update.Object(types.Squad, squad.Index, squad.Write);
            }
            byte[] bytes = BuildUpdate(viewer, update);
            // Every announcement in full, while it is on trial (ClientSwitches.AbilitySlots, 2026-12-04).
            Log.Information("{Tag} {Connection}: ability slots of {Unit} {Index} (types {Mask:X4}: {Slots}) to {Account}: {Bytes}", Tag, connection,
                platoon ? "platoon" : "squad", unit, mask, string.Join(", ", slots.Select(kv => $"{kv.Key + 1}@{kv.Value}")), viewer.AccountName, Convert.ToHexString(bytes));
            Reply(connection, bytes);
        }
    }

    /// <summary>
    /// NetMessageCommandAbility (2.12 0x260) from a person's client: a squad
    /// leader's ability when the sender leads its squad, else its platoon's,
    /// as the in-client server decides (0x749b4c) [C]; then the same checks
    /// and effects as a bot leader's (<see cref="UseAbility"/>).
    /// </summary>
    private void CommandAbility(ScertConnection connection, ZipperBitReader reader, byte[] data)
    {
        if (ReservationOf(connection) is not { Game: { } game } seat || NetCommandAbility.Read(reader, data.Length - 2) is not { } request)
            return;
        bool squadLeader = SquadLeaderOf(game, seat.SquadIndex) == seat;
        LeaderAbility? ability = AbilitiesFor(game.GameType, seat.Team)
            .FirstOrDefault(a => a.Type == request.Type && a.Type != 0 && (squadLeader ? !a.Platoon : a.Platoon));
        bool ok = ability is not null && UseAbility(game, seat, ability, request.Target);
        Log.Information("{Tag} {Connection}: {Account} asked for command ability {Type} ({Label}) at {At}, squad {Squad} ({Result})", Tag, connection,
            seat.AccountName, request.Type, ability?.Label ?? "not theirs", request.Target, request.Squad, ok ? "used" : "refused");
    }

    /// <summary>What a landing strike does to one seat this far from its centre: the other side only, people only with <see cref="StrikesHurtPeople"/>; full inside 60% of the radius, falling to 0 at its edge [guess at the fall].</summary>
    internal static float StrikeDamage(MagReservation seat, MagReservation by, LeaderAbility ability, float distance)
    {
        if (seat.Team == by.Team || (!seat.IsBot && !StrikesHurtPeople) || distance > ability.RadiusM)
            return 0;
        float half = ability.RadiusM * 0.6f;
        // Battle Hardened (explosive) or Shallow Breath (gas) from a leader near, and skills [data: the modifiers].
        float taken = 1 + seat.Modifier(ability.Label.Contains("gas", StringComparison.OrdinalIgnoreCase) ? "kCharModChemicalDamageTaken" : "kCharModExplosiveDamageTaken");
        return ability.Damage * (distance <= half ? 1f : 1f - (distance - half) / (ability.RadiusM - half)) * MathF.Max(0f, taken);
    }

    /// <summary>Strikes whose delay is over land: a blast by distance on everyone on foot (people only with <see cref="StrikesHurtPeople"/>), and the brain hears it.</summary>
    internal void LandStrikes(MagGame game)
    {
        GameLeaders leaders = LeadersOf(game);
        List<(uint LandAt, MagReservation By, LeaderAbility Ability, Vector3 At)> due;
        uint now = server.Now;
        lock (leaders)
        {
            due = [.. leaders.Strikes.Where(s => now >= s.LandAt)];
            leaders.Strikes.RemoveAll(s => now >= s.LandAt);
        }
        foreach ((uint _, MagReservation by, LeaderAbility ability, Vector3 at) in due)
        {
            BotsOf(game)?.OnStrikeLanded(by, ability, at);
            if (ability.Damage > 0)
                StrikeOnStructures(game, by, ability.RadiusM, at); // MagGameComponent.Armour.cs
            foreach (MagReservation seat in game.Seats)
            {
                if (!seat.Alive || seat.Position is not { } position || VehicleOf(seat) is not null)
                    continue;
                float damage = StrikeDamage(seat, by, ability, Vector3.Distance(position, at));
                if (damage > 0)
                    Hurt(seat.Connection, seat, damage, by);
            }
        }
    }

    /// <summary>Every game, four times a second: strikes land, abilities end, and the leadership aura is refreshed.</summary>
    private void RunAbilities()
    {
        try
        {
            foreach (MagGame game in server.Games)
            {
                LandStrikes(game);
                EndAbilities(game);
                RunLeadershipAura(game);
            }
        }
        catch (Exception e)
        {
            Log.Error(e, "{Tag}: abilities", Tag);
        }
    }

    // ---- The leadership aura ----

    /// <summary>leadershipMaxSeparationRange: how near its leader a member must be to share the leader's perks [data].</summary>
    internal const float LeadershipRangeM = 30f;

    /// <summary>
    /// The leadership level a seat inherits (2.12 character field 20, the
    /// in-client server's 0x757d84): 3 when its company's OIC, 2 when its
    /// platoon's leader, 1 when its squad's leader is alive and within
    /// <see cref="LeadershipRangeM"/> of it (the highest that holds), else 0.
    /// The client adds that level's modifiers (character_leadership_abilities:
    /// the squad leader's faster reload, steadier breath, faster move and
    /// longer incapacitation; the platoon leader's and OIC's) to the character
    /// (0x47268 → 0x6feae8) [C]. A leader counts as near itself [guess]. The
    /// in-client server keeps a level 3 s after the leader leaves range, then
    /// drops it after 1 s more [C]; here it drops at the next check.
    /// </summary>
    internal static byte InheritedLevel(MagReservation seat, MagReservation? squadLeader, MagReservation? platoonLeader, MagReservation? commander)
    {
        if (!seat.Alive || seat.Position is not { } at)
            return 0;
        bool Near(MagReservation? leader) => leader is { Alive: true, Position: { } p } && Vector3.Distance(p, at) <= LeadershipRangeM;
        return Near(commander) ? (byte)3 : Near(platoonLeader) ? (byte)2 : Near(squadLeader) ? (byte)1 : (byte)0;
    }

    private void RunLeadershipAura(MagGame game)
    {
        GameLeaders leaders = LeadersOf(game);
        List<MagReservation> seated = [.. game.Seats.Where(s => s.CharacterCreated)];
        List<(MagReservation Seat, byte Level)> changed = [];
        lock (leaders)
        {
            Dictionary<int, MagReservation> platoonLeaders = [], commanders = [];
            foreach (MagReservation s in seated)
            {
                int rank = leaders.Rank.GetValueOrDefault(s);
                if (rank >= Ranks.PlatoonLeader)
                    platoonLeaders.TryAdd(s.SquadIndex / types.SquadsPerPlatoon, s);
                if (rank >= Ranks.Commander)
                    commanders.TryAdd(s.SquadIndex / types.SquadsPerCompany, s);
            }
            Dictionary<ushort, MagReservation?> squadLeaders = [];
            foreach (MagReservation s in seated)
            {
                if (!squadLeaders.TryGetValue(s.SquadIndex, out MagReservation? sl))
                    squadLeaders[s.SquadIndex] = sl = seated.FirstOrDefault(o => o.SquadIndex == s.SquadIndex && leaders.Rank.GetValueOrDefault(o) == Ranks.SquadLeader);
                byte level = InheritedLevel(s, sl, platoonLeaders.GetValueOrDefault(s.SquadIndex / types.SquadsPerPlatoon),
                    commanders.GetValueOrDefault(s.SquadIndex / types.SquadsPerCompany));
                if (leaders.Aura.GetValueOrDefault(s) != level)
                {
                    leaders.Aura[s] = level;
                    s.Perks = PerksOf(level); // the server applies them whatever the clients are told (2026-12-04)
                    changed.Add((s, level));
                }
            }
        }
        RunPerks(game);
        // The clients' own copy (field 20) stays off: it showed a person their leader's rank icon (ClientSwitches).
        if (!ClientSwitches.LeadershipAura || fieldsLayout.InheritedLeadership is null)
            return;
        foreach ((MagReservation seat, byte level) in changed)
            ToEveryone(game, seat.CharacterIndex, fields => CharacterObject.WriteInheritedLeadership(fields, fieldsLayout, level), "leadership aura");
    }

    /// <summary>
    /// The perks of each inherited leadership level, by modifier name: a level
    /// has its own and every lower level's (the wiki: "Platoon Leaders have all
    /// of the buffs of the Squad Leader, and the OIC has the buffs of squad
    /// leaders and platoon leaders") [data: v212 mag-abilities.json
    /// leadershipLevels, character_leadership_abilities.zpr; the names from
    /// its CHAR_MOD enum].
    /// </summary>
    private static readonly Lazy<IReadOnlyDictionary<string, double>[]> PerkLevels = new(() =>
    {
        JsonElement root = Abilities.Value.RootElement;
        JsonElement names = root.GetProperty("enums").GetProperty("CHAR_MOD");
        string NameOf(int id) => names.ValueKind == JsonValueKind.Array ? names[id].GetString()! : names.GetProperty(id.ToString()).GetString()!;
        List<IReadOnlyDictionary<string, double>> levels = [];
        Dictionary<string, double> running = [];
        foreach (JsonElement level in root.GetProperty("leadershipLevels").EnumerateArray())
        {
            foreach (JsonElement m in level.GetProperty("modifiers").EnumerateArray())
            {
                string name = NameOf(m.GetProperty("modifier").GetInt32());
                running[name] = running.GetValueOrDefault(name) + m.GetProperty("value").GetDouble();
            }
            levels.Add(new Dictionary<string, double>(running));
        }
        return [.. levels];
    });

    internal static IReadOnlyDictionary<string, double> PerksOf(byte level) =>
        PerkLevels.Value[Math.Min(level, (byte)(PerkLevels.Value.Length - 1))];

    /// <summary>[guess] First Aid (kCharModAutoHeal 5): health a second; Improvisation (kCharModAutoRepair 1): points of a vehicle's 100 a second.</summary>
    private const float PerkEvery = 1f;

    private readonly ConditionalWeakTable<MagGame, StrongBox<uint>> _perksAt = new();

    /// <summary>
    /// Once a second: First Aid heals everyone near an OIC, and Improvisation
    /// mends the vehicle or bunker someone near a platoon leader or OIC is in.
    /// </summary>
    private void RunPerks(MagGame game)
    {
        uint now = server.Now;
        StrongBox<uint> at = _perksAt.GetValue(game, _ => new StrongBox<uint>(now));
        if (unchecked((int)(now - at.Value)) < PerkEvery * 1000)
            return;
        float seconds = (now - at.Value) / 1000f;
        at.Value = now;
        foreach (MagReservation seat in game.Seats)
        {
            float heal = seat.Perk("kCharModAutoHeal");
            if (heal <= 0 || !seat.Alive || seat.Incapacitated || seat.MaxHealth <= 0 || seat.Health >= seat.MaxHealth)
                continue;
            seat.Health = MathF.Min(seat.MaxHealth, seat.Health + heal * seconds);
            float health = seat.Health;
            ToEveryone(game, seat.CharacterIndex, fields => CharacterObject.WriteDamage(fields, fieldsLayout, new DamageModel(health), null), "first aid");
        }
        foreach (VehicleRun vehicle in VehiclesOf(game))
        {
            float max = vehicle.Model.Data.MaxHitpoints ?? 0;
            float mend = 0;
            float health;
            lock (vehicle)
            {
                if (vehicle.Destroyed || max <= 0 || vehicle.Health >= max)
                    continue;
                foreach (MagReservation s in game.Seats)
                    if (s.Alive && vehicle.Occupants.Contains(s.CharacterIndex))
                        mend = MathF.Max(mend, s.Perk("kCharModAutoRepair"));
                if (mend <= 0)
                    continue;
                vehicle.Health = MathF.Min(max, vehicle.Health + max * mend / 100f * seconds);
                health = vehicle.Health;
            }
            VehicleFields layout = data.NetFields.Vehicle(vehicle.NetClass)!;
            ToEveryoneVehicle(game, vehicle, fields => VehicleObject.WriteDamage(fields, layout, health, null), "improvisation");
        }
    }

    /// <summary>Cut the Blue Wire: an actor's time to arm or pull a charge on a demolition objective (kCharModDemolitionTime -0.3), 1 otherwise.</summary>
    internal static float DemolitionScale(MagReservation actor, ObjectiveRun run) =>
        run.Info.Class?.StartsWith("ObjectiveDemolition", StringComparison.Ordinal) == true ? MathF.Max(0.1f, 1f + actor.Perk("kCharModDemolitionTime")) : 1f;
}

public sealed partial class MagGameComponent
{
    /// <summary>An objective's object handle (2.12 0x0D800000 | net index; the brain's objective id is the net index).</summary>
    internal uint ObjectiveHandle(int index) => ObjectiveObject.ObjectId(types.Objective, (ushort)index);

    /// <summary>The object handle of the vehicle at a place in <see cref="BotVehicles"/>, or null.</summary>
    internal uint? VehicleHandle(MagGame game, int place)
    {
        IReadOnlyList<VehicleRun> vehicles = VehiclesOf(game);
        if ((uint)place >= (uint)vehicles.Count || types.TryIdOf(vehicles[place].NetClass) is not { } type)
            return null;
        return ((uint)type << 24) | NetHit.HandleFlag | vehicles[place].Index;
    }

    /// <summary>What an object handle names for the brain: an objective's net index, a vehicle's place in <see cref="BotVehicles"/>, or nothing.</summary>
    internal (bool Objective, int Index)? Named(MagGame game, uint handle)
    {
        if (handle == uint.MaxValue || !NetHit.IsHandle(handle))
            return null;
        int type = NetHit.TypeOf(handle);
        ushort index = NetHit.IndexOf(handle);
        if (type == types.Objective)
            return (true, index);
        IReadOnlyList<VehicleRun> vehicles = VehiclesOf(game);
        for (int i = 0; i < vehicles.Count; i++)
            if (vehicles[i].Index == index && types.TryIdOf(vehicles[i].NetClass) == type)
                return (false, i);
        return null;
    }
}
