using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>A player waiting in a game type's queue, as their PMC, since <see cref="Since"/> (a server clock tick, for ordering).</summary>
public sealed record QueuedPlayer(MagJoinRequest Request, int Faction, long Since, Action<MagJoinTicket?> Answer);

/// <summary>A game the queue can start: its level, the PMC on each team, and who goes on each team.</summary>
public sealed record GamePlan(GameLevelData Level, int AttackingFaction, int DefendingFaction,
    IReadOnlyList<QueuedPlayer> Attackers, IReadOnlyList<QueuedPlayer> Defenders)
{
    /// <summary>Team 2's PMC, in a game of three.</summary>
    public int? ThirdFaction { get; init; }

    /// <summary>Who goes on team 2.</summary>
    public IReadOnlyList<QueuedPlayer> Third { get; init; } = [];
}

/// <summary>
/// Forms games from a game type's queue the way retail MAG did, as far as it
/// is known (docs/ORIGINAL-GAME.md): players wait per game type and PMC
/// until two teams can be formed; a game is between two PMCs, the attacker
/// (team 0) and the defender (team 1).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Who fights where follows the type's m_mapSelectionType. Owner (1.00,
/// which has no such field): a map's owner defends it, and Suppression is
/// one PMC against itself on its own map. Random or RoundRobin (every type in
/// 2.12): any two PMCs on any of the type's maps, and Suppression may still
/// be one PMC against itself.</item>
/// <item>Who attacks. Retail's rule isn't known; here the PMC whose
/// first player has waited longest attacks (the operator's choice,
/// 2026-10-26), then the longest-waiting possible defender. Two PMCs are
/// preferred over one PMC against itself.</item>
/// <item>Size. A game between two PMCs starts once each has half the
/// minimum waiting (m_minPlayers / 2, rounded up, at least one); one PMC
/// against itself once it has the whole minimum (at least one, so a
/// minimum of 1 lets a lone player start a Suppression game). A game takes
/// everyone waiting on each side up to the team's capacity
/// (m_maxPlayers / m_numFactions), oldest first.</item>
/// <item>Map. Owner: the defender's. Random: any hostable map of the type.
/// RoundRobin: the hostable map with fewest games running, then the
/// table's order. A map is hostable when the server has its data (spawn
/// points).</item>
/// <item>Three-PMC game types (Escalation) have every PMC in the game. It
/// starts once the minimum is waiting with each PMC holding at least a third
/// of it, rounded down, so a small minimum can start with a PMC missing.
/// The longest-waiting PMC is team 0 [guess: retail's order isn't known].</item>
/// </list>
/// </remarks>
public static class MagMatchmaker
{
    /// <param name="rules">The game type.</param>
    /// <param name="waiting">The type's queue, oldest first.</param>
    /// <param name="minPlayers">Players the game needs to start, all sides together.</param>
    /// <param name="hostable">Whether the server can run a level.</param>
    /// <param name="gamesOn">How many games are running on a level.</param>
    /// <param name="random">Picks the map for Random selection.</param>
    /// <param name="botsFill">
    /// Bots will fill whatever seats people leave (the server's Bots setting):
    /// then one PMC with the minimum waiting needn't wait for a second PMC in
    /// a two-PMC mode, it plays a PMC of bots (<see cref="AgainstBots"/>).
    /// </param>
    /// <returns>The next game to start, or null if the queue can't form one.</returns>
    public static GamePlan? NextGame(GameTypeRules rules, IReadOnlyList<QueuedPlayer> waiting, int minPlayers,
        Func<string, bool> hostable, Func<string, int> gamesOn, Random random, bool botsFill = false)
    {
        List<GameLevelData> levels = [.. rules.Levels.Where(l => hostable(l.Level))];
        if (levels.Count == 0)
            return null;
        if (rules.NumFactions == MagGame.MaxTeams)
            return NextThreeWay(rules, levels, waiting, minPlayers, gamesOn, random);
        bool ownedMaps = rules.MapSelection == MapSelection.Owner;

        // Two PMCs: each side needs its half of the minimum; one PMC against itself needs the minimum in all.
        int perTeam = Math.Max(1, (minPlayers + 1) / 2);
        int alone = Math.Max(1, minPlayers);
        Dictionary<int, List<QueuedPlayer>> byFaction = waiting
            .GroupBy(p => p.Faction)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.Since).ToList());
        long HeadOf(int faction) => byFaction.TryGetValue(faction, out List<QueuedPlayer>? q) ? q[0].Since : long.MaxValue;
        int CountOf(int faction) => byFaction.TryGetValue(faction, out List<QueuedPlayer>? q) ? q.Count : 0;

        List<(int Attacker, int Defender)> pairs = [];
        foreach (int attacker in byFaction.Keys)
        {
            foreach (int defender in byFaction.Keys)
            {
                bool againstItself = attacker == defender;
                if (againstItself ? !rules.AgainstItself || CountOf(attacker) < alone
                                  : CountOf(attacker) < perTeam || CountOf(defender) < perTeam)
                    continue;
                // With owned maps, two PMCs only meet in a battle mode; and only where the defender's map can be run.
                if (ownedMaps && (!againstItself && rules.AgainstItself || levels.All(l => l.OwningFaction != defender)))
                    continue;
                pairs.Add((attacker, defender));
            }
        }
        if (pairs.Count == 0)
            return botsFill ? AgainstBots(rules, levels, byFaction, alone, ownedMaps, gamesOn, random) : null;

        (int attackingFaction, int defendingFaction) = pairs
            .OrderBy(c => c.Attacker == c.Defender)             // two PMCs before one against itself
            .ThenBy(c => HeadOf(c.Attacker))                    // the longest-waiting PMC attacks
            .ThenBy(c => HeadOf(c.Defender))
            .First();
        GameLevelData chosen = PickLevel(rules, levels, defendingFaction, gamesOn, random);

        int capacity = rules.MaxPlayersPerTeam;
        if (attackingFaction == defendingFaction)
        {
            // One PMC against itself: oldest first, alternating sides.
            List<QueuedPlayer> players = [.. byFaction[attackingFaction].Take(2 * capacity)];
            return new GamePlan(chosen, attackingFaction, defendingFaction,
                [.. players.Where((_, i) => i % 2 == 0)], [.. players.Where((_, i) => i % 2 == 1)]);
        }
        return new GamePlan(chosen, attackingFaction, defendingFaction,
            [.. byFaction[attackingFaction].Take(capacity)], [.. byFaction[defendingFaction].Take(capacity)]);
    }

    private static GameLevelData PickLevel(GameTypeRules rules, List<GameLevelData> levels, int owner, Func<string, int> gamesOn, Random random) => rules.MapSelection switch
    {
        MapSelection.Owner => levels.First(l => l.OwningFaction == owner),
        MapSelection.Random => levels[random.Next(levels.Count)],
        _ => levels.OrderBy(l => gamesOn(l.Level)).First(),
    };

    /// <summary>The PMCs, by FactionType (Valor 0, Raven 1, SVER 2).</summary>
    private static readonly int[] AllFactions = [0, 1, 2];

    /// <summary>
    /// A game for one PMC with no other PMC waiting, against a PMC of bots:
    /// the longest-waiting PMC with the minimum, on a side drawn at random
    /// (with owned maps, a side the level allows), against another PMC with
    /// nobody in it. Asked for by the owner (2026-11-17): every mode playable
    /// by one person.
    /// </summary>
    private static GamePlan? AgainstBots(GameTypeRules rules, List<GameLevelData> levels, Dictionary<int, List<QueuedPlayer>> byFaction, int alone,
        bool ownedMaps, Func<string, int> gamesOn, Random random)
    {
        (int faction, List<QueuedPlayer> people) = byFaction.Where(f => f.Value.Count >= alone).OrderBy(f => f.Value[0].Since).FirstOrDefault();
        if (people is null)
            return null;
        List<(int Attacker, int Defender)> options = [];
        foreach (int other in AllFactions.Where(f => f != faction))
        {
            foreach ((int attacker, int defender) in new[] { (faction, other), (other, faction) })
                if (!ownedMaps || levels.Any(l => l.OwningFaction == defender))
                    options.Add((attacker, defender));
        }
        if (options.Count == 0)
            return null;
        (int attacking, int defending) = options[random.Next(options.Count)];
        List<QueuedPlayer> players = [.. people.Take(rules.MaxPlayersPerTeam)];
        return new GamePlan(PickLevel(rules, levels, defending, gamesOn, random), attacking, defending,
            attacking == faction ? players : [], defending == faction ? players : []);
    }

    /// <summary>A game of all three PMCs (see the remarks).</summary>
    private static GamePlan? NextThreeWay(GameTypeRules rules, List<GameLevelData> levels, IReadOnlyList<QueuedPlayer> waiting, int minPlayers,
        Func<string, int> gamesOn, Random random)
    {
        List<QueuedPlayer>[] queues = [.. Enumerable.Range(0, rules.NumFactions).Select(f => waiting.Where(p => p.Faction == f).OrderBy(p => p.Since).ToList())];
        if (waiting.Count < Math.Max(1, minPlayers) || queues.Any(q => q.Count < minPlayers / rules.NumFactions))
            return null;
        int[] order = [.. Enumerable.Range(0, rules.NumFactions).OrderBy(f => queues[f].Count > 0 ? queues[f][0].Since : long.MaxValue).ThenBy(f => f)];
        int capacity = rules.MaxPlayersPerTeam;
        return new GamePlan(PickLevel(rules, levels, order[1], gamesOn, random), order[0], order[1], [.. queues[order[0]].Take(capacity)], [.. queues[order[1]].Take(capacity)])
        {
            ThirdFaction = order[2],
            Third = [.. queues[order[2]].Take(capacity)],
        };
    }
}
