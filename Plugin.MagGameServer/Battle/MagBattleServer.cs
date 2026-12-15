using Plugin.MagGameServer.Protocol;
using Plugin.Medius;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Transport;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// A seat held for one player between the lobby's NetJoinGameResponse and
/// the client's RT connect to the game server, which presents
/// <see cref="AccessKey"/>. Once connected the client claims it
/// (NetClientClaimReservationMessage); the game server string for that is
/// "client claimed reservation; clientIndex=%d sessionKey=%d" [C].
/// </summary>
public sealed record MagReservation(string AccessKey, int AccountId, string AccountName, uint GameId, uint Piuid, DateTime Expires, int JoinTransId)
{
    // A seat is one player's seat: equal only to itself. The record's
    // generated equality, hash and ToString walk every property, and
    // Healing.Healer and DownedBy point at seats, a self-heal at the seat
    // itself: hashing a self-healing seat (Attackers.Add when it hurt
    // someone) recursed until the stack overflowed and took the server down
    // (2026-11-23, the first match with bots healing themselves). The hash
    // also changed whenever a field did (AGENTS.md section 8).
    public bool Equals(MagReservation? other) => ReferenceEquals(this, other);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    public override string ToString() => $"MagReservation {{ {AccountName}, character {ClientIndex} }}";

    /// <summary>The lobby (MLS) connection the join came in on, where the join is confirmed.</summary>
    public ScertConnection? Lobby { get; init; }

    /// <summary>The player's soldier as the lobby had it when they joined.</summary>
    public MagCharacter? Character { get; init; }

    /// <summary>The last FieldUpdate seqno sent to this player; the client wants them to grow.</summary>
    public uint UpdateSequence { get; set; }

    /// <summary>Whether the game state object has been activated on the client (activating it again re-creates it).</summary>
    public bool GameStateActivated { get; set; }

    /// <summary>Whether the client has sent ClientEnterGame.</summary>
    public bool EnteredGame { get; set; }

    /// <summary>The game the player is seated in.</summary>
    public required MagGame Game { get; init; }

    /// <summary>The player's team in that game (0 attacks, 1 defends).</summary>
    public int Team { get; init; }

    public string GameType => Game.GameType;
    public string Level => Game.Level;

    /// <summary>The game server connection the player took the seat on.</summary>
    public ScertConnection? Connection { get; set; }

    /// <summary>Whether the player has asked to respawn (ConfirmRespawn) and waits for their team's next wave.</summary>
    public bool RespawnRequested { get; set; }

    /// <summary>Where the player's character last said it was (its own updates, field 5).</summary>
    public System.Numerics.Vector3? Position { get; set; }

    /// <summary>The character's latest aim pitch (field 6) and yaw (field 7), as its client last sent them or the respawn set them.</summary>
    public byte? Pitch { get; set; }
    public ushort? Yaw { get; set; }

    /// <summary>Whether the character is spawned and alive.</summary>
    public bool Alive { get; set; }

    /// <summary>The character's health, which the server owns (damage model, field 8).</summary>
    public float Health { get; set; }

    /// <summary>The character's full health this life (its class's, set at respawn); heals restore a percent of it.</summary>
    public float MaxHealth { get; set; }

    /// <summary>A heal the character is getting, given out over time (see <see cref="HealInProgress"/>).</summary>
    public HealInProgress? Healing { get; set; }

    /// <summary>The players who have hurt the character since it spawned; those who didn't kill it get an assist.</summary>
    public HashSet<MagReservation> Attackers { get; } = [];

    /// <summary>
    /// The soldier's skill modifiers (kCharMod name → the sum over their
    /// skills, <see cref="Plugin.Medius.Extensions.Mag.MagSkillTable.Modifiers"/>),
    /// set when they take their seat.
    /// </summary>
    public IReadOnlyDictionary<string, double> Modifiers { get; set; } = new Dictionary<string, double>();

    /// <summary>A modifier's sum: its skills' and its leadership perks' (<see cref="Perks"/>), 0 with neither.</summary>
    public float Modifier(string name) => (float)(Modifiers.GetValueOrDefault(name) + Perks.GetValueOrDefault(name));

    /// <summary>
    /// The leadership perks it has now, by modifier name: its nearby leaders'
    /// (MagGameComponent.Leaders.cs, worked out every second); empty when no
    /// leader is near.
    /// </summary>
    public IReadOnlyDictionary<string, double> Perks { get; set; } = new Dictionary<string, double>();

    /// <summary>A leadership perk's modifier alone, 0 without it: for where the server applies a perk that skills did not reach before.</summary>
    public float Perk(string name) => (float)Perks.GetValueOrDefault(name);

    /// <summary>
    /// While the character is downed: when it bleeds out (server ms), who
    /// downed it (credited if it dies), and the damage it has taken since
    /// (it dies at the build's threshold).
    /// </summary>
    public uint? BleedsOutAt { get; set; }
    public MagReservation? DownedBy { get; set; }
    public float DamageWhileDown { get; set; }
    public bool Incapacitated => BleedsOutAt is not null;

    /// <summary>What the character carries since its last respawn.</summary>
    public Plugin.Medius.Extensions.Mag.MagLoadout? Carried { get; set; }

    /// <summary>The loadout the player last picked in the game (SelectLoadout 0x252), if any.</summary>
    public byte? SelectedLoadout { get; set; }

    /// <summary>The spawn point the player last picked (CharacterSpawnSelection).</summary>
    public ushort SpawnPoint { get; set; }

    /// <summary>
    /// The player's client index in the game, given when they take their seat
    /// (<see cref="MagGame.Seat"/>): the claim answer tells the client, and it
    /// owns the objects whose owner field is this index.
    /// </summary>
    public ushort ClientIndex { get; set; }

    /// <summary>The player's character slot (MagNetObjectCharacter): the same number as <see cref="ClientIndex"/>.</summary>
    public ushort CharacterIndex => ClientIndex;

    /// <summary>
    /// The squad the player's character is in: the first squad of their team's
    /// company (set by the game server from the build's object table, see
    /// <see cref="Protocol.NetObjectTypes.SquadsPerCompany"/>).
    /// </summary>
    public ushort SquadIndex { get; set; }

    /// <summary>
    /// The other players' characters this player's client has been sent (by
    /// character index). Creating an active object again makes the client
    /// re-create its entity; two players whose characters were created 4 ms
    /// apart were each shown the other twice, and both clients later crashed
    /// (2026-11-01).
    /// </summary>
    public HashSet<ushort> Shown { get; } = [];

    /// <summary>The last state the player's client sent for its character (field 4), to log its changes (looking for aiming down sights).</summary>
    public NetCharacterState? LastState { get; set; }

    /// <summary>The last NetInventoryItem values the player's client sent for its character (fields 11 and 12), to log their changes.</summary>
    public (NetInventoryItem? A, NetInventoryItem? B) HeldItems { get; set; }

    /// <summary>Server clock (ms) of the last observed human shot (from NetHit or ammo decrement).</summary>
    public uint? LastFiredAt { get; set; }

    /// <summary>The inventory's id, bumped at every respawn and sent as the inventory handle's first byte (1..<see cref="InventoryHandle.IdCycle"/>).</summary>
    public byte InventoryRevision { get; set; }

    /// <summary>The player's score this game, sent as their scoreboard stats (NetCharacterStats).</summary>
    public int Kills { get; set; }
    public int Deaths { get; set; }
    public int Suicides { get; set; }
    public int Assists { get; set; }
    public int FriendliesKilled { get; set; }
    /// <summary>Health given to their own character and to others' this game.</summary>
    public float AmountHealedSelf { get; set; }
    public float AmountHealedOther { get; set; }
    /// <summary>Downed teammates this player revived.</summary>
    public int Resuscitations { get; set; }
    /// <summary>Battle experience earned this game (the build's experience awards, <see cref="BattleRules"/>).</summary>
    public float BattleExperience { get; set; }
    /// <summary>The whole points of <see cref="BattleExperience"/> already given to the soldier in the lobby.</summary>
    public uint ExperienceAwarded { get; set; }
    /// <summary>When the player entered the game (server ms), for TimePlayedSec.</summary>
    public uint? EnteredAt { get; set; }
    /// <summary>Times the player spawned this game.</summary>
    public int SpawnCount { get; set; }
    /// <summary>What this player did with objectives this game, by CharacterStatType name (<see cref="ObjectiveAwards"/>).</summary>
    public Dictionary<string, int> ObjectiveStats { get; } = [];

    /// <summary>Points of objectives' integrity this player restored this game (RepairUnits).</summary>
    public float RepairUnits { get; set; }
    /// <summary>The player's own experience bonus rates, by bonus stat (ShadowWarBonus, DirectiveBonus, ...), from the lobby.</summary>
    public IReadOnlyDictionary<string, float> BonusRates { get; set; } = new Dictionary<string, float>();
    /// <summary>How the game ended for the player, once it has.</summary>
    public GameResult? Result { get; set; }
    /// <summary>The player's experience with the end-of-game bonuses, once the game has ended.</summary>
    public GameExperience? FinalExperience { get; set; }
    /// <summary>The ribbons the player won, by index (<see cref="CharacterAwards.RibbonsWon"/>), once the game has ended.</summary>
    public IReadOnlyList<int>? Ribbons { get; set; }
    /// <summary>Whether the player's stats for this game went to the lobby.</summary>
    public bool StatsRecorded { get; set; }
    /// <summary>Kills since the last death, and the most this game.</summary>
    public int KillStreak { get; set; }
    public int KillStreakMax { get; set; }

    /// <summary>The player's last respawn, so a player who enters later can be shown the character where it spawned.</summary>
    public CharacterSpawn? LastSpawn { get; set; }

    /// <summary>Whether the player's character has been created on the clients (theirs and everyone else's in the game).</summary>
    public bool CharacterCreated { get; set; }

    /// <summary>
    /// A computer-controlled player (<see cref="BotGame"/>): a seat with no
    /// connection, whose character the game server moves itself.
    /// </summary>
    public bool IsBot { get; init; }
}

/// <summary>A heal being given out: <paramref name="Rate"/> health a second until <paramref name="Left"/> is used up, from <paramref name="Healer"/>, last given at <paramref name="LastAt"/> (server ms).</summary>
public sealed record HealInProgress(float Rate, float Left, MagReservation Healer, uint LastAt);


/// <summary>
/// The battle side of MAG: the queues the lobby puts players in, the games
/// formed from them, and the seats (reservations) players take. Retail MAG
/// ran Zipper's own game servers (zServer::MagGameServer, of which the
/// client carries a copy) behind the lobby, and the lobby reserved seats
/// with MagNetMessageGameReservationRequest/Response. Here the game server
/// runs in the same process, so the lobby queues through
/// <see cref="IMagGameServer"/> directly.
/// </summary>
/// <remarks>
/// A queued player is seated at once in a running game of their type with
/// room on their PMC's side (retail had late joiners: MatchmakeLateJoiner);
/// otherwise they wait until <see cref="MagMatchmaker"/> can form a new game.
/// Games nobody holds a seat in any more are dropped.
/// </remarks>
public sealed class MagBattleServer : IMagGameServer
{
    /// <summary>How long a reservation waits for the client to connect.</summary>
    public static readonly TimeSpan ReservationLifetime = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, MagReservation> _reservations = new(StringComparer.Ordinal);
    private readonly List<MagGame> _games = [];
    private readonly List<QueuedPlayer> _queue = [];
    private readonly MagMatchmakingSettings _matchmaking;
    private readonly Func<MagJoinRequest, bool> _stillWaiting;
    private readonly Func<string, bool> _hostable;
    private readonly Func<bool> _botsFill;
    private readonly Random _random;
    private uint _lastGameId;
    private long _lastTicket;

    /// <summary>The game server's clock, which clients sync to (RT time-base queries, NetTimeRequest) and spawn waves run on.</summary>
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    /// <param name="gameTypes">The game creation table of the client build served; 2.12's by default.</param>
    /// <param name="matchmaking">The operator's matchmaking settings; the game's own rules by default.</param>
    /// <param name="stillWaiting">
    /// Whether a queued player can still be answered (their lobby connection
    /// is up); players for whom it is false are dropped from the queue.
    /// Everyone by default.
    /// </param>
    /// <param name="hostable">Whether a level can be run; by default, whether its spawn points are in the server's data.</param>
    /// <param name="random">Picks maps for game types with random map selection.</param>
    /// <param name="botsFill">Whether bots will fill the seats people leave (then one PMC can play a two-PMC mode against bots); never by default.</param>
    public MagBattleServer(GameTypes? gameTypes = null, MagMatchmakingSettings? matchmaking = null, Func<MagJoinRequest, bool>? stillWaiting = null,
        Func<string, bool>? hostable = null, Random? random = null, Func<bool>? botsFill = null)
    {
        _botsFill = botsFill ?? (() => false);
        GameTypes = gameTypes ?? GameData.For(MagClientVersion.Patch212).GameTypes;
        _matchmaking = matchmaking ?? new MagMatchmakingSettings();
        _stillWaiting = stillWaiting ?? (_ => true);
        _hostable = hostable ?? (level => SpawnPoints.Count(level) > 0);
        _random = random ?? Random.Shared;
    }

    public GameTypes GameTypes { get; }

    /// <summary>Now on the game server's clock, in ms.</summary>
    public uint Now => (uint)_clock.ElapsedMilliseconds;

    public string ComponentName => MagGameComponent.ComponentName;

    public IReadOnlyList<MagGame> Games
    {
        get { lock (_games) return [.. _games]; }
    }

    /// <summary>The players waiting for a game, oldest first.</summary>
    public IReadOnlyList<QueuedPlayer> Waiting
    {
        get { lock (_games) return [.. _queue]; }
    }

    /// <summary>Players a <paramref name="rules"/> game needs to start: the operator's setting, else m_minPlayers.</summary>
    public int MinPlayers(GameTypeRules rules) => _matchmaking.MinPlayersFor(rules.Name) ?? rules.MinPlayers;

    /// <summary>
    /// Queues the player for their game types as their PMC and starts or
    /// fills whatever games the queue allows. Game types this server can't
    /// host are dropped: not in the table (Training), not two PMCs
    /// (Escalation), or none of its maps can be run (Interdiction); with none
    /// left the player is turned away at once.
    /// </summary>
    public void Queue(MagJoinRequest request, Action<MagJoinTicket?> answer)
    {
        Sweep();
        List<GameTypeRules> hostable = request.GameTypes
            .Select(GameTypes.Find)
            .OfType<GameTypeRules>()
            .Where(r => r.NumFactions <= MagGame.MaxTeams && r.Levels.Any(l => _hostable(l.Level)))
            .Distinct()
            .ToList();
        if (hostable.Count == 0)
        {
            answer(null);
            return;
        }
        // No soldier only happens in tests that skip character creation; they play as SVER.
        int faction = request.Character?.Faction ?? GameLevels.Sver;

        foreach ((string key, MagReservation old) in _reservations)
            if (old.AccountId == request.AccountId && _reservations.TryRemove(key, out _))
                old.Game.Release(old);

        List<(Action<MagJoinTicket?> Answer, MagJoinTicket Ticket)> seated;
        lock (_games)
        {
            _queue.RemoveAll(p => p.Request.AccountId == request.AccountId);
            _queue.Add(new QueuedPlayer(request, faction, ++_lastTicket, answer));
            seated = [];
            foreach (GameTypeRules rules in hostable)
                seated.AddRange(Match(rules));
            if (_queue.Any(p => p.Request.AccountId == request.AccountId))
                Log.Information("[mag/battle] {Account} waits as PMC {Faction} for {GameTypes}: {Waiting}", request.AccountName, faction,
                    string.Join(", ", hostable.Select(r => r.Name)),
                    string.Join("; ", hostable.Select(r => $"{r.Name} has {_queue.Count(p => IsFor(p, r))} waiting, needs {MinPlayers(r)}")));
        }
        foreach ((Action<MagJoinTicket?> seatedAnswer, MagJoinTicket ticket) in seated)
            seatedAnswer(ticket);
    }

    /// <inheritdoc />
    public IReadOnlyList<MagLoadout> DefaultLoadouts(MagClientVersion version, int faction)
    {
        CharacterClasses classes = GameData.For(version).CharacterClasses;
        return classes.Find(faction, classes.Mag)?.DefaultLoadouts.Select(kit => new MagLoadout { Items = [.. kit] }).ToList() ?? [];
    }

    public bool Cancel(int accountId)
    {
        lock (_games)
            return _queue.RemoveAll(p => p.Request.AccountId == accountId) > 0;
    }

    /// <summary>
    /// Seats whoever of the type's queue can be seated: late joiners into
    /// running games first, then new games while the queue can form them.
    /// Returns the answers to send, which the caller sends outside the lock.
    /// Has to be called under the games lock.
    /// </summary>
    private List<(Action<MagJoinTicket?>, MagJoinTicket)> Match(GameTypeRules rules)
    {
        List<(Action<MagJoinTicket?>, MagJoinTicket)> seated = [];
        _games.RemoveAll(g => g.PlayerCount == 0);
        _queue.RemoveAll(p => !_stillWaiting(p.Request));

        foreach (QueuedPlayer player in _queue.Where(p => IsFor(p, rules)).ToList())
        {
            (MagGame Game, int Team)? open = _games
                .Where(g => g.Rules == rules && !g.Ended)
                .Select(g => (Game: g, Team: g.TeamFor(player.Faction)))
                .Where(c => c.Team is not null)
                .OrderByDescending(c => c.Game.PeopleCount) // people want people: bots make way
                .ThenBy(c => c.Game.Id)
                .Select(c => ((MagGame, int)?)(c.Game, c.Team!.Value))
                .FirstOrDefault();
            if (open is (MagGame game, int team))
                seated.Add((player.Answer, Seat(player, game, team)));
        }

        while (MagMatchmaker.NextGame(rules, [.. _queue.Where(p => IsFor(p, rules))], MinPlayers(rules),
                   _hostable, level => _games.Count(g => g.Level == level), _random, _botsFill()) is { } plan)
        {
            MagGame game = new(++_lastGameId, rules, plan.Level, plan.AttackingFaction, plan.DefendingFaction, Now, plan.ThirdFaction);
            _games.Add(game);
            Log.Information("[mag/battle] game {Game}: {GameType} on {Level}, PMC {Attacker} ({Attackers} players) attacking {Defender} ({Defenders})",
                game.Id, rules.DisplayName, game.Level, plan.AttackingFaction, plan.Attackers.Count, plan.DefendingFaction, plan.Defenders.Count);
            foreach (QueuedPlayer third in plan.Third)
                seated.Add((third.Answer, Seat(third, game, 2)));
            foreach (QueuedPlayer attacker in plan.Attackers)
                seated.Add((attacker.Answer, Seat(attacker, game, 0)));
            foreach (QueuedPlayer defender in plan.Defenders)
                seated.Add((defender.Answer, Seat(defender, game, 1)));
        }
        return seated;
    }

    private static bool IsFor(QueuedPlayer player, GameTypeRules rules) =>
        player.Request.GameTypes.Contains(rules.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Takes the player out of the queue and holds a seat for them on <paramref name="team"/>.</summary>
    private MagJoinTicket Seat(QueuedPlayer player, MagGame game, int team)
    {
        _queue.Remove(player);
        MagJoinRequest request = player.Request;
        string accessKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        MagReservation reservation = new(accessKey, request.AccountId, request.AccountName, game.Id, (uint)request.AccountId,
            DateTime.UtcNow + ReservationLifetime, request.TransId)
        {
            Lobby = request.Lobby,
            Character = request.Character,
            Game = game,
            Team = team,
        };
        game.Hold(reservation);
        _reservations[accessKey] = reservation;
        return new MagJoinTicket(reservation.AccessKey, reservation.GameId, reservation.Piuid);
    }

    /// <summary>Takes the reservation for <paramref name="accessKey"/>, if it is still waiting.</summary>
    public MagReservation? Claim(string? accessKey)
    {
        Sweep();
        return accessKey is not null && _reservations.TryRemove(accessKey, out MagReservation? reservation) ? reservation : null;
    }

    private void Sweep()
    {
        DateTime now = DateTime.UtcNow;
        foreach ((string key, MagReservation reservation) in _reservations)
            if (reservation.Expires < now && _reservations.TryRemove(key, out _))
                reservation.Game.Release(reservation);
    }
}
