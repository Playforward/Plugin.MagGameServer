using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// One running game: its level, game type, rules, the PMC on each team,
/// spawn waves, and the players holding or taking a seat in it.
/// </summary>
/// <remarks>
/// Team 0 attacks and team 1 defends the level (gameproperties.zpr's rules
/// are per team in that order). The client learns each team's PMC from
/// ClientGameInfo (<see cref="Protocol.ClientGameInfo"/>) and each
/// character's team from its NetDataCharacterInfo.
/// </remarks>
/// <remarks>
/// Players don't spawn when they ask to. Zipper's spawn manager queues a
/// ConfirmRespawn and spawns everyone waiting on a team at that team's next
/// wave (SimSpawnPointManager::InitSpawnTimes, CalcNextSpawnTime 0x853c98:
/// next = now + interval; SimGameState::OnPlayerSpawnWave). The next wave's
/// time is replicated in the GameState object, and the client's spawn
/// screen counts down to it (TeamRespawnTimer, 0x556b7c). The first wave
/// comes SpawnInitialDelay after the game starts.
/// </remarks>
public sealed class MagGame
{
    /// <summary>The most teams a game has: Escalation's three (the game state's and score's tables have three, 2.12 0x3d058c, 0x69756c) [C].</summary>
    public const int MaxTeams = 3;

    /// <summary>The game's teams: m_numFactions. In two-team games team 0 attacks and team 1 defends (gameproperties.zpr).</summary>
    public int TeamCount => Rules.NumFactions;

    private readonly uint[] _nextWave;
    private readonly int[] _waveDeltaMs = new int[MaxTeams];
    private readonly int[] _factions;
    private readonly List<MagReservation> _seats = [];
    private readonly List<MagReservation> _held = [];
    private readonly List<PendingGrenade> _grenades = [];
    private readonly List<PendingRocket> _rockets = [];
    private readonly List<PendingMine> _mines = [];
    private uint _nextMineId = 0x70000000u;

    /// <param name="id">The game's id, which the lobby gives the client as its game and world.</param>
    /// <param name="rules">The game type's entry in the game creation table.</param>
    /// <param name="level">The level, one of the game type's.</param>
    /// <param name="attackingFaction">Team 0's PMC.</param>
    /// <param name="defendingFaction">Team 1's PMC: the level's owner, or the same PMC for a game against itself.</param>
    /// <param name="startTime">When the game starts, on the game server's clock (ms).</param>
    /// <param name="thirdFaction">Team 2's PMC, in a game of three.</param>
    public MagGame(uint id, GameTypeRules rules, GameLevelData level, int attackingFaction, int defendingFaction, uint startTime, int? thirdFaction = null)
    {
        Id = id;
        Rules = rules;
        LevelData = level;
        _factions = thirdFaction is { } third ? [attackingFaction, defendingFaction, third] : [attackingFaction, defendingFaction];
        _nextWave = new uint[TeamCount];
        StartTime = startTime;
        for (int team = 0; team < TeamCount; team++)
            _nextWave[team] = startTime + level.SpawnInitialDelay(team);
    }

    public uint Id { get; }
    /// <summary>The game type's name (<see cref="MagGameTypes"/>).</summary>
    public string GameType => Rules.Name;
    public GameTypeRules Rules { get; }
    public GameLevelData LevelData { get; }
    public string Level => LevelData.Level;

    private IReadOnlyList<ObjectiveRun>? _objectives;

    /// <summary>
    /// The level's objectives while the game runs, in net index order
    /// (<see cref="ObjectiveTable"/>), each in its level's initial state; set
    /// up on first use with the build's state numbers.
    /// </summary>
    public IReadOnlyList<ObjectiveRun> ObjectivesWith(ObjectiveStates states)
    {
        if (_objectives is { } objectives)
            return objectives;
        ObjectiveRun[] created = [.. ObjectiveTable.For(Level).Select(o => new ObjectiveRun(o, states.IdOf(o.InitialState ?? "Deactivated"), StartTime))];
        foreach (ObjectiveRun run in created)
            run.EnterSequence(states.NameOf(run.State), StartTime);
        return Interlocked.CompareExchange(ref _objectives, created, null) ?? created;
    }

    private IReadOnlyList<VehicleRun>? _vehicles;

    /// <summary>
    /// The game's vehicles (<see cref="Vehicles.ForLevel"/>), made on first
    /// use from the build's vehicle table; <paramref name="canPlace"/> says
    /// which replicated classes can be placed.
    /// </summary>
    public IReadOnlyList<VehicleRun> VehiclesWith(VehicleTable table, Func<VehicleData, bool> canPlace, Action<string>? skipped = null, TurretPlan? turrets = null)
    {
        if (_vehicles is { } vehicles)
            return vehicles;
        IReadOnlyList<VehicleRun> created = Battle.Vehicles.ForLevel(Level, table, FactionOf, canPlace, skipped, turrets);
        return Interlocked.CompareExchange(ref _vehicles, created, null) ?? created;
    }

    /// <summary>When the game started, on the game server's clock (ms).</summary>
    public uint StartTime { get; }

    private GameScore? _score;

    /// <summary>Whether the game is over (a team ran out of points); an ended game takes no new players.</summary>
    public bool Ended => _score?.End is not null;

    /// <summary>The teams' points, the score bleed, the global flags and the end of the game, from the level's rules on first use.</summary>
    public GameScore Score
    {
        get
        {
            if (_score is { } score)
                return score;
            GameScore created = new([.. Enumerable.Range(0, TeamCount).Select(LevelData.StartingPoints)], LevelData.MajorVictoryPercent, LevelData.EndGameDelay,
                LevelData.ClockEndGameTime is { } clock ? StartTime + clock : null, lowestWins: TeamCount == MaxTeams);
            return Interlocked.CompareExchange(ref _score, created, null) ?? created;
        }
    }

    /// <summary>The PMC playing on <paramref name="team"/> (0 attacks, 1 defends).</summary>
    public int FactionOf(int team) => _factions[team];

    public int AttackingFaction => _factions[0];
    public int DefendingFaction => _factions[1];

    /// <summary>Team 2's PMC, null in a game of two.</summary>
    public int? ThirdFaction => _factions.Length > 2 ? _factions[2] : null;

    /// <summary>Everyone holding or taking a seat, on all teams.</summary>
    public int PlayerCount => Enumerable.Range(0, TeamCount).Sum(PlayersOn);

    /// <summary>People in the game or on their way: <see cref="PlayerCount"/> without the bots.</summary>
    public int PeopleCount => Enumerable.Range(0, TeamCount).Sum(PeopleOn);

    private readonly Dictionary<ushort, bool> _spawnPointsActive = [];

    /// <summary>Spawn points whose use play has changed from the level's (forward spawns), by client spawn index.</summary>
    public IReadOnlyDictionary<ushort, bool> SpawnPointsActive
    {
        get { lock (_spawnPointsActive) return new Dictionary<ushort, bool>(_spawnPointsActive); }
    }

    /// <summary>Makes a spawn point usable or not (a forward spawn following its objective); true if that changed it.</summary>
    public bool SetSpawnPointActive(ushort point, bool active)
    {
        lock (_spawnPointsActive)
        {
            if (_spawnPointsActive.TryGetValue(point, out bool was) && was == active)
                return false;
            _spawnPointsActive[point] = active;
            return true;
        }
    }

    /// <summary>The time of a team's next spawn wave, on the game server's clock (ms).</summary>
    public uint NextWave(int team) => _nextWave[team];

    /// <summary>The players connected to the game.</summary>
    public IReadOnlyList<MagReservation> Seats
    {
        get { lock (_seats) return [.. _seats]; }
    }

    /// <summary>The seats held for players who haven't connected yet.</summary>
    public IReadOnlyList<MagReservation> Held
    {
        get { lock (_seats) return [.. _held]; }
    }

    /// <summary>How many players hold or have taken a seat on <paramref name="team"/>.</summary>
    public int PlayersOn(int team)
    {
        lock (_seats)
            return _seats.Count(s => s.Team == team) + _held.Count(s => s.Team == team);
    }

    /// <summary>How many people (not bots) hold or have taken a seat on <paramref name="team"/>.</summary>
    public int PeopleOn(int team)
    {
        lock (_seats)
            return _seats.Count(s => s.Team == team && !s.IsBot) + _held.Count(s => s.Team == team && !s.IsBot);
    }

    /// <summary>
    /// The team a player of <paramref name="faction"/> would play on, or null
    /// if their PMC isn't in this game or its team is full of people. Bots
    /// don't count: one gives its seat up when a person comes (BotGame). When
    /// both teams are the same PMC (a game against itself) it is the team
    /// with fewer people.
    /// </summary>
    public int? TeamFor(int faction)
    {
        lock (_seats)
        {
            int? best = null;
            for (int team = 0; team < TeamCount; team++)
            {
                if (_factions[team] != faction || PeopleOn(team) >= Rules.MaxPlayersPerTeam)
                    continue;
                if (best is not { } chosen || PeopleOn(team) < PeopleOn(chosen))
                    best = team;
            }
            return best;
        }
    }

    /// <summary>Holds a seat for a reservation until its player connects (<see cref="Seat"/>) or it lapses (<see cref="Release"/>).</summary>
    public void Hold(MagReservation reservation)
    {
        lock (_seats)
            _held.Add(reservation);
    }

    /// <summary>Gives up a held seat whose player never came.</summary>
    public void Release(MagReservation reservation)
    {
        lock (_seats)
            _held.Remove(reservation);
    }

    /// <summary>
    /// Takes a held seat for a player who connected, with the lowest client
    /// index from <paramref name="firstIndex"/> on that no other seated player has,
    /// kept below the game's player count: past it, the lowest free index under
    /// <paramref name="firstIndex"/>. A full 256-player game with firstIndex 1
    /// gave its last seat client 256, and the person's client froze as that
    /// character was shown (Domination, 2026-12-03) [guess: the client's
    /// characters are 0-255].
    /// </summary>
    public void Seat(MagReservation seat, ushort firstIndex = 0)
    {
        lock (_seats)
        {
            _held.Remove(seat);
            int limit = Rules.MaxPlayersPerTeam * TeamCount;
            ushort index = firstIndex;
            while (_seats.Any(s => s.ClientIndex == index))
                index++;
            if (index >= limit && limit > 0)
            {
                index = 0;
                while (_seats.Any(s => s.ClientIndex == index))
                    index++;
            }
            seat.ClientIndex = index;
            _seats.Add(seat);
        }
    }

    public void Unseat(MagReservation seat)
    {
        lock (_seats)
            _seats.Remove(seat);
    }

    /// <summary>Rockets and launched rounds in the air.</summary>
    public IReadOnlyList<PendingRocket> Rockets
    {
        get
        {
            lock (_rockets)
                return [.. _rockets];
        }
    }

    public void Fire(PendingRocket rocket)
    {
        lock (_rockets)
            _rockets.Add(rocket);
    }

    public void Land(PendingRocket rocket)
    {
        lock (_rockets)
            _rockets.Remove(rocket);
    }

    /// <summary>Grenades still waiting for their fuse.</summary>
    public IReadOnlyList<PendingGrenade> Grenades
    {
        get
        {
            lock (_grenades)
                return [.. _grenades];
        }
    }

    public void Throw(PendingGrenade grenade)
    {
        lock (_grenades)
            _grenades.Add(grenade);
    }

    /// <summary>Takes the grenades whose fuse has run out by <paramref name="now"/>.</summary>
    public IReadOnlyList<PendingGrenade> DueGrenades(uint now)
    {
        lock (_grenades)
        {
            List<PendingGrenade> due = _grenades.Where(g => unchecked((int)(now - g.ExplodesAt)) >= 0).ToList();
            _grenades.RemoveAll(due.Contains);
            return due;
        }
    }

    /// <summary>Arming delay for placed Claymores and AT mines, ms [guess].</summary>
    public const uint MineArmDelayMs = 2000;

    /// <summary>Active placed mines and claymores in the match.</summary>
    public IReadOnlyList<PendingMine> Mines
    {
        get
        {
            lock (_mines)
                return [.. _mines];
        }
    }

    /// <summary>Places a mine for <paramref name="owner"/>, evicting the oldest of the same item if <paramref name="maxPlaced"/> is reached.</summary>
    public PendingMine PlaceMine(System.Numerics.Vector3 position, System.Numerics.Quaternion orientation, ProjectileAmmo ammo, MagReservation owner, uint now, int itemId, int maxPlaced, out PendingMine? evicted)
    {
        PendingMine mine = new(Interlocked.Increment(ref _nextMineId), position, orientation, ammo, owner, now, now + MineArmDelayMs, itemId);
        evicted = null;
        lock (_mines)
        {
            if (maxPlaced > 0)
            {
                List<PendingMine> owned = _mines.Where(m => ReferenceEquals(m.Owner, owner) && m.ItemId == itemId).ToList();
                if (owned.Count >= maxPlaced)
                {
                    evicted = owned[0];
                    _mines.Remove(evicted);
                }
            }
            _mines.Add(mine);
        }
        return mine;
    }

    public bool RemoveMine(PendingMine mine)
    {
        lock (_mines)
            return _mines.Remove(mine);
    }

    public IReadOnlyList<PendingMine> RemoveMinesOf(MagReservation owner)
    {
        lock (_mines)
        {
            List<PendingMine> removed = _mines.Where(m => ReferenceEquals(m.Owner, owner)).ToList();
            if (removed.Count > 0)
                _mines.RemoveAll(m => ReferenceEquals(m.Owner, owner));
            return removed;
        }
    }

    /// <summary>
    /// Moves every team whose wave time has passed on to its next wave and
    /// returns those teams; their waiting players spawn now.
    /// </summary>
    public void SetSpawnWaveDeltaMs(int team, int deltaMs)
    {
        lock (_nextWave)
            if ((uint)team < (uint)_waveDeltaMs.Length)
                _waveDeltaMs[team] = deltaMs;
    }

    public IReadOnlyList<int> AdvanceWaves(uint now)
    {
        List<int> due = [];
        lock (_nextWave)
        {
            for (int team = 0; team < TeamCount; team++)
            {
                if (unchecked((int)(now - _nextWave[team])) < 0)
                    continue;
                uint interval = (uint)Math.Max(5000L, (long)LevelData.SpawnInterval(team) + _waveDeltaMs[team]);
                _nextWave[team] = now + interval;
                due.Add(team);
            }
        }
        return due;
    }
}
