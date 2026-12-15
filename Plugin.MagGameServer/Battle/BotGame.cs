using System.Net.Sockets;
using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Maps;
using BotBrain.Protocol;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// The bots of one game: a server-side body for BotBrain using <see cref="AttachClient"/>,
/// <see cref="FootBodyMotor"/>, and <see cref="VelocityEstimator"/>.
/// It decides nothing: where a bot goes and when it fires come from the
/// brain as stick and trigger input.
/// </summary>
internal sealed partial class BotGame : IDisposable
{
    public const int TickHz = 30;
    public const float Dt = 1f / TickHz;
    public const int StaleControlMs = 250;
    public const float EyeHeight = 1.6f, BodyHeight = 1.8f, HeadHeight = 1.5f, BodyRadius = 0.4f;
    public const int Magazine = 30;
    public const uint BitFire = 1, BitSprint = 2, BitReload = 4, BitInteract = 8, BitUseItem = 16, BitGiveUp = 32;

    public const int ForwardCategory = 2;
    internal const double ForwardShare = 0.85;
    public const int RefillDelayMs = 10_000;
    public const int RefillBatch = 4;

    private readonly MagGameComponent _host;
    private readonly MagGame _game;
    private readonly GridMap _map;
    private readonly List<Bot> _bots = [];
    private readonly Dictionary<int, Bot> _bySlot = [];
    private readonly Dictionary<int, int> _asked = [];
    private readonly Queue<SeatTake> _taken = new();
    private int _nextSlot, _fillTo;
    private uint[] _shortSince = [];
    private readonly Dictionary<int, int> _spawnCursor = [];
    private readonly Dictionary<MagReservation, Bot> _bySeat = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _gate = new();
    private readonly List<EventRecord> _events = [];
    private readonly Random _random = new();
    private BotObjectives? _objectives;
    private readonly List<(Bot Bot, BotObjectives.Entry Entry, bool Start)> _work = [];
    private readonly List<(Bot Bot, CommandRecord Command)> _uses = [];
    private readonly List<ChoiceMessage> _choices = [];
    private readonly List<(Bot Bot, ObjectiveRun Run)> _repairUses = [];
    private readonly List<(Bot Bot, VehicleRun Vehicle)> _vehicleRepairs = [];
    private readonly List<(Bot Bot, byte Slot, Vector3 Hand, Vector3 Along)> _launches = [];
    private readonly List<(Bot Bot, CommandRecord Command)> _seatAsks = [];
    private BotTurret.Catalog _guns = new();
    private WeaponSpreadTable? _spreads;
    private readonly HashSet<ushort> _riding = [];
    private readonly HashSet<ushort> _atGuns = [];
    private readonly Dictionary<ushort, (uint Vehicle, byte Seat)> _seatsSeen = [];
    private readonly List<(TurretRun Run, Dictionary<int, Action<FieldWriter>> Values)> _aims = [];
    private readonly List<PhaseMessage> _phases = [];
    private readonly List<Bot> _giveUps = [];
    private GameData? _data;
    private Dictionary<int, ItemSpec> _gearSpecs = [];
    private AttachClient? _attach;
    private Thread? _thread;
    private volatile bool _stop;
    private int _disposed;
    private uint _tick;
    private int _worldId;
    private readonly Dictionary<int, int> _partyOf = [];
    private readonly Queue<(int Slot, string? Reason)> _brainLeaves = new();
    private readonly Dictionary<uint, (string Name, string AccountId, int Team)> _humansSent = [];
    private readonly List<PlayerInfo> _pendingPlayers = [];
    /// <summary>The brain's loadout answers (spec 5.4), applied on the tick thread.</summary>
    private readonly Queue<LoadoutUpdateMessage> _loadoutUpdates = new();

    public BotGame(MagGameComponent host, MagGame game, GridMap map)
    {
        _host = host;
        _game = game;
        _map = map;
    }

    public MagGame Game => _game;
    public int Count => _bots.Count;
    public bool Running => _thread is { IsAlive: true };
    internal int WorldId => _worldId;

    internal MagReservation? SeatOf(int slot) => _bySlot.GetValueOrDefault(slot)?.Seat;

    internal int? PartyOf(int slot)
    {
        lock (_gate)
            return _partyOf.TryGetValue(slot, out int p) ? p : null;
    }

    internal IReadOnlyList<MagGameComponent.BotReservationParty> PartiesSnapshot()
    {
        lock (_gate)
        {
            List<MagGameComponent.BotReservationParty> list = [];
            foreach ((int slot, int party) in _partyOf)
                if (_bySlot.TryGetValue(slot, out Bot? bot))
                    list.Add(new MagGameComponent.BotReservationParty(slot, party, bot.Seat));
            return list;
        }
    }

    internal Bot RegisterBotForTest(MagReservation seat, int slot)
    {
        Bot bot = new(seat, slot);
        _bots.Add(bot);
        _bySlot[slot] = bot;
        _bySeat[seat] = bot;
        return bot;
    }

    internal void EnqueueUseForTest(Bot bot, CommandRecord command)
    {
        lock (_gate)
            _uses.Add((bot, command));
    }

    internal void PrepareForTest(int fillPerTeam = 0)
    {
        _fillTo = fillPerTeam;
        _shortSince = new uint[_game.TeamCount];
        _data = _host.Data;
        _spreads = WeaponSpreadTable.For(_data.Version);
        _guns = BotTurret.Catalog.For(_host.BotVehicles(_game), _spreads.Find, _data);
        _gearSpecs = BotGear.Manifest(_data, Magazine).ToDictionary(s => s.Id);
    }

    internal void EnqueueBrainLeaveForTest(int slot, string? reason = null)
    {
        lock (_gate)
            _brainLeaves.Enqueue((slot, reason));
    }

    public bool Start(string host, int port, int fillPerTeam, MagClientVersion version)
    {
        _fillTo = fillPerTeam;
        _shortSince = new uint[_game.TeamCount];
        _data = GameData.For(version);
        _objectives = _host.BotObjectivesFor(_game);
        _trapped = TrappedPoints(_game.Level, _map, SpawnExits());
        _spreads = WeaponSpreadTable.For(version);
        _guns = BotTurret.Catalog.For(_host.BotVehicles(_game), _spreads.Find, _data);
        SnapshotVehicles();

        AttachClient attach = new() { StaleControlMs = StaleControlMs };
        attach.SeatTaken += take => { lock (_gate) _taken.Enqueue(take); };
        attach.SeatLeft += leave => { lock (_gate) _brainLeaves.Enqueue((leave.Slot, leave.Reason)); };
        attach.ChoiceReplied += OnChoiceReply;
        attach.ActReceived += OnActReceived;
        attach.LoadoutUpdateReceived += update => { lock (_gate) _loadoutUpdates.Enqueue(update); };
        attach.Disconnected += _ => _stop = true;
        _attach = attach;

        try
        {
            Welcome welcome = attach.Connect(host, port, WithGuns(Manifest(version)));
            _worldId = welcome.WorldId;
            if (!welcome.MapLoaded)
            {
                Log.Warning("[mag/bots] game {Game}: the brain has no map package for {Level} ({Hash}); no bots", _game.Id, _map.Id, _map.Hash());
                Dispose();
                return false;
            }

            List<SeatInfo> wanted = [];
            lock (_gate)
            {
                for (int team = 0; team < _game.TeamCount; team++)
                    for (int n = _game.PlayersOn(team); n < fillPerTeam; n++)
                    {
                        int slot = _nextSlot++;
                        _asked[slot] = team;
                        wanted.Add(new SeatInfo { Slot = slot, Team = team });
                    }
            }
            attach.SendObjectives(_objectives.Any ? _objectives.Message() : new ObjectivesMessage());
            if (wanted.Count > 0)
                attach.SendSeats(new SeatsMessage { Slots = wanted });
            attach.SendPhase(new PhaseMessage { Phase = "live" });

            _thread = new Thread(TickLoop) { IsBackground = true, Name = $"mag-bots-{_game.Id}" };
            _thread.Start();
            Log.Information("[mag/bots] game {Game}: attached to brain world {World} on {Level} ({Asked} initial seats requested)",
                _game.Id, _worldId, _map.Id, wanted.Count);
            return true;
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException)
        {
            Log.Warning("[mag/bots] game {Game}: no bots, the brain at {Host}:{Port} could not be used: {Error}", _game.Id, host, port, e.Message);
            Dispose();
            return false;
        }
    }

    private void OnChoiceReply(ChoiceReply reply)
    {
        lock (_gate)
        {
            if (reply.Kind == "loadout" && _bySlot.TryGetValue(reply.Slot, out Bot? chooser)
                && reply.Option >= 0 && reply.Option < chooser.OfferedLoadouts.Length)
                chooser.Seat.SelectedLoadout = (byte)chooser.OfferedLoadouts[reply.Option];
            else if (reply.Kind == "spawn_point" && _bySlot.TryGetValue(reply.Slot, out Bot? spawner)
                && reply.Option >= 0 && reply.Option < spawner.OfferedSpawns.Length)
                spawner.SpawnPick = reply.Option; // used at the respawn (BotSupply.cs)
        }
    }

    private void OnActReceived(ActFrame act)
    {
        uint now = _host.Now;
        lock (_gate)
        {
            for (int i = 0; i < act.CommandCount; i++)
                if (_bySlot.TryGetValue(act.Commands[i].Slot, out Bot? user))
                    switch (act.Commands[i].Kind)
                    {
                        case CommandKind.Seat:
                            _seatAsks.Add((user, act.Commands[i]));
                            break;
                        case CommandKind.Ability:
                            _leadUses.Add((user, act.Commands[i]));
                            break;
                        case CommandKind.UseItem:
                            _uses.Add((user, act.Commands[i]));
                            break;
                    }
            for (int i = 0; i < act.Count; i++)
                ApplyControl(in act.Records[i], now);
        }
    }

    internal Manifest Manifest(MagClientVersion version) => new()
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
                // Bits 6-11 are the extra verbs (BotStance.cs), in the order of its Bit constants.
                Actions = ["fire", "sprint", "reload", "interact", "use_item", "give_up", "aim", "crouch", "prone", "jump", "melee", "swap_weapon"],
                Look = Look,
                Move = new MoveSpec { WalkMS = RunSpeed, SprintMS = SprintSpeed, CrouchMS = CrouchSpeed },
            },
        },
        Teams = new TeamsSpec { Ids = [.. Enumerable.Range(0, _game.TeamCount)], Hostile = [.. HostilePairs()] },
        Items = [.. ManifestItems(), .. _guns.Items],
        Vehicles = _guns.Vehicles,
        Abilities = LeaderAbilities(),
        StrikeSharedCooldownS = MagGameComponent.StrikeSharedCooldownS,
        Objectives = _objectives?.Any == true ? ["interact", "carry", "score_race"] : ["score_race"],
        Capabilities = ["brain_seat_leave", "staggered_joins"],
        Map = new MapRef { Id = _map.Id, Hash = _map.Hash() },
        // Custom loadouts, the Supply Depot and skills (BotLoadoutCatalog): the bots build their own kits.
        LoadoutRules = _host.BotLoadoutRules(_game),
    };

    private Manifest WithGuns(Manifest manifest)
    {
        if (_guns.Vehicles.Count == 0)
            return manifest;
        manifest.ControlModes["turret"] = new ControlModeSpec { Actions = ["fire"], Look = BotTurret.Look };
        manifest.ControlModes["ride"] = new ControlModeSpec { Look = Look };
        if (_guns.Vehicles.Any(v => v.Drive is not null))
            manifest.ControlModes["drive"] = new ControlModeSpec { Look = Look };
        return manifest;
    }

    private IEnumerable<int[]> HostilePairs()
    {
        for (int a = 0; a < _game.TeamCount; a++)
            for (int b = a + 1; b < _game.TeamCount; b++)
                yield return [a, b];
    }

    private Bot AddBot(SeatTake take, int team)
    {
        if (take.PartyId is { } party && party >= 0)
            _partyOf[take.Slot] = party;
        MagReservation seat = _host.SeatBot(_game, team, take.Name, take.Slot, take.AccountId, take);
        Bot bot = new(seat, take.Slot);
        NoteStanding(seat, take);
        _bots.Add(bot);
        _bySlot[bot.Slot] = bot;
        _bySeat[seat] = bot;
        ChooseSpawnPoint(bot);
        return bot;
    }

    private void SeatPartiesTogether()
    {
        List<(int Party, List<MagReservation> Members)> roster = [];
        Dictionary<int, List<MagReservation>> byParty = [];
        foreach (Bot bot in _bots)
        {
            if (!_partyOf.TryGetValue(bot.Slot, out int party) || party < 0)
                continue;
            if (!byParty.TryGetValue(party, out List<MagReservation>? members))
                roster.Add((party, byParty[party] = members = []));
            members.Add(bot.Seat);
        }
        Dictionary<MagReservation, ushort> homed = PartySquads(_game.Seats, roster, team => _host.SquadSearch(team, _game), SquadObject.MemberSlots);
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
        HashSet<MagReservation> together = new(homed.Keys, ReferenceEqualityComparer.Instance);
        foreach ((MagReservation seat, ushort squad) in SpillOverfull(_game.Seats, team => _host.SquadSearchThenAll(team, _game), SquadObject.MemberSlots, together))
        {
            Log.Information("[mag/bots] game {Game}: {Name} moved from full squad {From} to squad {To}", _game.Id, seat.AccountName, seat.SquadIndex, squad);
            seat.SquadIndex = squad;
        }
    }

    internal static List<(MagReservation Seat, ushort Squad)> SpillOverfull(IReadOnlyList<MagReservation> seats, Func<int, IEnumerable<int>> squadsOf,
        int memberSlots, IReadOnlySet<MagReservation> keep)
    {
        List<(MagReservation, ushort)> moves = [];
        foreach (int team in seats.Select(s => s.Team).Distinct().ToList())
        {
            Dictionary<int, List<MagReservation>> bySquad = seats.Where(s => s.Team == team).GroupBy(s => (int)s.SquadIndex).ToDictionary(g => g.Key, g => g.ToList());
            foreach (int squad in bySquad.Keys.Order().ToList())
            {
                List<MagReservation> members = bySquad[squad];
                List<MagReservation> order = [.. members.OrderBy(s => s.IsBot ? 1 : 0).ThenBy(s => keep.Contains(s) ? 0 : 1)];
                foreach (MagReservation extra in order.Skip(memberSlots))
                {
                    int? to = null;
                    foreach (int q in squadsOf(team))
                        if (q != squad && (bySquad.GetValueOrDefault(q)?.Count ?? 0) < memberSlots)
                        {
                            to = q;
                            break;
                        }
                    if (to is not { } target)
                        break;
                    members.Remove(extra);
                    if (!bySquad.TryGetValue(target, out List<MagReservation>? into))
                        bySquad[target] = into = [];
                    into.Add(extra);
                    moves.Add((extra, (ushort)target));
                }
            }
        }
        return moves;
    }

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

    internal void Rebalance()
    {
        uint now = _host.Now;
        List<Bot> arrived = [];
        List<(Bot Bot, BotObjectives.Entry? Working)> leaving = [];
        List<(Bot Bot, string? Reason, BotObjectives.Entry? Working)> brainLeft = [];
        List<SeatInfo> asking = [];
        lock (_gate)
        {
            while (_taken.TryDequeue(out SeatTake? take))
            {
                if (_asked.Remove(take.Slot, out int team))
                    arrived.Add(AddBot(take, team));
            }
            if (arrived.Count > 0)
            {
                _bots.Sort((a, b) => a.Slot.CompareTo(b.Slot));
                SeatPartiesTogether();
            }
            while (_brainLeaves.TryDequeue(out (int Slot, string? Reason) leave))
            {
                if (_bySlot.Remove(leave.Slot, out Bot? gone))
                {
                    _bots.Remove(gone);
                    _bySeat.Remove(gone.Seat);
                    _partyOf.Remove(gone.Slot);
                    BotObjectives.Entry? working = gone.Working;
                    gone.Working = null;
                    gone.Vehicle = null;
                    gone.VehicleSeat = -1;
                    gone.Motion = null;
                    brainLeft.Add((gone, leave.Reason, working));
                }
            }
            for (int team = 0; team < _game.TeamCount; team++)
            {
                int want = Math.Max(0, _fillTo - _game.PeopleOn(team));
                List<Bot> mine = [.. _bots.Where(b => b.Seat.Team == team)];
                int asked = _asked.Values.Count(t => t == team);
                if (mine.Count > want)
                {
                    _shortSince[team] = 0;
                    foreach (Bot bot in mine.OrderBy(b => _partyOf.ContainsKey(b.Slot) ? 1 : 0).ThenBy(b => b.Seat.Alive ? 1 : 0).ThenByDescending(b => b.Slot).Take(mine.Count - want))
                    {
                        _bots.Remove(bot);
                        _bySlot.Remove(bot.Slot);
                        _bySeat.Remove(bot.Seat);
                        _partyOf.Remove(bot.Slot);
                        BotObjectives.Entry? working = bot.Working;
                        bot.Working = null;
                        bot.Vehicle = null;
                        bot.VehicleSeat = -1;
                        bot.Motion = null;
                        leaving.Add((bot, working));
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
        if (arrived.Count > 0)
            LeadTick();
        foreach ((Bot bot, string? reason, BotObjectives.Entry? working) in brainLeft)
        {
            if (working is not null)
                _host.BotLetGo(bot.Seat, working.Run);
            _host.BotDismount(bot.Seat);
            _host.RemoveBot(bot.Seat);
            Log.Information("[mag/bots] game {Game}: {Name} (team {Team}) left via brain ({Reason})", _game.Id, bot.Seat.AccountName, bot.Seat.Team, reason ?? "churn");
        }
        foreach ((Bot bot, BotObjectives.Entry? working) in leaving)
        {
            if (working is not null)
                _host.BotLetGo(bot.Seat, working.Run);
            _host.BotDismount(bot.Seat);
            _host.RemoveBot(bot.Seat);
            _attach?.SendSeatLeave(new SeatLeave { Slot = bot.Slot });
            Log.Information("[mag/bots] game {Game}: {Name} (team {Team}) left to make room", _game.Id, bot.Seat.AccountName, bot.Seat.Team);
        }
        foreach (Bot bot in arrived)
        {
            _host.ShowBot(bot.Seat);
            bot.Seat.RespawnRequested = true;
            // The soldier as this server keeps it; the brain answers with what it buys and builds (DoLoadoutUpdates).
            if (_attach is { } link && _host.BotLoadoutState(bot.Seat, bot.Slot) is { } state)
                link.SendLoadoutState(state);
            ChoiceMessage offer;
            lock (_gate)
                offer = Offer(bot);
            _attach?.SendChoice(offer);
            Log.Information("[mag/bots] game {Game}: {Name} joined team {Team}", _game.Id, bot.Seat.AccountName, bot.Seat.Team);
        }
        if (asking.Count > 0)
            _attach?.SendSeats(new SeatsMessage { Slots = asking });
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
                next = Math.Max(next + 1000 / TickHz, now - 100);
                _tick++;

                SnapshotVehicles();
                bool pendingSeats;
                lock (_gate)
                {
                    RefreshOccupancyFromSnapshot();
                    if (!_game.Ended)
                        Step();
                    Fill(observe, batch);
                    pendingSeats = _taken.Count > 0 || _brainLeaves.Count > 0;
                }
                DoVehicleMoves();
                DoShots();
                DoWork();
                DoSeats();
                DoRunOvers();
                if (_tick % BotDrive.ReplicateEvery == 0 && !_game.Ended)
                    ReplicateVehicles();
                DoLeads();
                DoGear();
                DoRepairs();
                DoLaunches();
                DoLoadoutUpdates();
                SendChoices();
                _attach?.SendEvents(batch, ref buffer);
                _attach?.SendObserve(observe, ref buffer);
                if (_tick % 3 == 0 && !_game.Ended)
                    Replicate();
                if ((pendingSeats || _tick % TickHz == 0) && !_game.Ended)
                {
                    Rebalance();
                    if (_tick % TickHz == 0)
                        LeadTick();
                }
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

    /// <summary>
    /// Applies the brain's loadout answers under MAG's rules (<see cref="MagGameComponent.ApplyBotLoadoutUpdate"/>)
    /// and offers the bot its new loadouts at once, so even its first spawn can use them.
    /// </summary>
    internal void DoLoadoutUpdates()
    {
        List<(Bot Bot, LoadoutUpdateMessage Update)> updates = [];
        lock (_gate)
            while (_loadoutUpdates.TryDequeue(out LoadoutUpdateMessage? update))
                if (_bySlot.TryGetValue(update.Slot, out Bot? bot))
                    updates.Add((bot, update));
        foreach ((Bot bot, LoadoutUpdateMessage update) in updates)
        {
            string result = _host.ApplyBotLoadoutUpdate(bot.Seat, update);
            Log.Information("[mag/bots] game {Game}: {Name}'s loadouts: {Result}", _game.Id, bot.Seat.AccountName, result);
            lock (_gate)
            {
                bot.Seat.SelectedLoadout = null;
                _choices.Add(Offer(bot));
            }
        }
    }

    internal void EnqueueLoadoutUpdateForTest(LoadoutUpdateMessage update)
    {
        lock (_gate)
            _loadoutUpdates.Enqueue(update);
    }

    internal void ApplyControl(in ActRecord r, uint now)
    {
        if (!_bySlot.TryGetValue(r.Slot, out Bot? bot))
            return;
        bot.MoveX = r.Axis0 / 32767f;
        bot.MoveY = r.Axis1 / 32767f;
        bot.LookX = r.Axis2 / 32767f;
        bot.LookY = r.Axis3 / 32767f;
        bot.Held = r.Held;
        bot.LastControlMs = now;
        bot.HasControl = true;
    }

    internal static void NeutralizeIfStale(Bot bot, uint now)
    {
        if (!bot.HasControl || unchecked((int)(now - bot.LastControlMs)) > StaleControlMs)
        {
            AttachClient.NeutralizeIfStale(ref bot.MoveX, ref bot.MoveY, ref bot.LookX, ref bot.LookY, ref bot.Held,
                bot.LastControlMs, bot.HasControl, now, StaleControlMs);
            bot.Sprinting = false;
        }
    }

    internal void Step()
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
                if (!seat.RespawnRequested)
                {
                    if (bot.RespawnAt == 0)
                    {
                        bot.RespawnAt = now + (uint)_random.Next(1500, 4000);
                        _choices.Add(Offer(bot));
                        if (OfferSpawns(bot) is { } spawns) // BotSupply.cs
                            _choices.Add(spawns);
                    }
                    else if (unchecked((int)(now - bot.RespawnAt)) >= 0)
                    {
                        if (!UseChosenSpawn(bot)) // the brain's pick (BotSupply.cs)
                            ChooseSpawnPoint(bot);
                        bot.RushedFor = _objectives?.ArmedOf(seat.Team).FirstOrDefault() ?? default;
                        seat.RespawnRequested = true;
                        bot.RespawnAt = 0;
                    }
                }
                else if (_objectives?.ArmedOf(seat.Team).FirstOrDefault() is { } armed && armed != default && armed != bot.RushedFor)
                {
                    bot.RushedFor = armed;
                    ChooseSpawnPoint(bot);
                }
                else if (_tick % TickHz == bot.Slot % TickHz && OwnPoints(bot) is { Count: > 0 } ownPoints && !ownPoints.Contains(seat.SpawnPoint))
                {
                    ChooseSpawnPoint(bot);
                }
                continue;
            }
            if (seat.Incapacitated)
            {
                NeutralizeIfStale(bot, now);
                if (!bot.WasDown)
                {
                    bot.WasDown = true;
                    bot.GiveUpSent = false;
                    float wave = MathF.Max(0, unchecked((int)(_game.NextWave(seat.Team) - now)) / 1000f);
                    _phases.Add(new PhaseMessage { Phase = "downed", Slot = bot.Slot, RespawnInS = wave });
                }
                if ((bot.Held & BitGiveUp) != 0 && !bot.GiveUpSent)
                {
                    bot.GiveUpSent = true;
                    _giveUps.Add(bot);
                }
                continue;
            }
            bot.WasDown = false;
            NeutralizeIfStale(bot, now);
            if (bot.Vehicle is null && _aboardSnapshot.TryGetValue(seat.CharacterIndex, out var aboardNow)
                && (uint)aboardNow.Index < (uint)_vehicleSnapshots.Count)
                Mounted(bot, _vehicleSnapshots[aboardNow.Index].Vehicle, aboardNow.Seat);
            if (bot.Vehicle is not null)
            {
                Seated(bot);
                continue;
            }
            Stance(bot, now); // BotStance.cs
            Turn(bot);
            if (bot.Parachuting)
                Descend(bot);
            else
            {
                Walk(bot);
                Resupply(bot, now); // BotSupply.cs
                Weapon(bot);
                Interact(bot, now);
                Repair(bot, now);
            }
            if (bot.HandSlot >= 0 && unchecked((int)(now - bot.BusyUntil)) >= 0)
                bot.HandSlot = -1;
            seat.Position = BotMath.ToMag(bot.Position, bot.Height);
            seat.Yaw = BotMath.MagYaw(bot.Yaw);
            seat.Pitch = BotMath.MagPitch(bot.Pitch);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stop = true;
        _attach?.Dispose();
        if (_thread is { } tick && Thread.CurrentThread != tick)
            tick.Join(2000);
        Bot[] bots;
        List<(Bot Bot, BotObjectives.Entry Working)> working;
        lock (_gate)
        {
            bots = [.. _bots];
            working = [];
            foreach (Bot bot in _bots)
                if (bot.Working is { } entry)
                {
                    working.Add((bot, entry));
                    bot.Working = null;
                }
            _bots.Clear();
            _bySlot.Clear();
            _bySeat.Clear();
            _partyOf.Clear();
            _asked.Clear();
            _taken.Clear();
            _brainLeaves.Clear();
            _work.Clear();
            _uses.Clear();
            _seatAsks.Clear();
            _leadUses.Clear();
            _shots.Clear();
            _vehicleShots.Clear();
            _vehicleMoves.Clear();
            _repairUses.Clear();
            _vehicleRepairs.Clear();
            _launches.Clear();
            _runOvers.Clear();
            _giveUps.Clear();
            _choices.Clear();
            _phases.Clear();
            _loadoutUpdates.Clear();
            _pendingPlayers.Clear();
            _events.Clear();
        }
        foreach ((Bot bot, BotObjectives.Entry entry) in working)
            _host.BotLetGo(bot.Seat, entry.Run);
        foreach (Bot bot in bots)
        {
            _host.BotDismount(bot.Seat);
            _host.RemoveBot(bot.Seat);
        }
    }
}
