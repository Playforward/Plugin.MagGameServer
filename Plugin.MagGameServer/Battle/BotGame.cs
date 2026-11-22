using System.Net.Sockets;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>One bot: its seat in the game and the body the game server moves for it.</summary>
internal sealed class Bot(MagReservation seat, int slot)
{
    public readonly MagReservation Seat = seat;
    public readonly int Slot = slot;

    // In the brain's space: ground position, height of the feet, yaw and pitch in radians.
    public Vector2 Position, Velocity;
    public float Height, FallSpeed, Yaw, Pitch;
    public bool Sprinting;
    public int SpawnSeen = -1;
    public uint RespawnAt;

    // Controls, as the brain last set them.
    public float MoveX, MoveY, LookX, LookY;
    public uint Held;

    public int Ammo = BotGame.Magazine;
    public float ReloadTimer, FireCooldown;
    /// <summary>The gun in hand (refreshed each life) and how spread it is, 0..1; see <see cref="WeaponSpread"/>.</summary>
    public WeaponSpread Gun = WeaponSpread.Rifle;
    public float Spread;
    public bool GunKnown;

    /// <summary>The objective it is working (holding interact at), and until when not to ask again after a refusal.</summary>
    public BotObjectives.Entry? Working;
    public uint WorkRefusedUntil;

    /// <summary>On a map with a navigation mesh, the polygon of the floor it is on (0: look it up).</summary>
    public long Polygon;

    /// <summary>Coming down from a drop zone by parachute, and the floor it lands on (height, mesh polygon).</summary>
    public bool Parachuting;
    public float LandHeight;
    public long LandPolygon;

    // What the clients were last told.
    public SpawnPosition SentPosition;
    public ushort SentYaw = ushort.MaxValue;
    public byte SentPitch;
    public int SentState = -1;
    public int SentAmmo = -1;
    public bool SentReloading, SentKit;
}

/// <summary>
/// The bots of one game: a server-side body for BotBrain (its
/// docs/ATTACH-PROTOCOL.md). MAG's clients own their characters, so nothing
/// on the server moves a character or traces a shot; for a bot this does
/// both, on the level's map package, 30 times a second, and tells the
/// clients ten times a second as a player's own client would.
/// It decides nothing: where a bot goes and when it fires come from the
/// brain as stick and trigger input.
/// </summary>
internal sealed class BotGame : IDisposable
{
    public const int TickHz = 30;
    public const float Dt = 1f / TickHz;
    public const float EyeHeight = 1.6f, BodyHeight = 1.8f, HeadHeight = 1.5f, BodyRadius = 0.4f;
    public const int Magazine = 30;
    public const uint BitFire = 1, BitSprint = 2, BitReload = 4, BitInteract = 8;

    /// <summary>Running and sprinting speed: the medians of logged players (4.17 and 5.82 m/s, 2026-11-03 on).</summary>
    public const float RunSpeed = 4.2f, SprintSpeed = 5.8f;
    /// <summary>How fast a parachute comes down, m/s [guess: MAG's LALO descent is not read; about 8 s from Kennicott's 43 m].</summary>
    public const float ParachuteSpeed = 5.5f;
    /// <summary>SpawnPointCategory Forward (Insertion 0, Alternate 1, Forward 2; the drop zones are 2).</summary>
    internal const int ForwardCategory = 2;
    /// <summary>The share of respawns that take an open forward spawn, as most people do once one opens [guess].</summary>
    internal const double ForwardShare = 0.75;

    private static readonly LookSpec Look = new() { MaxTurnDegS = 220, MaxPitchDegS = 140, Deadzone = 0.1f, CurveExponent = 2 };

    private readonly MagGameComponent _host;
    private readonly MagGame _game;
    private readonly GridMap _map;
    private readonly List<Bot> _bots = [];
    private readonly Dictionary<int, Bot> _bySlot = [];
    // Seats asked of the brain and not yet taken (slot to team), and the brain's answers waiting to be seated.
    private readonly Dictionary<int, int> _asked = [];
    private readonly Queue<SeatTake> _taken = new();
    private int _nextSlot, _fillTo;
    private uint[] _shortSince = [];
    private readonly Dictionary<int, int> _spawnCursor = [];

    /// <summary>How long a team must be short of bots before more are seated (a person may be about to come).</summary>
    public const int RefillDelayMs = 10_000;
    /// <summary>Most bots asked for at once, a second apart, so a refill does not land in one burst.</summary>
    public const int RefillBatch = 4;
    // MagReservation is a record, so its hash follows its (changing) fields: look seats up by identity.
    private readonly Dictionary<MagReservation, Bot> _bySeat = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _gate = new();
    private readonly List<EventRecord> _events = [];
    private readonly Dictionary<ushort, (Vector3 Position, uint At, Vector2 Velocity)> _humanMotion = [];
    private readonly Random _random = new();
    /// <summary>The objectives the brain plays; empty in a mode not described to it (<see cref="BotObjectives"/>).</summary>
    private BotObjectives? _objectives;
    /// <summary>Starts and releases of objective steps decided in a tick, carried out after it outside the lock (a step's change can set off a blast, whose damage comes back here).</summary>
    private readonly List<(Bot Bot, BotObjectives.Entry Entry, bool Start)> _work = [];
    private TcpClient? _client;
    private FrameStream? _frames;
    private Thread? _thread;
    private volatile bool _stop;
    private uint _tick;
    /// <summary>The brain world serving this game's bots, from the Welcome (for the in-process party query).</summary>
    private int _worldId;
    /// <summary>The party roster as the brain seated it, read once at seating (<see cref="SeatPartiesTogether"/>); null without it (an external brain, or not asked yet).</summary>
    private BotBrain.Core.WorldParties? _parties;

    public BotGame(MagGameComponent host, MagGame game, GridMap map)
    {
        _host = host;
        _game = game;
        _map = map;
    }

    public MagGame Game => _game;
    public int Count => _bots.Count;
    public bool Running => _thread is { IsAlive: true };
    /// <summary>The brain world serving this game's bots (0 before the Welcome).</summary>
    internal int WorldId => _worldId;

    /// <summary>The seat a brain slot was taken under, for tests and tools; null when the slot is not seated.</summary>
    internal MagReservation? SeatOf(int slot) => _bySlot.GetValueOrDefault(slot)?.Seat;

    /// <summary>
    /// Connects to the brain, seats bots until each team has
    /// <paramref name="fillPerTeam"/> players, and starts moving them.
    /// False if the brain cannot be reached or does not know the map.
    /// </summary>
    public bool Start(string host, int port, int fillPerTeam, MagClientVersion version)
    {
        _fillTo = fillPerTeam;
        _shortSince = new uint[_game.TeamCount];
        _objectives = _host.BotObjectivesFor(_game);
        try
        {
            _client = new TcpClient { NoDelay = true };
            _client.Connect(host, port);
            _frames = new FrameStream(_client.GetStream());
            _frames.WriteJson(MessageType.Hello, Manifest(version));
            if (!_frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload) || type != MessageType.Welcome)
                throw new IOException("the brain did not answer HELLO with WELCOME");
            Welcome welcome = Json.Decode<Welcome>(payload.Span);
            _worldId = welcome.WorldId;
            if (!welcome.MapLoaded)
            {
                Log.Warning("[mag/bots] game {Game}: the brain has no map package for {Level} ({Hash}); no bots", _game.Id, _map.Id, _map.Hash());
                Dispose();
                return false;
            }

            // Ask for the seats first: the brain names each bot, and the name goes into the character the clients are shown.
            List<SeatInfo> wanted = [];
            for (int team = 0; team < _game.TeamCount; team++)
                for (int n = _game.PlayersOn(team); n < fillPerTeam; n++)
                    wanted.Add(new SeatInfo { Slot = _nextSlot++, Team = team });
            _frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = wanted });
            foreach (SeatInfo _ in wanted)
            {
                if (!_frames.Read(out type, out payload) || type != MessageType.SeatTake)
                    throw new IOException("the brain did not take a seat it was offered");
                SeatTake take = Json.Decode<SeatTake>(payload.Span);
                AddBot(take, wanted.First(w => w.Slot == take.Slot).Team);
            }
            _bots.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            // Parties (BotBrain phase 4a): the whole roster is seated, so its
            // membership is final — read it and put each party in one squad
            // before any client is shown a bot.
            SeatPartiesTogether();
            foreach (Bot bot in _bots)
            {
                _host.ShowBot(bot.Seat);
                bot.Seat.RespawnRequested = true;
            }
            _frames.WriteJson(MessageType.Objectives, _objectives.Any ? _objectives.Message() : new ObjectivesMessage());
            _frames.WriteJson(MessageType.Phase, new PhaseMessage { Phase = "live" });

            new Thread(ReadLoop) { IsBackground = true, Name = $"mag-bots-read-{_game.Id}" }.Start();
            _thread = new Thread(TickLoop) { IsBackground = true, Name = $"mag-bots-{_game.Id}" };
            _thread.Start();
            Log.Information("[mag/bots] game {Game}: {Count} bots seated on {Level} ({Names})", _game.Id, _bots.Count, _map.Id,
                string.Join(", ", _bots.Select(b => $"{b.Seat.AccountName} (team {b.Seat.Team}, character {b.Seat.CharacterIndex})")));
            return true;
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException)
        {
            Log.Warning("[mag/bots] game {Game}: no bots, the brain at {Host}:{Port} could not be used: {Error}", _game.Id, host, port, e.Message);
            Dispose();
            return false;
        }
    }

    private Manifest Manifest(MagClientVersion version) => new()
    {
        Title = "mag",
        Build = version.ToString() ?? "",
        BodyKind = "server_side",
        TickHz = TickHz,
        Truth = "full",
        LookOutput = "stick",
        ControlModes =
        {
            ["foot_shooter"] = new ControlModeSpec
            {
                Actions = ["fire", "sprint", "reload", "interact"],
                Look = Look,
                Move = new MoveSpec { WalkMS = RunSpeed, SprintMS = SprintSpeed },
            },
        },
        Teams = new TeamsSpec { Ids = [.. Enumerable.Range(0, _game.TeamCount)], Hostile = [.. HostilePairs()] },
        // One generic rifle for the brain's ballistics model: the brain adapts
        // how it fights to the persona's style, not to a per-gun spec. The
        // gun a bot actually carries — the kit its style picked at seat time
        // (MagGameComponent.SeatBot) — is looked up per life at the first
        // shot (MagGameComponent.BotGun), which supplies the real spread and
        // refire.
        Items = [new ItemSpec { Id = 1, Class = "rifle", Fire = "auto", Mag = Magazine, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 80] }],
        Objectives = _objectives?.Any == true ? ["interact", "score_race"] : ["score_race"],
        Map = new MapRef { Id = _map.Id, Hash = _map.Hash() },
    };

    private IEnumerable<int[]> HostilePairs()
    {
        for (int a = 0; a < _game.TeamCount; a++)
            for (int b = a + 1; b < _game.TeamCount; b++)
                yield return [a, b];
    }

    /// <summary>Seats a bot the brain took (its character not yet shown to anyone) and has it spawn.</summary>
    private Bot AddBot(SeatTake take, int team)
    {
        MagReservation seat = _host.SeatBot(_game, team, take.Name, take.Slot, take.AccountId);
        Bot bot = new(seat, take.Slot);
        _bots.Add(bot);
        _bySlot[bot.Slot] = bot;
        _bySeat[seat] = bot;
        ChooseSpawnPoint(bot);
        return bot;
    }

    /// <summary>
    /// Parties (BotBrain phase 4a, World.Parties.cs): the brain seats about
    /// a third of the bots in parties of 2–4, same team, and hands the body
    /// the roster in process over no wire
    /// (<see cref="MagGameComponent.BotParties"/>). Each party of two or
    /// more goes into ONE squad — the first squad of its team that has room
    /// for the whole of it (<see cref="PartySquads"/>) — and everyone else
    /// keeps the squad <see cref="MagGameComponent.SeatBot"/> gave them.
    /// Runs once, after every seat is taken and before any client is shown a
    /// bot, so the characters are created already in their final squad. The
    /// roster is read once here: seats added later (a refill) are not
    /// regrouped. With an external BrainHost there is no roster — said once
    /// per game, and everything stays as seated.
    /// </summary>
    private void SeatPartiesTogether()
    {
        BotBrain.Core.WorldParties? parties = _host.BotParties(_worldId);
        _parties = parties;
        if (parties is null)
        {
            Log.Information("[mag/bots] game {Game}: no party roster from the brain (an external BrainHost, or the world is not this process's); squads stay as seated", _game.Id);
            return;
        }
        // Parties in order of their smallest slot (bots are sorted by slot),
        // so the same roster always homes the same way.
        List<(int Party, List<MagReservation> Members)> roster = [];
        Dictionary<int, List<MagReservation>> byParty = [];
        foreach (Bot bot in _bots)
        {
            if (!parties.PartyOf.TryGetValue(bot.Slot, out int party) || party < 0)
                continue;
            if (!byParty.TryGetValue(party, out List<MagReservation>? members))
                roster.Add((party, byParty[party] = members = []));
            members.Add(bot.Seat);
        }
        Dictionary<MagReservation, ushort> homed = PartySquads(_game.Seats, roster, _host.SquadSearch, SquadObject.MemberSlots);
        foreach ((int party, List<MagReservation> members) in roster)
        {
            if (members.Count < 2)
                continue;
            if (!homed.TryGetValue(members[0], out ushort squad))
            {
                Log.Information("[mag/bots] game {Game}: party {Party} of {Count} ({Names}) fits no squad of its team with room for the whole of it; they stay as seated",
                    _game.Id, party, members.Count, string.Join(", ", members.Select(m => m.AccountName)));
                continue;
            }
            foreach (MagReservation member in members)
                member.SquadIndex = squad;
            Log.Information("[mag/bots] game {Game}: party {Party} ({Names}) shares squad {Squad}",
                _game.Id, party, string.Join(", ", members.Select(m => m.AccountName)), squad);
        }
    }

    /// <summary>
    /// Which squad each party of two or more goes to, and none for a party
    /// that fits nowhere: the first squad of the party's team (searched in
    /// <paramref name="squadsOf"/>'s order) with room for the whole of it
    /// under <paramref name="memberSlots"/>, counting only seats that stay
    /// where they were seated — every party member is being rehomed, and
    /// parties already homed count on their new squad. Parties come in order
    /// of their smallest slot, so the same roster always homes the same way.
    /// Seats are compared by identity: MagReservation is a record, and its
    /// hash follows its fields.
    /// </summary>
    internal static Dictionary<MagReservation, ushort> PartySquads(IReadOnlyList<MagReservation> seats,
        IReadOnlyList<(int Party, List<MagReservation> Members)> parties, Func<int, IEnumerable<int>> squadsOf, int memberSlots)
    {
        HashSet<MagReservation> rehoming = new(parties.SelectMany(p => p.Members), ReferenceEqualityComparer.Instance);
        Dictionary<MagReservation, ushort> homed = [];
        foreach ((int _, List<MagReservation> members) in parties)
        {
            if (members.Count < 2)
                continue;
            int team = members[0].Team;
            Dictionary<int, int> occupancy = [];
            foreach (MagReservation seat in seats)
                if (seat.Team == team && !rehoming.Contains(seat))
                    occupancy[seat.SquadIndex] = occupancy.GetValueOrDefault(seat.SquadIndex) + 1;
            foreach ((MagReservation seat, ushort squad) in homed)
                if (seat.Team == team)
                    occupancy[squad] = occupancy.GetValueOrDefault(squad) + 1;
            foreach (int squad in squadsOf(team))
            {
                if (occupancy.GetValueOrDefault(squad) + members.Count > memberSlots)
                    continue;
                foreach (MagReservation member in members)
                {
                    homed[member] = (ushort)squad;
                    occupancy[squad] = occupancy.GetValueOrDefault(squad) + 1;
                }
                break;
            }
        }
        return homed;
    }

    /// <summary>
    /// Where a bot spawns next, picked before every spawn from its team's
    /// points open now (play opens forward spawns: Sabotage's attackers get
    /// drop zones once A and B fall). Once a forward point is open most bots
    /// take it, as people do, the rest the usual ones. Each kind is spread
    /// over its points in turn, so they do not all appear on one spot. A
    /// drop zone is fine: the bot comes down by parachute (<see cref="Spawned"/>).
    /// [guess] A bot with living party members takes, of the points the
    /// usual rule already allows (the kind it picked and every per-team
    /// gate are untouched), the one nearest its party's living centroid, so
    /// party mates spawn together (<see cref="PartyCentroid"/>); without
    /// one, today's pick stands. The owner verifies the rule by playing.
    /// </summary>
    private void ChooseSpawnPoint(Bot bot)
    {
        if (PickSpawnPoint(_game.Level, bot.Seat.Team, _game.SpawnPointsActive, _random, _spawnCursor, PartyCentroid(bot)) is { } point)
            bot.Seat.SpawnPoint = point;
    }

    /// <summary>
    /// [guess] The mean position of the bot's living party members, from the
    /// ground truth the body already tracks; null when the bot plays solo
    /// (or nobody of its party is out there), which leaves today's pick.
    /// Only the roster's first seats are known: bots seated by a later
    /// refill play as solos here, the snapshot being read once at seating.
    /// Runs under <see cref="_gate"/> like every reader of the bot list.
    /// </summary>
    private Vector2? PartyCentroid(Bot bot)
    {
        if (_parties is null || !_parties.PartyOf.TryGetValue(bot.Slot, out int party) || party < 0)
            return null;
        Vector2 sum = default;
        int count = 0;
        foreach (Bot other in _bots)
        {
            MagReservation seat = other.Seat;
            if (other == bot || seat.Team != bot.Seat.Team || !seat.CharacterCreated
                || !seat.Alive || seat.Incapacitated || other.Parachuting
                || !_parties.PartyOf.TryGetValue(other.Slot, out int mate) || mate != party)
                continue;
            sum += other.Position;
            count++;
        }
        return count > 0 ? sum / count : null;
    }

    /// <summary>The pick behind <see cref="ChooseSpawnPoint"/>: <paramref name="cursor"/> counts picks per team and kind.</summary>
    internal static ushort? PickSpawnPoint(string level, int team, IReadOnlyDictionary<ushort, bool> active, Random random, Dictionary<int, int> cursor, Vector2? partyAt = null)
    {
        List<(ushort Index, SpawnPointInfo Info)> open = [.. SpawnPoints.All(level)
            .Where(p => p.Info.Team == team && (active.TryGetValue(p.Index, out bool now) ? now : p.Info.Active != false))];
        if (open.Count == 0)
            return null;
        List<ushort> forward = [.. open.Where(p => p.Info.Category == ForwardCategory).Select(p => p.Index)];
        List<ushort> usual = [.. open.Where(p => p.Info.Category != ForwardCategory).Select(p => p.Index)];
        bool ahead = forward.Count > 0 && (usual.Count == 0 || random.NextDouble() < ForwardShare);
        List<ushort> points = ahead ? forward : usual;
        int key = team * 2 + (ahead ? 1 : 0);
        int n = cursor.GetValueOrDefault(key);
        cursor[key] = n + 1;
        // [guess] Party-aware respawn: among the points the rule above already
        // allowed (the forward share and every per-team gate are untouched),
        // the one nearest the party's living centroid, so party mates spawn
        // together; a tie goes to the first point in the list, as the cursor's
        // own first turn would. The cursor still counts this pick, so the
        // solos' spread is undisturbed.
        if (partyAt is { } at)
        {
            ushort pick = points[0];
            float best = float.MaxValue;
            foreach (ushort p in points)
            {
                if (SpawnPoints.Info(level, p) is not { Position: { } position })
                    continue;
                Vector3 at3 = BotMath.ToBrain(position.ToVector());
                float d = Vector2.DistanceSquared(new Vector2(at3.X, at3.Y), at);
                if (d < best)
                {
                    best = d;
                    pick = p;
                }
            }
            return pick;
        }
        return points[n % points.Count];
    }

    /// <summary>
    /// Once a second: keeps each team at the fill level. A person arriving
    /// (even only holding a seat) takes a bot's place at once, the bot that is
    /// dead or newest first. A team left short (a person left, or a held seat
    /// lapsed) is topped up after <see cref="RefillDelayMs"/>, a few bots a
    /// second. Runs on the tick thread, the only one that changes the bot list.
    /// </summary>
    private void Rebalance()
    {
        uint now = _host.Now;
        List<Bot> arrived = [], leaving = [];
        List<SeatInfo> asking = [];
        lock (_gate)
        {
            while (_taken.TryDequeue(out SeatTake? take))
            {
                if (_asked.Remove(take.Slot, out int team))
                    arrived.Add(AddBot(take, team));
            }
            for (int team = 0; team < _game.TeamCount; team++)
            {
                int want = Math.Max(0, _fillTo - _game.PeopleOn(team));
                List<Bot> mine = [.. _bots.Where(b => b.Seat.Team == team)];
                int asked = _asked.Values.Count(t => t == team);
                if (mine.Count > want)
                {
                    _shortSince[team] = 0;
                    foreach (Bot bot in mine.OrderBy(b => b.Seat.Alive ? 1 : 0).ThenByDescending(b => b.Slot).Take(mine.Count - want))
                    {
                        _bots.Remove(bot);
                        _bySlot.Remove(bot.Slot);
                        _bySeat.Remove(bot.Seat);
                        leaving.Add(bot);
                    }
                }
                else if (mine.Count + asked < want)
                {
                    if (_shortSince[team] == 0)
                        _shortSince[team] = now | 1;
                    else if (unchecked((int)(now - _shortSince[team])) >= RefillDelayMs)
                    {
                        for (int n = Math.Min(RefillBatch, want - mine.Count - asked); n > 0; n--)
                        {
                            int slot = _nextSlot++;
                            _asked[slot] = team;
                            asking.Add(new SeatInfo { Slot = slot, Team = team });
                        }
                    }
                }
                else
                {
                    _shortSince[team] = 0;
                }
            }
        }
        foreach (Bot bot in leaving)
        {
            if (bot.Working is { } working)
                _host.BotLetGo(bot.Seat, working.Run);
            _host.RemoveBot(bot.Seat);
            _frames!.WriteJson(MessageType.SeatLeave, new SeatLeave { Slot = bot.Slot });
            Log.Information("[mag/bots] game {Game}: {Name} (team {Team}) left to make room", _game.Id, bot.Seat.AccountName, bot.Seat.Team);
        }
        foreach (Bot bot in arrived)
        {
            _host.ShowBot(bot.Seat);
            bot.Seat.RespawnRequested = true;
            Log.Information("[mag/bots] game {Game}: {Name} joined team {Team}", _game.Id, bot.Seat.AccountName, bot.Seat.Team);
        }
        if (asking.Count > 0)
            _frames!.WriteJson(MessageType.Seats, new SeatsMessage { Slots = asking });
    }

    private void ReadLoop()
    {
        ActFrame act = new();
        try
        {
            while (!_stop && _frames is { } frames && frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
            {
                if (type == MessageType.SeatTake)
                {
                    // Seated by the tick thread at its next rebalance.
                    SeatTake take = Json.Decode<SeatTake>(payload.Span);
                    lock (_gate)
                        _taken.Enqueue(take);
                    continue;
                }
                if (type != MessageType.Act)
                    continue;
                act.Decode(payload.Span);
                lock (_gate)
                {
                    for (int i = 0; i < act.Count; i++)
                    {
                        ref ActRecord r = ref act.Records[i];
                        if (!_bySlot.TryGetValue(r.Slot, out Bot? bot))
                            continue;
                        bot.MoveX = r.Axis0 / 32767f;
                        bot.MoveY = r.Axis1 / 32767f;
                        bot.LookX = r.Axis2 / 32767f;
                        bot.LookY = r.Axis3 / 32767f;
                        bot.Held = r.Held;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidDataException)
        {
        }
        _stop = true;
    }

    private void TickLoop()
    {
        ObserveFrame observe = new();
        EventBatch batch = new();
        byte[] buffer = new byte[64 * 1024];
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        long next = 0;
        try
        {
            while (!_stop)
            {
                long now = clock.ElapsedMilliseconds;
                if (now < next)
                {
                    Thread.Sleep((int)Math.Min(next - now, 1000 / TickHz));
                    continue;
                }
                // Fall behind by more than a few ticks and skip them, not chase them.
                next = Math.Max(next + 1000 / TickHz, now - 100);
                _tick++;

                lock (_gate)
                {
                    if (!_game.Ended)
                        Step();
                    Fill(observe, batch);
                }
                DoWork();
                if (batch.Count > 0)
                {
                    int length = batch.Encode(ref buffer);
                    _frames!.Write(MessageType.Event, buffer.AsSpan(0, length));
                }
                int size = observe.Encode(ref buffer);
                _frames!.Write(MessageType.Observe, buffer.AsSpan(0, size));
                if (_tick % 3 == 0 && !_game.Ended)
                    Replicate();
                if (_tick % TickHz == 0 && !_game.Ended)
                    Rebalance();
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            Log.Warning("[mag/bots] game {Game}: the link to the brain went down ({Error}); its bots stand still", _game.Id, e.Message);
        }
        catch (Exception e)
        {
            Log.Error(e, "[mag/bots] game {Game}: bots stopped", _game.Id);
        }
        _stop = true;
    }

    /// <summary>One tick of every bot's body.</summary>
    private void Step()
    {
        uint now = _host.Now;
        foreach (Bot bot in _bots)
        {
            MagReservation seat = bot.Seat;
            if (seat.SpawnCount != bot.SpawnSeen)
            {
                bot.SpawnSeen = seat.SpawnCount;
                Spawned(bot);
            }
            if (!seat.Alive || seat.Incapacitated)
                LetGo(bot);
            if (!seat.Alive)
            {
                // Dead: ask for the next wave after a moment, as a person looking at the deploy screen would.
                if (!seat.RespawnRequested)
                {
                    if (bot.RespawnAt == 0)
                        bot.RespawnAt = now + (uint)_random.Next(1500, 4000);
                    else if (unchecked((int)(now - bot.RespawnAt)) >= 0)
                    {
                        ChooseSpawnPoint(bot);
                        seat.RespawnRequested = true;
                        bot.RespawnAt = 0;
                    }
                }
                continue;
            }
            if (seat.Incapacitated)
                continue; // down: waiting to be revived or to bleed out
            Turn(bot);
            if (bot.Parachuting)
                Descend(bot); // no walking, shooting or working under a canopy
            else
            {
                Walk(bot);
                Weapon(bot);
                Interact(bot, now);
            }
            seat.Position = BotMath.ToMag(bot.Position, bot.Height);
            seat.Yaw = BotMath.MagYaw(bot.Yaw);
            seat.Pitch = BotMath.MagPitch(bot.Pitch);
        }
    }

    /// <summary>
    /// Interact held at an objective in reach: start working it (activate or
    /// deactivate, whichever the server allows). Let go, walked off, or the
    /// step over: release it, as a person's client does.
    /// </summary>
    private void Interact(Bot bot, uint now)
    {
        if (_objectives is not { Any: true })
            return;
        bool holding = (bot.Held & BitInteract) != 0;
        BotObjectives.Entry? near = holding ? _objectives.Near(BotMath.ToMag(bot.Position, bot.Height)) : null;
        if (bot.Working is { } working)
        {
            if (holding && near == working)
                return; // still at it (or done and still holding, which starts nothing)
            LetGo(bot);
        }
        if (near is null || unchecked((int)(now - bot.WorkRefusedUntil)) < 0)
            return;
        bot.Working = near;
        bot.WorkRefusedUntil = now + 1000; // a refusal is not asked again every tick
        _work.Add((bot, near, true));
    }

    private void LetGo(Bot bot)
    {
        if (bot.Working is { } working)
            _work.Add((bot, working, false));
        bot.Working = null;
    }

    /// <summary>The objective steps the tick decided, outside the lock.</summary>
    private void DoWork()
    {
        (Bot Bot, BotObjectives.Entry Entry, bool Start)[] work;
        lock (_gate)
        {
            if (_work.Count == 0)
                return;
            work = [.. _work];
            _work.Clear();
        }
        foreach ((Bot bot, BotObjectives.Entry entry, bool start) in work)
        {
            if (!start)
                _host.BotLetGo(bot.Seat, entry.Run);
            else if (!_host.BotWork(bot.Seat, entry.Run))
            {
                lock (_gate)
                {
                    if (bot.Working == entry)
                        bot.Working = null;
                }
            }
        }
    }

    /// <summary>The server respawned the bot's character: put its body there.</summary>
    private void Spawned(Bot bot)
    {
        MagReservation seat = bot.Seat;
        if (seat.Position is not { } position)
            return;
        Vector3 at = BotMath.ToBrain(position);
        Vector2 ground = new(at.X, at.Y);
        bot.Polygon = 0;
        bot.Parachuting = false;
        if (SpawnPoints.Info(_game.Level, seat.SpawnPoint) is { IsParachuteDrop: true } && LandingUnder(_map, at, out float land, out long landPolygon) && at.Z > land + 2f)
        {
            // A drop zone: the server put it in the air over the point; it comes down from there.
            bot.Parachuting = true;
            bot.LandHeight = land;
            bot.LandPolygon = landPolygon;
        }
        else if (_map.Nav is { } nav && nav.Snap(at, 4f, out Vector3 floor))
        {
            // On the mesh: the spawn's own floor (a platform, an upper storey), a little apart from others.
            Vector3 spot = floor;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                Vector3 candidate = floor + new Vector3((float)(_random.NextDouble() * 3 - 1.5), (float)(_random.NextDouble() * 3 - 1.5), 0);
                if (nav.Standable(candidate) && nav.Snap(candidate, 0.3f, out Vector3 on))
                {
                    spot = on;
                    break;
                }
            }
            ground = new Vector2(spot.X, spot.Y);
            at.Z = spot.Z;
        }
        else
        {
            // A little apart, so two bots given the same point do not stand in each other.
            for (int attempt = 0; attempt < 8; attempt++)
            {
                Vector2 candidate = ground + new Vector2((float)(_random.NextDouble() * 3 - 1.5), (float)(_random.NextDouble() * 3 - 1.5));
                if (!_map.IsBlocked(candidate))
                {
                    ground = candidate;
                    break;
                }
            }
            if (_map.IsBlocked(ground) && _map.NearestFree(ground, out int cx, out int cy))
                ground = _map.CellCenter(cx, cy);
            at.Z = _map.GroundAt(ground);
        }
        bot.Position = ground;
        bot.Height = at.Z;
        bot.Velocity = default;
        bot.FallSpeed = 0;
        bot.Yaw = BotMath.BrainYaw(seat.Yaw ?? 0);
        bot.Pitch = 0;
        bot.Ammo = Magazine;
        bot.ReloadTimer = bot.FireCooldown = 0;
        bot.GunKnown = false; // looked up at the first shot, once the loadout is surely in place
        bot.Spread = 0;
        bot.MoveX = bot.MoveY = bot.LookX = bot.LookY = 0;
        bot.Held = 0;
        bot.SentState = -1;
        bot.SentAmmo = -1;
        bot.SentKit = false;
    }

    private static void Turn(Bot bot)
    {
        // Stick right turns right, which in the brain's space is yaw falling.
        bot.Yaw = BotMath.Wrap(bot.Yaw - BotMath.StickCurve(bot.LookX, Look.Deadzone, Look.CurveExponent) * Look.MaxTurnDegS * MathF.PI / 180f * Dt);
        bot.Pitch = Math.Clamp(bot.Pitch + BotMath.StickCurve(bot.LookY, Look.Deadzone, Look.CurveExponent) * Look.MaxPitchDegS * MathF.PI / 180f * Dt, -1.3f, 1.3f);
    }

    private void Walk(Bot bot)
    {
        Vector2 forward = new(MathF.Cos(bot.Yaw), MathF.Sin(bot.Yaw));
        Vector2 right = new(forward.Y, -forward.X);
        Vector2 stick = new(bot.MoveX, bot.MoveY);
        float magnitude = MathF.Min(1f, stick.Length());
        Vector2 wanted = default;
        bot.Sprinting = false;
        if (magnitude >= 0.15f)
        {
            bot.Sprinting = (bot.Held & BitSprint) != 0 && bot.MoveY > 0.7f && magnitude > 0.8f && bot.ReloadTimer <= 0 && (bot.Held & BitFire) == 0;
            wanted = (right * stick.X + forward * stick.Y) / stick.Length() * magnitude * (bot.Sprinting ? SprintSpeed : RunSpeed);
        }
        Vector2 change = wanted - bot.Velocity;
        float limit = 40f * Dt;
        if (change.Length() > limit)
            change *= limit / change.Length();
        bot.Velocity += change;

        Vector2 target = bot.Position + bot.Velocity * Dt;
        if (_map.Nav is { } nav)
        {
            WalkOnMesh(bot, nav, target);
            return;
        }
        Vector2 next = _map.Move(bot.Position, target);
        if (next.X != target.X)
            bot.Velocity.X = 0;
        if (next.Y != target.Y)
            bot.Velocity.Y = 0;
        bot.Position = next;

        // Feet follow the ground; off a ledge they fall to it.
        float floor = _map.GroundAt(next);
        if (floor < bot.Height - 0.05f)
        {
            bot.FallSpeed += 9.81f * Dt;
            bot.Height = MathF.Max(floor, bot.Height - bot.FallSpeed * Dt);
        }
        else
        {
            bot.Height = floor;
            bot.FallSpeed = 0;
        }
    }

    /// <summary>
    /// A step on the navigation mesh (M11): along the floor the bot is on,
    /// stairs and upper storeys included, stopped by walls and edges. At an
    /// edge with a drop link the way it is going, it steps off and falls to
    /// the floor below over the next few ticks, as anyone would.
    /// </summary>
    internal static void WalkOnMesh(Bot bot, BotBrain.Maps.NavMap nav, Vector2 target)
    {
        float floor;
        if (bot.FallSpeed > 0 || bot.Height > FloorUnder(bot, nav) + 0.05f)
        {
            // In the air: carry on across and down.
            Vector3 across = nav.Move(new Vector3(bot.Position, bot.Height), new Vector3(target, bot.Height), ref bot.Polygon);
            bot.Position = new Vector2(across.X, across.Y);
            floor = across.Z;
        }
        else
        {
            Vector3 moved = nav.Move(new Vector3(bot.Position, bot.Height), new Vector3(target, bot.Height), ref bot.Polygon);
            Vector2 flat = new(moved.X, moved.Y);
            floor = moved.Z;
            if (Vector2.DistanceSquared(flat, target) > 1e-4f)
            {
                // Off a drop only when really stopped at the edge (not sliding along it).
                bool stopped = Vector2.Distance(flat, bot.Position) < 0.5f * Vector2.Distance(target, bot.Position);
                if (stopped && bot.Velocity.LengthSquared() > 0.25f && nav.DropAt(moved, bot.Velocity, out Vector3 landing))
                {
                    // Off the edge: from here the body is over the floor below.
                    flat = new Vector2(landing.X, landing.Y);
                    nav.Floor(landing, out bot.Polygon, out _, across: 0.5f, below: 1f, above: 1f);
                    floor = landing.Z;
                }
                else
                    bot.Velocity = (flat - bot.Position) / Dt; // against a wall: what is left of the step
            }
            bot.Position = flat;
        }
        if (floor < bot.Height - 0.05f)
        {
            bot.FallSpeed += 9.81f * Dt;
            bot.Height = MathF.Max(floor, bot.Height - bot.FallSpeed * Dt);
        }
        else
        {
            bot.Height = floor;
            bot.FallSpeed = 0;
        }
    }

    private static float FloorUnder(Bot bot, BotBrain.Maps.NavMap nav) =>
        bot.Polygon != 0 && nav.Mesh.GetTileAndPolyByRef(bot.Polygon, out var tile, out var poly).Succeeded()
            && nav.Mesh.GetPolyHeight(tile, poly, BotBrain.Maps.NavMap.ToRecast(new Vector3(bot.Position, bot.Height)), out float h)
            ? h : bot.Height;

    /// <summary>The floor straight under a point in the air: the level's collision, then the mesh's floor there (or the grid's ground).</summary>
    internal static bool LandingUnder(GridMap map, Vector3 at, out float height, out long polygon)
    {
        polygon = 0;
        height = 0;
        if (map.Mesh is { } mesh)
        {
            float down = mesh.Raycast(at, -Vector3.UnitZ, 400f);
            if (down >= 400f)
                return false;
            Vector3 hit = at - new Vector3(0, 0, down);
            height = hit.Z;
            if (map.Nav is { } nav && nav.Floor(hit, out long p, out Vector3 floor, across: 1.5f, below: 1.5f, above: 1f))
            {
                polygon = p;
                height = floor.Z;
            }
            return true;
        }
        height = map.GroundAt(new Vector2(at.X, at.Y));
        return true;
    }

    /// <summary>Under the canopy: straight down at <see cref="ParachuteSpeed"/>, then on its feet.</summary>
    internal static void Descend(Bot bot)
    {
        bot.Velocity = default;
        bot.Height -= ParachuteSpeed * Dt;
        if (bot.Height > bot.LandHeight)
            return;
        bot.Height = bot.LandHeight;
        bot.Polygon = bot.LandPolygon;
        bot.FallSpeed = 0;
        bot.Parachuting = false;
    }

    private void Weapon(Bot bot)
    {
        bot.FireCooldown -= Dt;
        bot.Spread = bot.Gun.Settle(bot.Spread, bot.Velocity.Length() / RunSpeed, Dt);
        if (bot.ReloadTimer > 0)
        {
            bot.ReloadTimer -= Dt;
            if (bot.ReloadTimer <= 0)
                bot.Ammo = Magazine;
            return;
        }
        if ((bot.Held & BitReload) != 0 && bot.Ammo < Magazine)
        {
            bot.ReloadTimer = 2.4f;
            return;
        }
        if ((bot.Held & BitFire) != 0 && bot.FireCooldown <= 0 && bot.Ammo > 0 && !bot.Sprinting)
            Fire(bot);
    }

    /// <summary>
    /// One shot: a ray from the bot's eye along its aim, scattered within
    /// the gun's cone (<see cref="WeaponSpread"/>), stopped by the level's collision. The first player in its way
    /// is hit; the game server's own damage rules do the rest.
    /// </summary>
    private void Fire(Bot bot)
    {
        if (!bot.GunKnown)
        {
            bot.Gun = _host.BotGun(bot.Seat);
            bot.GunKnown = true;
        }
        bot.Ammo--;
        bot.FireCooldown = bot.Gun.RefireTime;
        // Anywhere in the gun's cone, which widens with each shot and while moving.
        Vector2 off = bot.Gun.Scatter(bot.Spread, (float)_random.NextDouble(), (float)_random.NextDouble());
        bot.Spread = bot.Gun.Fired(bot.Spread);
        float yaw = bot.Yaw + off.X, pitch = bot.Pitch + off.Y;
        Vector3 aim = new(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch));
        Vector3 eye = new(bot.Position, bot.Height + EyeHeight);
        float reach = _map.Mesh?.Raycast(eye, aim, 200f) ?? 200f;

        MagReservation? hit = null;
        foreach (MagReservation other in _game.Seats)
        {
            if (ReferenceEquals(other, bot.Seat) || !other.Alive || !other.CharacterCreated || other.Team == bot.Seat.Team || other.Position is not { } position)
                continue;
            Vector3 feet = BotMath.ToBrain(position);
            if (_humanMotion.TryGetValue(other.CharacterIndex, out var motion) && !other.IsBot)
            {
                // A person's position is as old as their last update: carry it forward as their client would have.
                float age = Math.Min(0.25f, unchecked((int)(_host.Now - motion.At)) / 1000f);
                feet += new Vector3(motion.Velocity * age, 0);
            }
            // The body as an upright cylinder: where the ray passes its axis, and at what height.
            Vector2 d = new(feet.X - eye.X, feet.Y - eye.Y), flat = new(aim.X, aim.Y);
            float flatLength = flat.Length();
            if (flatLength < 1e-4f)
                continue;
            float along = Vector2.Dot(d, flat / flatLength);
            if (along <= 0 || d.LengthSquared() - along * along > BodyRadius * BodyRadius)
                continue;
            float distance = along / flatLength;
            float height = eye.Z + aim.Z * distance - feet.Z;
            if (distance >= reach || height < 0 || height > BodyHeight)
                continue;
            reach = distance;
            hit = other;
        }
        _events.Add(new EventRecord { Kind = EventKind.Shot, A = EntityId(bot.Seat), X = bot.Position.X, Y = bot.Position.Y, Z = eye.Z });
        if (hit is not null)
            _host.BotShot(bot.Seat, hit);
        // Recoil: the muzzle climbs and wanders, and the bot has to pull it back like anyone.
        bot.Pitch += 0.006f;
        bot.Yaw += Gaussian() * 0.003f;
    }

    private float Gaussian()
    {
        double u = Math.Max(_random.NextDouble(), 1e-9), v = _random.NextDouble();
        return (float)(Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * v));
    }

    private static uint EntityId(MagReservation seat) => seat.CharacterIndex + 1u;

    /// <summary>Ground truth for the brain: every character in the game, the bots' own state, and where the people are looking from.</summary>
    private void Fill(ObserveFrame frame, EventBatch batch)
    {
        uint now = _host.Now;
        IReadOnlyList<MagReservation> seats = _game.Seats;
        if (frame.Entities.Length < seats.Count)
            frame.Entities = new EntityRecord[seats.Count * 2];
        if (frame.Agents.Length < _bots.Count)
            frame.Agents = new AgentRecord[_bots.Count];
        if (frame.Observers.Length < seats.Count)
            frame.Observers = new ObserverRecord[seats.Count * 2];
        frame.Tick = _tick;
        frame.TimeMs = now;
        frame.EntityCount = frame.AgentCount = frame.ObserverCount = 0;

        foreach (MagReservation seat in seats)
        {
            if (!seat.CharacterCreated)
                continue;
            bool alive = seat.Alive && !seat.Incapacitated;
            EntityFlags flags = alive ? EntityFlags.Alive : EntityFlags.None;
            if (seat.Incapacitated)
                flags |= EntityFlags.Downed;
            EntityRecord record = new() { Id = EntityId(seat), Kind = EntityKind.Player, Team = (byte)seat.Team, HeldItem = 1 };
            if (_bySeat.TryGetValue(seat, out Bot? bot))
            {
                record.X = bot.Position.X;
                record.Y = bot.Position.Y;
                record.Z = bot.Height;
                record.Vx = bot.Velocity.X;
                record.Vy = bot.Velocity.Y;
                record.Yaw = bot.Yaw;
                record.Pitch = bot.Pitch;
                if (bot.Sprinting)
                    flags |= EntityFlags.Sprinting;
                frame.Agents[frame.AgentCount++] = new AgentRecord
                {
                    Slot = (ushort)bot.Slot,
                    Entity = record.Id,
                    ControlMode = ControlMode.FootShooter,
                    AmmoInMag = (ushort)bot.Ammo,
                    AmmoReserve = 999,
                };
            }
            else
            {
                flags |= EntityFlags.Human;
                if (seat.Position is not { } position)
                    continue; // not spawned yet: nowhere to be
                Vector3 at = BotMath.ToBrain(position);
                Vector2 velocity = HumanVelocity(seat.CharacterIndex, at, now);
                record.X = at.X;
                record.Y = at.Y;
                record.Z = at.Z;
                record.Vx = velocity.X;
                record.Vy = velocity.Y;
                record.Yaw = BotMath.BrainYaw(seat.Yaw ?? 0);
                record.Pitch = BotMath.BrainPitch(seat.Pitch ?? 128);
                frame.Observers[frame.ObserverCount++] = new ObserverRecord
                {
                    Entity = record.Id,
                    X = at.X,
                    Y = at.Y,
                    Z = at.Z + EyeHeight,
                    Yaw = record.Yaw,
                    Pitch = record.Pitch,
                    Fov = 1.4f,
                };
            }
            record.Flags = flags;
            record.Health = (byte)Math.Clamp(seat.MaxHealth > 0 ? seat.Health / seat.MaxHealth * 254 : 0, 0, 254);
            frame.Entities[frame.EntityCount++] = record;
        }

        _objectives?.Poll(now, _events);
        batch.Tick = _tick;
        batch.Count = 0;
        foreach (EventRecord e in _events)
            batch.Add(e);
        _events.Clear();
    }

    /// <summary>A person's speed, from how far their reported position moved between updates; none once the updates stop.</summary>
    private Vector2 HumanVelocity(ushort character, Vector3 at, uint now)
    {
        if (!_humanMotion.TryGetValue(character, out var last))
        {
            _humanMotion[character] = (at, now, default);
            return default;
        }
        if (at != last.Position)
        {
            float dt = unchecked((int)(now - last.At)) / 1000f;
            Vector2 velocity = dt is > 0.02f and < 0.6f ? new Vector2(at.X - last.Position.X, at.Y - last.Position.Y) / dt : default;
            if (velocity.Length() > 12f)
                velocity = default; // a respawn or a correction, not movement
            _humanMotion[character] = (at, now, velocity);
            return velocity;
        }
        return unchecked((int)(now - last.At)) > 300 ? default : last.Velocity;
    }

    /// <summary>
    /// Tells the clients where the bots are: for each bot, the fields of its
    /// character that changed, as its own client would send them (state,
    /// position, pitch, yaw).
    /// </summary>
    private void Replicate()
    {
        List<(ushort Character, Dictionary<int, Action<FieldWriter>> Fields)> changes = [];
        CharacterFields layout = _host.BotFieldLayout;
        int basic = _host.BotStateBasic, sprint = _host.BotStateSprint, parachuting = _host.BotStateParachuting;
        lock (_gate)
        {
            foreach (Bot bot in _bots)
            {
                MagReservation seat = bot.Seat;
                if (!seat.Alive || seat.Incapacitated || seat.Position is not { } position)
                    continue;
                Dictionary<int, Action<FieldWriter>> fields = [];
                int state = bot.Parachuting ? parachuting : bot.Sprinting ? sprint : basic;
                if (state != bot.SentState)
                {
                    bot.SentState = state;
                    NetCharacterState value = NetCharacterState.Of(state);
                    fields[layout.State] = f => f.Value(value.Write);
                }
                SpawnPosition at = new(position.X, position.Y, position.Z);
                if (MathF.Abs(at.X - bot.SentPosition.X) > 0.03f || MathF.Abs(at.Y - bot.SentPosition.Y) > 0.03f || MathF.Abs(at.Z - bot.SentPosition.Z) > 0.03f)
                {
                    bot.SentPosition = at;
                    fields[layout.Position] = f => f.Value(at.Write);
                }
                byte pitch = seat.Pitch ?? 128;
                if (pitch != bot.SentPitch)
                {
                    bot.SentPitch = pitch;
                    fields[layout.Pitch] = f => f.U8(pitch);
                }
                ushort yaw = seat.Yaw ?? 0;
                if (yaw != bot.SentYaw)
                {
                    bot.SentYaw = yaw;
                    fields[layout.Yaw] = f => f.Value(w => w.WriteBits(yaw, CharacterSpawn.YawBits));
                }
                if (_host.BotShowWeapons)
                    Weapon(bot, layout, fields);
                if (fields.Count > 0)
                    changes.Add((seat.CharacterIndex, fields));
            }
        }
        if (changes.Count > 0)
            _host.ReplicateBots(_game, changes);
    }

    /// <summary>
    /// The weapon in the bot's hands, as a client reports its own: the two
    /// NetInventoryItem fields and the flag after them. Read from players'
    /// updates in the logs: after each spawn a client sends the first as
    /// (inventory id, item 0, pool 0, rounds in the magazine, not reloading)
    /// and the second as (inventory id, item 4, pool 0, 1, false), where the
    /// inventory id is the one the respawn gave (<see cref="MagReservation.InventoryRevision"/>);
    /// the rounds then count down as it fires, and the last bool is set
    /// while it reloads. The others' clients show the shots from that.
    /// The flag after the two (true: the first item is in hand) is sent once.
    /// </summary>
    private static void Weapon(Bot bot, CharacterFields layout, Dictionary<int, Action<FieldWriter>> fields)
    {
        if (layout.Items is not [int first, int second, ..] || bot.Seat.Carried is not { Items.Length: > 0 } carried || carried.Items[0] == MagLoadout.Empty)
            return;
        byte inventory = bot.Seat.InventoryRevision;
        bool reloading = bot.ReloadTimer > 0;
        if (bot.Ammo != bot.SentAmmo || reloading != bot.SentReloading)
        {
            bot.SentAmmo = bot.Ammo;
            bot.SentReloading = reloading;
            NetInventoryItem gun = new(inventory, 0, 0, (byte)bot.Ammo, reloading);
            fields[first] = f => f.Value(gun.Write);
        }
        if (!bot.SentKit)
        {
            bot.SentKit = true;
            if (carried.Items.Length > 4 && carried.Items[4] != MagLoadout.Empty)
            {
                NetInventoryItem gear = new(inventory, 4, 0, 1, false);
                fields[second] = f => f.Value(gear.Write);
            }
            if (second + 1 < layout.Count && layout.TypeOf(second + 1) == "bool")
                fields[second + 1] = f => f.Bool(true);
        }
    }

    /// <summary>Someone was hurt (the game server's damage, whoever dealt it): bots feel it and hear about deaths.</summary>
    public void OnHurt(MagReservation victim, MagReservation? attacker, float damage)
    {
        Vector3 toward = default;
        if (attacker?.Position is { } from && victim.Position is { } at)
        {
            Vector3 d = BotMath.ToBrain(from) - BotMath.ToBrain(at);
            d.Z = 0;
            if (d.LengthSquared() > 1e-6f)
                toward = Vector3.Normalize(d);
        }
        lock (_gate)
            _events.Add(new EventRecord
            {
                Kind = EventKind.Damage,
                A = EntityId(victim),
                B = attacker is null ? 0 : EntityId(attacker),
                X = toward.X,
                Y = toward.Y,
                Value = damage,
            });
    }

    /// <summary>A person's shot landed: the only time the server hears their gun, so the only time the bots do.</summary>
    public void OnHumanShot(MagReservation shooter)
    {
        if (shooter.Position is not { } position)
            return;
        Vector3 at = BotMath.ToBrain(position);
        lock (_gate)
            _events.Add(new EventRecord { Kind = EventKind.Shot, A = EntityId(shooter), X = at.X, Y = at.Y, Z = at.Z + EyeHeight });
    }

    public void Dispose()
    {
        _stop = true;
        try
        {
            _frames?.Write(MessageType.Bye, []);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
        _client?.Dispose();
        _thread?.Join(500);
        foreach (Bot bot in _bots)
            _host.RemoveBot(bot.Seat);
        _bots.Clear();
        _bySeat.Clear();
    }
}
