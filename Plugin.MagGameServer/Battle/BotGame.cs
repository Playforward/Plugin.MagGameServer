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
    /// <summary>Tries to get a dropped link to an external brain back before the bots go out [guess: about half a minute].</summary>
    public const int ReconnectTries = 6;
    /// <summary>How long a seat offered again after a relink may go unanswered before its bot goes out, ms [guess].</summary>
    public const int RelinkAnswerMs = 10_000;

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
    private BotBarriers? _barriers;
    private bool _sentPostMatch;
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
    /// <summary>The brain's WELCOME after the link came back (external brain only), for the tick loop to act on.</summary>
    private Welcome? _relink;
    /// <summary>Slots offered again after a relink and not yet answered, and since when (host ms).</summary>
    private readonly HashSet<int> _relinkWaiting = [];
    private uint _relinkAt;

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
        if (_objectives is not null)
            _barriers = new BotBarriers(_objectives, _objectives.States);
    }

    internal void SetObjectivesForTest(BotObjectives objectives)
    {
        _objectives = objectives;
        _barriers = new BotBarriers(objectives, objectives.States);
    }

    internal void PollBarriersAndPhaseForTest(AttachClient? attach = null)
    {
        AttachClient? target = attach ?? _attach;
        if (_barriers?.PollChanges(_vehicleSnapshots) is { } barrierUpdate)
            target?.SendNavBarriers(barrierUpdate);
        if (_game.Ended && !_sentPostMatch)
        {
            _sentPostMatch = true;
            target?.SendPhase(new PhaseMessage { Phase = "scoreboard" });
        }
    }

    internal void EnqueueBrainLeaveForTest(int slot, string? reason = null)
    {
        lock (_gate)
            _brainLeaves.Enqueue((slot, reason));
    }

    /// <param name="reconnect">
    /// Get the link back when it drops (WO-2026-12-14 A.4). Only for a brain
    /// in its own process (MagBotSettings.BrainHost set), which can restart
    /// under a running match; the brain started in this process cannot.
    /// </param>
    public bool Start(string host, int port, int fillPerTeam, MagClientVersion version, bool reconnect = false)
    {
        _fillTo = fillPerTeam;
        _shortSince = new uint[_game.TeamCount];
        _data = GameData.For(version);
        _objectives = _host.BotObjectivesFor(_game);
        _barriers = new BotBarriers(_objectives, _objectives.States);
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
        if (reconnect)
        {
            // About half a minute of tries (0.5, 1, 2, 4, 8, 16 s), then the bots go out as before and a new start is tried every 5 s.
            attach.Reconnect = new ReconnectPolicy { MaxAttempts = ReconnectTries };
            attach.Reconnected += welcome => { lock (_gate) _relink = welcome; };
            attach.ReconnectGaveUp += () =>
            {
                Log.Warning("[mag/bots] game {Game}: the brain did not come back; taking the bots out", _game.Id);
                _stop = true;
            };
        }
        attach.Disconnected += error =>
        {
            if (attach.Reconnect is null)
                _stop = true;
            else if (_disposed == 0)
                Log.Warning("[mag/bots] game {Game}: the link to the brain went down ({Error}); its bots stand still while it comes back",
                    _game.Id, error?.Message ?? "closed");
        };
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

    /// <summary>What a teammate's hit does here (the level's FriendlyFireDamageMultiplier), for the brain's friendly-fire habits; null if the level does not say.</summary>
    private float? FriendlyFireShare()
    {
        try
        {
            return _game.LevelData.FriendlyFireDamageMultiplier;
        }
        catch (KeyNotFoundException)
        {
            return null;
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
                Move = new MoveSpec
                {
                    WalkMS = RunSpeed, SprintMS = SprintSpeed, CrouchMS = CrouchSpeed,
                    // The canopy (agreed 2026-12-16): the brain picks a landing zone within this glide's reach.
                    ParachuteGlideMS = ParachuteGlide, ParachuteDescentMS = ParachuteSpeed,
                },
            },
        },
        Teams = new TeamsSpec { Ids = [.. Enumerable.Range(0, _game.TeamCount)], Hostile = [.. HostilePairs()], FriendlyFireShare = FriendlyFireShare() },
        Items = [.. ManifestItems(), .. _guns.Items],
        Vehicles = _guns.Vehicles,
        Abilities = LeaderAbilities(),
        StrikeSharedCooldownS = MagGameComponent.StrikeSharedCooldownS,
        Objectives = _objectives?.Any == true ? ["interact", "carry", "score_race"] : ["score_race"],
        Capabilities = ["brain_seat_leave", "staggered_joins"],
        Map = new MapRef { Id = _map.Id, Hash = _map.Hash() },
        Barriers = _barriers?.BuildManifestBarriers(),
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
        List<Bot> kept = [];
        lock (_gate)
        {
            while (_taken.TryDequeue(out SeatTake? take))
            {
                if (!_asked.Remove(take.Slot, out int team))
                    continue;
                _relinkWaiting.Remove(take.Slot);
                if (_bySlot.TryGetValue(take.Slot, out Bot? already))
                {
                    // Offered again after a relink: the same person stays as they are; someone else takes the seat over.
                    if (string.Equals(already.Seat.AccessKey, take.AccountId, StringComparison.Ordinal))
                    {
                        if (take.PartyId is { } party && party >= 0)
                            _partyOf[take.Slot] = party;
                        else
                            _partyOf.Remove(take.Slot);
                        kept.Add(already);
                        continue;
                    }
                    brainLeft.Add((already, "the brain came back as someone else", Release(already)));
                }
                arrived.Add(AddBot(take, team));
            }
            // A seat offered after the relink that the brain never answered: that bot has nobody driving it.
            if (_relinkWaiting.Count > 0 && unchecked((int)(now - _relinkAt)) >= RelinkAnswerMs)
            {
                foreach (int slot in _relinkWaiting)
                {
                    _asked.Remove(slot);
                    if (_bySlot.TryGetValue(slot, out Bot? orphan))
                        brainLeft.Add((orphan, "no seat after the brain came back", Release(orphan)));
                }
                _relinkWaiting.Clear();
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
        foreach (Bot bot in kept)
        {
            // The new brain world knows nothing of this soldier yet: tell it, and offer the next spawn's choice.
            if (_attach is { } link && _host.BotLoadoutState(bot.Seat, bot.Slot) is { } state)
                link.SendLoadoutState(state);
            ChoiceMessage offer;
            lock (_gate)
                offer = Offer(bot);
            _attach?.SendChoice(offer);
        }
        if (kept.Count > 0)
            Log.Information("[mag/bots] game {Game}: {Count} bots kept their seats in the brain's new world", _game.Id, kept.Count);
        if (asking.Count > 0)
            _attach?.SendSeats(new SeatsMessage { Slots = asking });
    }

    /// <summary>Takes a bot out of the books (under <see cref="_gate"/>); the caller takes it out of the game. Returns what it was working on.</summary>
    private BotObjectives.Entry? Release(Bot gone)
    {
        _bots.Remove(gone);
        _bySlot.Remove(gone.Slot);
        _bySeat.Remove(gone.Seat);
        _partyOf.Remove(gone.Slot);
        BotObjectives.Entry? working = gone.Working;
        gone.Working = null;
        gone.Vehicle = null;
        gone.VehicleSeat = -1;
        gone.Motion = null;
        return working;
    }

    /// <summary>
    /// The link came back (<see cref="AttachClient.Reconnected"/>): the brain
    /// has a new world with nobody in it. Tell it the game again (objectives,
    /// the people, the phase) and offer every bot's seat once more, same slot
    /// and team; <see cref="Rebalance"/> keeps a bot the brain gives back to
    /// the same person and swaps the rest.
    /// </summary>
    private void Relink(Welcome welcome)
    {
        if (!welcome.MapLoaded)
        {
            Log.Warning("[mag/bots] game {Game}: the brain came back without the map package for {Level}; taking the bots out", _game.Id, _map.Id);
            _stop = true;
            return;
        }
        List<SeatInfo> wanted = [];
        lock (_gate)
        {
            _worldId = welcome.WorldId;
            _taken.Clear();
            _brainLeaves.Clear();
            _asked.Clear();
            _humansSent.Clear(); // every person is told again
            _relinkWaiting.Clear();
            foreach (Bot bot in _bots)
            {
                _asked[bot.Slot] = bot.Seat.Team;
                _relinkWaiting.Add(bot.Slot);
                wanted.Add(new SeatInfo { Slot = bot.Slot, Team = bot.Seat.Team });
            }
            _relinkAt = _host.Now;
        }
        _attach?.SendObjectives(_objectives?.Any == true ? _objectives.Message() : new ObjectivesMessage());
        if (_barriers?.PollChanges(_vehicleSnapshots, forceFull: true) is { } fullBarriers)
            _attach?.SendNavBarriers(fullBarriers);
        if (wanted.Count > 0)
            _attach?.SendSeats(new SeatsMessage { Slots = wanted });
        if (_game.Ended)
        {
            _sentPostMatch = true;
            _attach?.SendPhase(new PhaseMessage { Phase = "scoreboard" });
        }
        else
        {
            _sentPostMatch = false;
            _attach?.SendPhase(new PhaseMessage { Phase = "live" });
        }
        Log.Information("[mag/bots] game {Game}: the brain is back (world {World}); offered its {Count} bot seats again", _game.Id, _worldId, wanted.Count);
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

                Welcome? relink;
                lock (_gate)
                    (relink, _relink) = (_relink, null);
                if (relink is not null)
                    Relink(relink);

                SnapshotVehicles();
                PollBarriersAndPhaseForTest();
                bool pendingSeats;
                lock (_gate)
                {
                    RefreshOccupancyFromSnapshot();
                    if (!_game.Ended)
                        Step();
                    Fill(observe, batch);
                    pendingSeats = _taken.Count > 0 || _brainLeaves.Count > 0 || _relinkWaiting.Count > 0;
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
                Descend(bot, _map, at => OutOfBounds(bot.Seat.Team, at) || IntoVehicle(at));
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
