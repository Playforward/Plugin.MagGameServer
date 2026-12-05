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
    /// <summary>The armed structure of its side its next spawn was last chosen for (MAG space; default for none): a new one makes it choose again.</summary>
    public System.Numerics.Vector3 RushedFor;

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

    // Gear (BotBrain WO-v2-equipment, BotGear.cs): what it carries this life
    // (Heavy, Gear1, Gear2 in that order, the order of the cooldown bytes),
    // until when its hands are busy with an item and which ItemSlot is in
    // them, the loadout index behind each option last offered, and what the
    // clients were told is in hand (-1: the gun).
    public readonly List<BotGearItem> Gear = [];
    public uint BusyUntil;
    public int HandSlot = -1, SentHandSlot = -1;
    /// <summary>A launcher in the hands (item 5): its ItemSlot (-1 none), since when raised, until when held up, whether it has fired.</summary>
    public int LauncherSlot = -1;
    public uint LauncherRaisedAt, LauncherUntil;
    public bool LauncherFired;
    /// <summary>Downed: whether the brain was told, and whether its give_up was carried out.</summary>
    public bool WasDown, GiveUpSent;
    public int[] OfferedLoadouts = [];

    // Guns and seats (BotTurret; BotBrain's turret and ride modes): the
    // vehicle and seat it sits in (null, -1 on foot), the mode that gives,
    // its turret and the turret's numbers, where the gun points (the brain's
    // space, absolute), its heat and lockout, the time since its last shot,
    // the weapon's spread, and what the clients were last told of the gun.
    public VehicleRun? Vehicle;
    public int VehicleSeat = -1;
    public ControlMode Mode = ControlMode.FootShooter, SentMode = ControlMode.FootShooter;
    public TurretRun? Turret;
    public VehicleTurretData? TurretData;
    public float GunYaw, GunPitch, Heat, LockedFor, SinceGunShot = 100f, GunSpreadNow;
    public WeaponSpread GunSpread = WeaponSpread.Rifle;
    public int GunRounds = 250, SentGunRounds = -1;
    public float SentGunYaw = float.NaN, SentGunPitch = float.NaN;

    // At the wheel (BotDrive, BotGame.Drive.cs): the vehicle as the server moves it, what the
    // clients were last told of it, and when it last struck each character.
    public BotBrain.Maps.GroundVehicle? Motion;
    public Vector3 SentVehicleAt;
    public Quaternion SentVehicleRotation;
    public float SentThrottle = float.NaN;
    public readonly Dictionary<ushort, uint> StruckAt = [];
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
internal sealed partial class BotGame : IDisposable
{
    public const int TickHz = 30;
    public const float Dt = 1f / TickHz;
    public const float EyeHeight = 1.6f, BodyHeight = 1.8f, HeadHeight = 1.5f, BodyRadius = 0.4f;
    public const int Magazine = 30;
    public const uint BitFire = 1, BitSprint = 2, BitReload = 4, BitInteract = 8, BitUseItem = 16, BitGiveUp = 32;

    /// <summary>
    /// Running and sprinting speed, forward and to the side, m/s: character.zpr's
    /// fFwdMoveRate 4.5, fSideMoveRate 4, fFwMoveRate_Sprint 6, fLRMoveRate_Sprint 5.5
    /// (2026-12-04; before, the medians of logged players, 4.17 and 5.82, which mix
    /// in strafing and armour). Backward runs at the forward rate [guess].
    /// </summary>
    public const float RunSpeed = 4.5f, SprintSpeed = 6.0f, SideRunSpeed = 4.0f, SideSprintSpeed = 5.5f;
    /// <summary>How fast a parachute comes down, m/s [guess: MAG's LALO descent is not read; about 8 s from Kennicott's 43 m].</summary>
    public const float ParachuteSpeed = 5.5f;
    /// <summary>Top speed along a stick direction: the forward and side rates on an ellipse between them.</summary>
    internal static float Speed(Vector2 stick, bool sprinting)
    {
        float forward = sprinting ? SprintSpeed : RunSpeed, side = sprinting ? SideSprintSpeed : SideRunSpeed;
        float length = stick.Length();
        if (length < 1e-6f)
            return forward;
        float x = stick.X / length / side, y = stick.Y / length / forward;
        return 1f / MathF.Sqrt(x * x + y * y);
    }

    /// <summary>SpawnPointCategory Forward (Insertion 0, Alternate 1, Forward 2; the drop zones are 2).</summary>
    internal const int ForwardCategory = 2;
    /// <summary>The share of respawns that take an open forward spawn, as most people do once one opens [guess].</summary>
    internal const double ForwardShare = 0.85;

    /// <summary>
    /// Turning, from the game: character.zpr fRotationRate 3 and fPitchRate 2.5 read as
    /// radians a second [guess: the unit] (172 and 143 deg/s); input_config.zpr StickTuning
    /// DeadzoneMin 0.1; camera/inputcurves/normal_x.zpr base_speedCurvePower 1.2 as the
    /// stick's exponent [guess] (its speed ramp and full-stick turn-around boost are not
    /// modelled). Before 2026-12-04: 220, 140, 0.1, 2 [guess].
    /// </summary>
    private static readonly LookSpec Look = new() { MaxTurnDegS = 171.9f, MaxPitchDegS = 143.2f, Deadzone = 0.1f, CurveExponent = 1.2f };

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
    /// <summary>Gear: the brain's "use item" commands waiting for the tick (carried out outside the lock, like objective work), and loadout choices to send.</summary>
    private readonly List<(Bot Bot, CommandRecord Command)> _uses = [];
    private readonly List<ChoiceMessage> _choices = [];
    /// <summary>Repair kit uses decided in a tick (item 3), carried out outside the lock.</summary>
    private readonly List<(Bot Bot, ObjectiveRun Run)> _repairUses = [];
    /// <summary>Repair kit uses on vehicles this tick (2026-12-01), carried out outside the lock.</summary>
    private readonly List<(Bot Bot, VehicleRun Vehicle)> _vehicleRepairs = [];
    /// <summary>Rockets fired in a tick (item 5): the bot, the launcher's ItemSlot, the hand and a point along the aim (MAG space), carried out outside the lock.</summary>
    private readonly List<(Bot Bot, byte Slot, Vector3 Hand, Vector3 Along)> _launches = [];
    /// <summary>Seat commands (BotBrain's "seat", item id 255) waiting for the tick, carried out outside the lock; the game's gun classes; who rides (out of sight and fire); and the seats last reported, for seat_change.</summary>
    private readonly List<(Bot Bot, CommandRecord Command)> _seatAsks = [];
    private BotTurret.Catalog _guns = new();
    private WeaponSpreadTable? _spreads;
    private readonly HashSet<ushort> _riding = [];

    /// <summary>Characters at a bunker's gun this tick: behind the gun, so only their head and shoulders take a bot's bullet (a ground vehicle's gunner is inside, <see cref="_riding"/>).</summary>
    private readonly HashSet<ushort> _atGuns = [];

    /// <summary>How much of a gunner shows above the gun and its shield, metres from the top of the body [guess: the models aren't read].</summary>
    public const float GunnerExposed = 0.6f;
    private readonly Dictionary<ushort, (uint Vehicle, byte Seat)> _seatsSeen = [];
    /// <summary>Gun aims to send this replication, outside the lock.</summary>
    private readonly List<(TurretRun Run, Dictionary<int, Action<Plugin.MagGameServer.Protocol.FieldWriter>> Values)> _aims = [];
    /// <summary>Downed phases to send, and give-ups to carry out outside the lock.</summary>
    private readonly List<PhaseMessage> _phases = [];
    private readonly List<Bot> _giveUps = [];
    private GameData? _data;
    private Dictionary<int, ItemSpec> _gearSpecs = [];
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
        _data = GameData.For(version);
        _objectives = _host.BotObjectivesFor(_game);
        _trapped = TrappedPoints(_game.Level, _map, SpawnExits());
        _spreads = WeaponSpreadTable.For(version);
        _guns = BotTurret.Catalog.For(_host.BotVehicles(_game), _spreads.Find, _data);
        try
        {
            _client = new TcpClient { NoDelay = true };
            _client.Connect(host, port);
            _frames = new FrameStream(_client.GetStream());
            _frames.WriteJson(MessageType.Hello, WithGuns(Manifest(version)));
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
            // Leaders (BotGame.Leaders.cs): appointed once the squads are final, before anyone is shown a squad.
            LeadTick();
            foreach (Bot bot in _bots)
            {
                _host.ShowBot(bot.Seat);
                bot.Seat.RespawnRequested = true;
            }
            _frames.WriteJson(MessageType.Objectives, _objectives.Any ? _objectives.Message() : new ObjectivesMessage());
            // Gear: each bot picks its first loadout before the match goes live (the reply comes on the read loop).
            foreach (Bot bot in _bots)
                _frames.WriteJson(MessageType.Choice, Offer(bot));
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
                Actions = ["fire", "sprint", "reload", "interact", "use_item", "give_up"],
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
        // Since WO-v2-equipment the gun classes the kits carry and the gear,
        // by use and effects (BotGear.Manifest); the brain picks a kit at
        // every spawn through the loadout CHOICE.
        Items = [.. ManifestItems(), .. _guns.Items],
        // Guns and seats (BotTurret): only in a game that has vehicles.
        Vehicles = _guns.Vehicles,
        // Leaders' orders, marks and strikes (BotGame.Leaders.cs), per team.
        Abilities = LeaderAbilities(),
        StrikeSharedCooldownS = MagGameComponent.StrikeSharedCooldownS,
        Objectives = _objectives?.Any == true ? ["interact", "carry", "score_race"] : ["score_race"],
        Map = new MapRef { Id = _map.Id, Hash = _map.Hash() },
    };

    /// <summary>The turret and ride modes, in a game with vehicles (BotTurret): a gun fires; a ride only looks.</summary>
    private Manifest WithGuns(Manifest manifest)
    {
        if (_guns.Vehicles.Count == 0)
            return manifest;
        manifest.ControlModes["turret"] = new ControlModeSpec { Actions = ["fire"], Look = BotTurret.Look };
        manifest.ControlModes["ride"] = new ControlModeSpec { Look = Look };
        if (_guns.Vehicles.Any(v => v.Drive is not null))
            manifest.ControlModes["drive"] = new ControlModeSpec { Look = Look }; // axis 0 the wheel, axis 1 the pedals (BotDrive)
        return manifest;
    }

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
        NoteStanding(seat, take);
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

    /// <summary>
    /// Moves for every squad over <paramref name="memberSlots"/>: its extra
    /// seats, those not in <paramref name="keep"/> first (a party homed there
    /// stays together), each to the first squad of its team, in
    /// <paramref name="squadsOf"/>'s order, with room. A party that fits no
    /// squad stays where its members were seated, which the party homing had
    /// counted as empty: Domination 2026-12-03 had squads of 15 and 12, and
    /// the person's client froze as they opened the map [guess: the map's
    /// squads hold 8].
    /// </summary>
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
                // Stays first: people, then a homed party, then everyone else; the tail spills.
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
                        break; // the team is full: nowhere to go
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
        // Only ever its own squad's points while one is open: each squad has its Insertion and Alternate points
        // and a Forward one once it opens (the level's platoon objects [data]; the owner, live 2026-12-05).
        HashSet<ushort> own = OwnPoints(bot);
        // An APC of its squad driven forward draws respawns at its point (BotGame.Drive.cs).
        if (ForwardApcPoint(bot.Seat.Team, own) is { } forward)
        {
            bot.Seat.SpawnPoint = forward;
            return;
        }
        // A charge running on one of its side's structures: most respawn at the open point nearest it, to pull
        // it before the fuse runs out (the owner: "I remember trying to spawn at the bunker to quickly go and
        // disarm it", 2026-12-04) [guess at the share].
        IReadOnlySet<ushort> trapped = _trapped.IsCompletedSuccessfully ? _trapped.Result : EmptyPoints;
        if (_objectives?.ArmedOf(bot.Seat.Team).FirstOrDefault() is { } armed && armed != default && _random.NextDouble() < RushToChargeShare
            && NearestOpenPoint(_game.Level, bot.Seat.Team, _game.SpawnPointsActive, armed, trapped, own) is { } near)
        {
            bot.Seat.SpawnPoint = near;
            return;
        }
        if (PickSpawnPoint(_game.Level, bot.Seat.Team, _game.SpawnPointsActive, _random, _spawnCursor, PartyCentroid(bot), own, trapped) is { } point)
            bot.Seat.SpawnPoint = point;
    }

    private static readonly IReadOnlySet<ushort> EmptyPoints = new HashSet<ushort>();

    /// <summary>The spawn points of the bot's squad now (the level's platoon objects).</summary>
    private HashSet<ushort> OwnPoints(Bot bot) => [.. _host.SquadSpawnPointsOf(bot.Seat).Select(p => p.Index)];

    /// <summary>Whether a body standing at a point (the brain's x, y) would be inside a ground vehicle's hull (driven or parked; not a fixed gun).</summary>
    internal bool IntoVehicle(Vector2 at)
    {
        foreach (VehicleRun v in _host.BotVehicles(_game))
        {
            int kind = _guns.ClassOf(v.Model);
            if (kind < 0 || _guns.Vehicles[kind].Drive is not { } spec)
                continue;
            Vector3 p;
            float yaw;
            lock (v)
            {
                if (v.Destroyed || v.Returning)
                    continue;
                p = BotMath.ToBrain(v.Position.ToVector());
                yaw = BotTurret.BrainYaw(v.Rotation);
            }
            Vector2 d = at - new Vector2(p.X, p.Y), f = new(MathF.Cos(yaw), MathF.Sin(yaw)), r = new(f.Y, -f.X);
            if (MathF.Abs(Vector2.Dot(d, f)) < spec.LengthM / 2 + BodyRadius && MathF.Abs(Vector2.Dot(d, r)) < spec.WidthM / 2 + BodyRadius)
                return true;
        }
        return false;
    }

    /// <summary>Whether a point on the brain's ground (x, y) is outside the side's boundary on this level; false where it has none.</summary>
    internal bool OutOfBounds(int team, Vector2 at) =>
        Boundaries.Of(_game.Level, team) is { } poly && !Boundaries.Inside(poly, BrainToBounds(at));

    /// <summary>The brain's ground point in the boundary's axes (x = MAG X, y = MAG Z), through BotMath's own conversion.</summary>
    private static Vector2 BrainToBounds(Vector2 at)
    {
        Vector3 mag = BotMath.ToMag(at, 0);
        return new Vector2(mag.X, mag.Z);
    }

    /// <summary>One of the dismount points of the spawning vehicle (a bunker) standing on a spawn point, or null.</summary>
    private System.Numerics.Vector3? BunkerExit(ushort point)
    {
        foreach (VehicleRun v in _host.BotVehicles(_game))
            lock (v)
                if (v.SpawnPoint == point && !v.Destroyed && v.Model.Data.IsSpawningVehicle == true && v.Model.Data.DismountPoints is { Count: > 0 } points)
                    return v.DismountPosition((uint)_random.Next(points.Count)).ToVector();
        return null;
    }

    /// <summary>Where one gets out of each spawning vehicle (a bunker), by its spawn point: its first dismount point (MAG space).</summary>
    private Dictionary<ushort, Vector3> SpawnExits()
    {
        Dictionary<ushort, Vector3> exits = [];
        foreach (VehicleRun v in _host.BotVehicles(_game))
            lock (v)
                if (v.Model.Data.IsSpawningVehicle == true && v.Model.Data.DismountPoints is { Count: > 0 })
                    exits[v.SpawnPoint] = v.DismountPosition(0).ToVector();
        return exits;
    }
    private Task<IReadOnlySet<ushort>> _trapped = Task.FromResult(EmptyPoints);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<IReadOnlySet<ushort>>> TrappedByMap = new();

    /// <summary>
    /// The level's spawn points a bot cannot walk out of on this map package:
    /// standing on the mesh, it reaches under half as much of the map as the best
    /// point does (Voz's raised deck and a box on Baku, 2026-12-04; Canal's
    /// platforms until they were rebuilt with MAG's 5.5 m drop: ten bots stood
    /// on one all match). People spawn there as ever; bots take another point.
    /// Worked out once per package, off the tick thread; none until it is done.
    /// Points in the air (drop zones) are never counted as trapped.
    /// </summary>
    internal static Task<IReadOnlySet<ushort>> TrappedPoints(string level, GridMap map, IReadOnlyDictionary<ushort, Vector3>? exits = null) => map.Nav is not { } nav
        ? Task.FromResult(EmptyPoints)
        : TrappedByMap.GetOrAdd(map.Id + "/" + map.Hash() + "/" + string.Join(",", (exits?.Keys ?? []).Order()), _ => Task.Run(() =>
        {
            List<(ushort Index, int Reach)> reach = [];
            foreach ((ushort index, SpawnPointInfo info) in SpawnPoints.All(level))
            {
                // A bunker's point is inside the bunker (solid on the map since 2026-12-05): one spawns seated in it
                // and gets out at a dismount point outside, so that is where it must lead somewhere.
                Vector3 from = exits is not null && exits.TryGetValue(index, out Vector3 exit) ? exit : info.Position.ToVector();
                if (!nav.Snap(BotMath.ToBrain(from), 3f, out Vector3 floor))
                    continue;
                reach.Add((index, nav.DistancesFrom(floor).Count(float.IsFinite)));
            }
            int best = reach.Count == 0 ? 0 : reach.Max(r => r.Reach);
            IReadOnlySet<ushort> trapped = new HashSet<ushort>(reach.Where(r => r.Reach < best / 2).Select(r => r.Index));
            if (trapped.Count > 0)
                Serilog.Log.Information("[mag/bots] {Level}: bots will not spawn at points {Points}: no way off them on the map", level, string.Join(", ", trapped.Order()));
            return trapped;
        }));

    /// <summary>[guess] The share of a side's respawns that go to the point nearest its armed structure.</summary>
    internal const double RushToChargeShare = 0.6;

    /// <summary>The team's open spawn point nearest a place (MAG space), or null when it has none open.</summary>
    internal static ushort? NearestOpenPoint(string level, int team, IReadOnlyDictionary<ushort, bool> active, Vector3 at, IReadOnlySet<ushort>? trapped = null,
        IReadOnlySet<ushort>? own = null)
    {
        ushort? best = null;
        float bestDistance = float.MaxValue;
        bool Open(ushort index, SpawnPointInfo info) => info.Team == team && (active.TryGetValue(index, out bool now) ? now : info.Active != false) && trapped?.Contains(index) != true;
        // Its squad's own points, while any is open.
        bool squadOnly = own is { Count: > 0 } && SpawnPoints.All(level).Any(p => own.Contains(p.Index) && Open(p.Index, p.Info));
        foreach ((ushort index, SpawnPointInfo info) in SpawnPoints.All(level))
        {
            if (!Open(index, info) || squadOnly && !own!.Contains(index))
                continue;
            float d = Vector2.DistanceSquared(new Vector2(info.Position.X, info.Position.Z), new Vector2(at.X, at.Z));
            if (d < bestDistance)
            {
                bestDistance = d;
                best = index;
            }
        }
        return best;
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
    internal static ushort? PickSpawnPoint(string level, int team, IReadOnlyDictionary<ushort, bool> active, Random random, Dictionary<int, int> cursor, Vector2? partyAt = null,
        IReadOnlySet<ushort>? own = null, IReadOnlySet<ushort>? trapped = null)
    {
        List<(ushort Index, SpawnPointInfo Info)> open = [.. SpawnPoints.All(level)
            .Where(p => p.Info.Team == team && (active.TryGetValue(p.Index, out bool now) ? now : p.Info.Active != false))];
        // Not a point there is no way off (TrappedPoints), while there is another.
        if (trapped is { Count: > 0 } && open.Any(p => !trapped.Contains(p.Index)))
            open = [.. open.Where(p => !trapped.Contains(p.Index))];
        // The squad's own points, while any is open: its bunker, its corner (the level's platoon objects [data]).
        if (own is { Count: > 0 } && open.Any(p => own.Contains(p.Index)))
            open = [.. open.Where(p => own.Contains(p.Index))];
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
            ChoiceMessage offer;
            lock (_gate)
                offer = Offer(bot);
            _frames!.WriteJson(MessageType.Choice, offer); // its first loadout, before its first spawn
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
                if (type == MessageType.ChoiceReply)
                {
                    ChoiceReply reply = Json.Decode<ChoiceReply>(payload.Span);
                    lock (_gate)
                    {
                        if (reply.Kind == "loadout" && _bySlot.TryGetValue(reply.Slot, out Bot? chooser)
                            && reply.Option >= 0 && reply.Option < chooser.OfferedLoadouts.Length)
                            chooser.Seat.SelectedLoadout = (byte)chooser.OfferedLoadouts[reply.Option];
                    }
                    continue;
                }
                if (type != MessageType.Act)
                    continue;
                act.Decode(payload.Span);
                lock (_gate)
                {
                    for (int i = 0; i < act.CommandCount; i++)
                        if (_bySlot.TryGetValue(act.Commands[i].Slot, out Bot? user))
                            (act.Commands[i].Id == SeatCommand.Id ? _seatAsks : IsAbility(act.Commands[i].Id) ? _leadUses : _uses).Add((user, act.Commands[i]));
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
                DoSeats();
                DoRunOvers();
                if (_tick % BotDrive.ReplicateEvery == 0 && !_game.Ended)
                    ReplicateVehicles();
                DoLeads();
                DoGear();
                DoRepairs();
                DoLaunches();
                SendChoices();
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
                {
                    Rebalance();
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
                    {
                        bot.RespawnAt = now + (uint)_random.Next(1500, 4000);
                        _choices.Add(Offer(bot)); // on the deploy screen, as a person picks a loadout
                    }
                    else if (unchecked((int)(now - bot.RespawnAt)) >= 0)
                    {
                        ChooseSpawnPoint(bot);
                        bot.RushedFor = _objectives?.ArmedOf(seat.Team).FirstOrDefault() ?? default;
                        seat.RespawnRequested = true;
                        bot.RespawnAt = 0;
                    }
                }
                else if (_objectives?.ArmedOf(seat.Team).FirstOrDefault() is { } armed && armed != default && armed != bot.RushedFor)
                {
                    // A charge set on its side's structure while it waits for the wave: it thinks again, once.
                    bot.RushedFor = armed;
                    ChooseSpawnPoint(bot);
                }
                else if (_tick % TickHz == bot.Slot % TickHz && OwnPoints(bot) is { Count: > 0 } ownPoints && !ownPoints.Contains(seat.SpawnPoint))
                {
                    // Not one of its squad's points (it was moved to another squad after choosing, or seated before
                    // its squad was settled): chosen again before the wave (the owner, live 2026-12-05: "Each squad
                    // gets 2 spawn point locations and a third sometimes when that opens up").
                    ChooseSpawnPoint(bot);
                }
                continue;
            }
            if (seat.Incapacitated)
            {
                // Down: the brain is told once, with how long to the team's next wave; its give_up is
                // a person's press to respawn early (the downed player's ConfirmRespawn kills them).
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
                continue; // waiting to be revived, to bleed out, or for its give-up to go through
            }
            bot.WasDown = false;
            if (bot.Vehicle is not null)
            {
                Seated(bot); // at a gun or riding: no feet, no gear (BotTurret)
                continue;
            }
            Turn(bot);
            if (bot.Parachuting)
                Descend(bot); // no walking, shooting or working under a canopy
            else
            {
                Walk(bot);
                Weapon(bot);
                Interact(bot, now);
                Repair(bot, now);
            }
            if (bot.HandSlot >= 0 && unchecked((int)(now - bot.BusyUntil)) >= 0)
                bot.HandSlot = -1; // the item is put away: the gun back in hand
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
        // An objective in reach, else a structure (a charge set on the other side's, or pulled off its own: 2026-12-01).
        BotObjectives.Entry? near = holding ? _objectives.Near(BotMath.ToMag(bot.Position, bot.Height))
            ?? _objectives.Near(BotMath.ToMag(bot.Position, bot.Height), repairs: true) : null;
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

    /// <summary>
    /// use_item held with a repair kit within reach of one of its team's
    /// broken structures: the kit goes on it once per its cooldown (0.5 s
    /// [data]), as a person's client sends NetMessageRepair while the
    /// button is held; the kit is in the hand and the gun is down meanwhile.
    /// </summary>
    private void Repair(Bot bot, uint now)
    {
        if ((bot.Held & BitUseItem) == 0)
            return;
        int k = bot.Gear.FindIndex(g => g.Spec.Effects?.Contains("repair") == true);
        if (k < 0 || unchecked((int)(now - bot.Gear[k].ReadyAt)) < 0)
            return;
        Vector3 feet = BotMath.ToMag(bot.Position, bot.Height);
        ObjectiveRun? structure = _objectives?.Near(feet, repairs: true) is { } near && near.Owner == bot.Seat.Team && near.Progress < 1f ? near.Run : null;
        // Else a damaged vehicle of its side within reach (2026-12-01): the person's NetMessageRepair on a vehicle.
        VehicleRun? vehicle = structure is null ? RepairableVehicle(bot, feet) : null;
        if (structure is null && vehicle is null)
            return;
        BotGearItem kit = bot.Gear[k];
        kit.ReadyAt = now + (uint)Math.Max(100, kit.Spec.CooldownS * 1000);
        bot.Gear[k] = kit;
        bot.BusyUntil = Math.Max(bot.BusyUntil, now + 600);
        bot.HandSlot = kit.ItemSlot;
        if (structure is not null)
            _repairUses.Add((bot, structure));
        else
            _vehicleRepairs.Add((bot, vehicle!));
    }

    /// <summary>How far above or below a stationary gun a repairer may stand (bunker guns are 4.6 m up on Baku) [guess].</summary>
    internal const float EmplacementRepairHeight = 6f;

    /// <summary>The nearest damaged, standing vehicle of the bot's side within a repairer's reach of its hull (the reach to get in [guess]), or null.</summary>
    private VehicleRun? RepairableVehicle(Bot bot, Vector3 feet)
    {
        VehicleRun? best = null;
        float bestDistance = float.MaxValue;
        foreach (VehicleRun v in _host.BotVehicles(_game))
        {
            Vector3 at;
            lock (v)
            {
                if (v.Destroyed || v.Team != bot.Seat.Team || v.Health >= (v.Model.Data.MaxHitpoints ?? 0))
                    continue;
                at = v.Position.ToVector();
            }
            float reach = (v.Model.Data.IsStationary ? BotTurret.EmplacementReach : BotTurret.GroundReach) + 0.5f;
            float d = MathF.Sqrt((at.X - feet.X) * (at.X - feet.X) + (at.Z - feet.Z) * (at.Z - feet.Z));
            // A bunker's gun sits up inside the bunker (4.6 m on Baku), whose floors the bots' map does not have yet
            // (the level's interactive objects are not exported): reached from the ground below [guess], or never repaired.
            float up = v.Model.Data.IsStationary ? EmplacementRepairHeight : 4f;
            if (d <= reach && MathF.Abs(at.Y - feet.Y) < up && d < bestDistance)
            {
                bestDistance = d;
                best = v;
            }
        }
        return best;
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

    /// <summary>
    /// A raised launcher (item 5): held up until fired or put away (6 s);
    /// the held fire, once raised (0.6 s [guess]), launches along the bot's
    /// own aim through the person's FireGrenade path (a rocket in the
    /// server's flight), then it is put away a second later.
    /// </summary>
    private bool Launcher(Bot bot)
    {
        if (bot.LauncherSlot < 0)
            return false;
        uint now = _host.Now;
        if (unchecked((int)(now - bot.LauncherUntil)) >= 0)
        {
            bot.LauncherSlot = -1;
            return false;
        }
        int k = bot.Gear.FindIndex(g => g.ItemSlot == bot.LauncherSlot);
        if ((bot.Held & BitFire) == 0 || bot.LauncherFired || unchecked((int)(now - bot.LauncherRaisedAt)) < 600 || k < 0 || bot.Gear[k].Left == 0)
            return true;
        BotGearItem item = bot.Gear[k];
        if (item.Left > 0)
            item.Left--;
        item.ReadyAt = now + (uint)(Math.Max(item.Spec.ReloadS, 3f) * 1000);
        bot.Gear[k] = item;
        bot.LauncherFired = true;
        bot.LauncherUntil = now + 1000;
        bot.BusyUntil = bot.LauncherUntil;
        Vector2 flat = new(MathF.Cos(bot.Yaw) * MathF.Cos(bot.Pitch), MathF.Sin(bot.Yaw) * MathF.Cos(bot.Pitch));
        Vector3 hand = BotMath.ToMag(bot.Position, bot.Height + EyeHeight);
        Vector3 along = BotMath.ToMag(bot.Position + flat * 10f, bot.Height + EyeHeight + MathF.Sin(bot.Pitch) * 10f);
        _launches.Add((bot, (byte)bot.LauncherSlot, hand, along));
        return true;
    }

    /// <summary>How fast a bot with its hands busy may walk, as a share of the stick [guess].</summary>
    private const float BusyWalk = 0.35f;

    private List<ItemSpec> ManifestItems()
    {
        List<ItemSpec> items = BotGear.Manifest(_data!, Magazine);
        _gearSpecs = items.Where(i => i.Use is not null).ToDictionary(i => i.Id);
        return items;
    }

    /// <summary>
    /// The loadouts a bot may take, as a CHOICE: the soldier's five
    /// (the class's three kits, then medic and engineer; BotGear), less those
    /// its level does not allow (the medkit from level 3). A medkit without
    /// the Resuscitation skill is offered "without revive".
    /// </summary>
    private ChoiceMessage Offer(Bot bot)
    {
        MagReservation seat = bot.Seat;
        MagCharacter? soldier = seat.Character;
        IReadOnlyList<ushort[]> defaults = _host.DefaultKits(soldier?.Faction ?? 0);
        string[] labels = ["rifleman", "marksman", "heavy", "medic", "engineer"];
        bool canRevive = seat.Modifier("kCharModResuscitatePercent") > 0;
        List<ChoiceOption> options = [];
        List<int> indexes = [];
        for (int i = 0; i < 5; i++)
        {
            MagLoadout? own = soldier is not null && i < soldier.Loadouts.Length ? soldier.Loadouts[i] : null;
            MagLoadout loadout = own is not null && own.Items.Any(item => item != MagLoadout.Empty) ? own
                : i < defaults.Count ? new MagLoadout { Items = [.. defaults[i]] } : new MagLoadout();
            if (loadout.Items.All(item => item == MagLoadout.Empty))
                continue;
            ChoiceOption option = BotGear.Option(loadout, _data!.Items, labels[i], canRevive);
            if (option.Items.Contains(BotGear.Medkit) && (soldier?.Level ?? 0) < BotGear.MedkitLevel)
                continue;
            options.Add(option);
            indexes.Add(i);
        }
        bot.OfferedLoadouts = [.. indexes];
        int current = indexes.IndexOf(seat.SelectedLoadout ?? soldier?.LastUsedLoadout ?? 0);
        return new ChoiceMessage { Slot = bot.Slot, Kind = "loadout", Options = options, Current = current };
    }

    private void SendChoices()
    {
        ChoiceMessage[] choices;
        PhaseMessage[] phases;
        Bot[] giveUps;
        lock (_gate)
        {
            choices = [.. _choices];
            _choices.Clear();
            phases = [.. _phases];
            _phases.Clear();
            giveUps = [.. _giveUps];
            _giveUps.Clear();
        }
        foreach (ChoiceMessage choice in choices)
            _frames!.WriteJson(MessageType.Choice, choice);
        foreach (PhaseMessage phase in phases)
            _frames!.WriteJson(MessageType.Phase, phase);
        foreach (Bot bot in giveUps)
            _host.BotGiveUp(bot.Seat);
    }

    /// <summary>A new life: the gear in the carried loadout's Heavy, Gear1 and Gear2 slots, with full counts.</summary>
    private void Equip(Bot bot)
    {
        bot.Gear.Clear();
        bot.BusyUntil = 0;
        bot.HandSlot = -1;
        bot.SentHandSlot = -1;
        if (bot.Seat.Carried is not { } carried || _data is null)
            return;
        foreach (int slot in BotGear.GearSlots)
        {
            if (slot >= carried.Items.Length || BotGear.ManifestId(_data.Items.Find(carried.Items[slot]), _data.Items) is not { } id
                || !_gearSpecs.TryGetValue(id, out ItemSpec? spec))
                continue;
            bot.Gear.Add(new BotGearItem { Id = id, ItemSlot = (byte)slot, Left = spec.Count > 0 ? spec.Count : -1, Spec = spec });
        }
    }

    /// <summary>The cooldown bytes the brain reads (AgentRecord.Cooldowns): per gear item, tenths of a second to wait, 255 none left.</summary>
    private static ulong Cooldowns(Bot bot, uint now)
    {
        ulong bytes = 0;
        for (int i = 0; i < bot.Gear.Count && i < 8; i++)
        {
            BotGearItem g = bot.Gear[i];
            int wait = unchecked((int)(g.ReadyAt - now));
            ulong b = g.Left == 0 ? 255UL : (ulong)Math.Clamp((wait + 99) / 100, 0, 254);
            bytes |= b << (8 * i);
        }
        return bytes;
    }

    /// <summary>
    /// The brain's "use item" commands, outside the lock (a heal goes to
    /// every client): checked by the rules a person's own client enforces
    /// and our server does not (the item is carried, has uses left, is off
    /// cooldown, the hands are free), then carried out through the person's
    /// own message path. Built: the self heal (BotHeal). Anything else is
    /// refused until its item is built.
    /// </summary>
    private void DoGear()
    {
        (Bot Bot, CommandRecord Command)[] uses;
        lock (_gate)
        {
            if (_uses.Count == 0)
                return;
            uses = [.. _uses];
            _uses.Clear();
        }
        uint now = _host.Now;
        foreach ((Bot bot, CommandRecord command) in uses)
        {
            MagReservation seat = bot.Seat;
            BotGearItem item;
            MagReservation? patient;
            bool revive;
            bool throwing;
            Vector3 hand = default, target = default;
            lock (_gate)
            {
                int k = bot.Gear.FindIndex(g => g.Id == command.Id);
                patient = command.TargetEntity == EntityId(seat) ? seat
                    : _game.Seats.FirstOrDefault(s => s.CharacterCreated && EntityId(s) == command.TargetEntity);
                ItemSpec? spec = k >= 0 ? bot.Gear[k].Spec : null;
                throwing = spec?.Use == "throw" && float.IsFinite(command.X);
                bool raising = spec?.Use == "aim_fire" && !float.IsFinite(command.X);
                if (raising)
                {
                    // Brought up; the held fire fires it (Launcher). Only when other consoles can see it.
                    if (k >= 0 && _host.BotThrowsVisible && seat.Alive && !seat.Incapacitated && !bot.Parachuting && bot.Gear[k].Left != 0
                        && unchecked((int)(now - bot.Gear[k].ReadyAt)) >= 0)
                    {
                        bot.LauncherSlot = bot.Gear[k].ItemSlot;
                        bot.LauncherRaisedAt = now;
                        bot.LauncherUntil = now + 6000;
                        bot.LauncherFired = false;
                        bot.HandSlot = bot.LauncherSlot;
                        bot.BusyUntil = bot.LauncherUntil;
                    }
                    continue;
                }
                if (throwing)
                {
                    hand = BotMath.ToMag(bot.Position, bot.Height + 1.5f);
                    target = BotMath.ToMag(new Vector2(command.X, command.Y), command.Z);
                }
                revive = patient is not null && patient != seat && patient.Incapacitated && spec?.Effects?.Contains("revive") == true;
                bool heal = patient is not null && patient.Alive && !patient.Incapacitated && spec?.Effects?.Contains("heal") == true
                    && (patient == seat || spec.Use == "ally");
                string? refused = !seat.Alive || seat.Incapacitated || bot.Parachuting ? "not able"
                    : k < 0 ? "not carried"
                    : bot.Gear[k].Left == 0 ? "none left"
                    : unchecked((int)(now - bot.Gear[k].ReadyAt)) < 0 ? "cooling down"
                    : unchecked((int)(now - bot.BusyUntil)) < 0 ? "hands busy"
                    : throwing && !_host.BotThrowsVisible ? "throws wait for projectiles other consoles can see (MagSettings.ReplicateProjectiles, E0b)"
                    : !(revive || heal || throwing) ? "not built yet, or no one to use it on"
                    : !throwing && patient != seat && patient!.Team != seat.Team ? "not a teammate"
                    : !throwing && patient != seat && !InReach(bot, patient!, spec!) ? "out of reach or out of sight"
                    : null;
                if (refused is not null)
                {
                    Log.Debug("[mag/bots] game {Game}: {Name}'s use of item {Item} refused: {Reason}", _game.Id, seat.AccountName, command.Id, refused);
                    continue;
                }
                item = bot.Gear[k];
                if (item.Left > 0)
                    item.Left--;
                item.ReadyAt = now + (uint)(item.Spec.CooldownS * 1000);
                bot.Gear[k] = item;
                bot.BusyUntil = now + (uint)(Math.Max(item.Spec.UseS, 0.3f) * 1000);
                bot.HandSlot = item.ItemSlot;
            }
            if (throwing)
                _host.BotThrow(seat, item.ItemSlot, hand, target);
            else if (revive)
                _host.BotRevive(seat, patient!);
            else
                _host.BotHeal(seat, patient!, item.ItemSlot);
        }
    }

    private void DoLaunches()
    {
        (Bot Bot, byte Slot, Vector3 Hand, Vector3 Along)[] launches;
        lock (_gate)
        {
            if (_launches.Count == 0)
                return;
            launches = [.. _launches];
            _launches.Clear();
        }
        foreach ((Bot bot, byte slot, Vector3 hand, Vector3 along) in launches)
            _host.BotLaunch(bot.Seat, slot, hand, along);
    }

    private void DoRepairs()
    {
        (Bot Bot, ObjectiveRun Run)[] uses;
        (Bot Bot, VehicleRun Vehicle)[] vehicles;
        lock (_gate)
        {
            if (_repairUses.Count == 0 && _vehicleRepairs.Count == 0)
                return;
            uses = [.. _repairUses];
            _repairUses.Clear();
            vehicles = [.. _vehicleRepairs];
            _vehicleRepairs.Clear();
        }
        foreach ((Bot bot, ObjectiveRun run) in uses)
            _host.BotRepair(bot.Seat, run);
        foreach ((Bot bot, VehicleRun vehicle) in vehicles)
            _host.BotRepairVehicle(bot.Seat, vehicle);
    }

    /// <summary>
    /// What the server does not check for a heal or a revive and a person's
    /// client does: the patient within the kit's reach (+0.5 m for the two
    /// bodies' sizes [guess]) and in sight (MAG wants sight [wiki]).
    /// </summary>
    private bool InReach(Bot bot, MagReservation patient, ItemSpec spec)
    {
        if (patient.Position is not { } at)
            return false;
        Vector3 p = BotMath.ToBrain(at);
        if (Vector2.Distance(bot.Position, new Vector2(p.X, p.Y)) > MathF.Max(1f, spec.ReachM) + 0.5f)
            return false;
        Vector3 eye = new(bot.Position, bot.Height + EyeHeight);
        return _map.LineOfSight(eye, p + new Vector3(0, 0, patient.Incapacitated ? 0.3f : 1.2f));
    }

    /// <summary>The server respawned the bot's character: put its body there.</summary>
    private void Spawned(Bot bot)
    {
        MagReservation seat = bot.Seat;
        if (seat.Position is not { } position)
            return;
        Vector3 at = BotMath.ToBrain(position);
        // At a bunker with no seat left (12; a wave can bring more): not at the point, which is inside the bunker,
        // solid on the map since 2026-12-05, but out at one of its dismount points, as a seated one gets out.
        if (_host.BotSeatOf(seat) is null && BunkerExit(seat.SpawnPoint) is { } exit)
            at = BotMath.ToBrain(exit);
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
        bot.LauncherSlot = -1;
        Equip(bot);
        // Spawned at a bunker: the server put it in the bunker's last free seat (SpawnInVehicle), as it does a person.
        bot.Motion = null;
        bot.Vehicle = null;
        bot.VehicleSeat = -1;
        if (_host.BotSeatOf(seat) is { } inside)
            Mounted(bot, inside.Vehicle, inside.Seat);
    }

    /// <summary>
    /// The body has a bot in a seat: where it sits, which mode that is, and
    /// for a gun its turret, numbers and spread (the turret weapon's, from
    /// weapons.lua). The aim starts where the bot was looking, inside the arc.
    /// </summary>
    private void Mounted(Bot bot, VehicleRun vehicle, int seat)
    {
        bot.Vehicle = vehicle;
        bot.VehicleSeat = seat;
        bot.Mode = BotTurret.ModeOf(vehicle.Model.Data, seat);
        bot.Turret = vehicle.TurretAt(seat);
        bot.TurretData = BotTurret.TurretOf(vehicle.Model.Data, seat);
        bot.Heat = bot.LockedFor = 0;
        bot.SinceGunShot = 100f;
        bot.GunSpreadNow = 0;
        bot.GunRounds = 250;
        bot.SentGunRounds = -1;
        bot.SentGunYaw = bot.SentGunPitch = float.NaN;
        bot.Velocity = default;
        bot.FallSpeed = 0;
        bot.Parachuting = false;
        bot.Held = 0;
        bot.GunYaw = bot.Yaw;
        bot.GunPitch = Math.Clamp(bot.Pitch, GunPitchLo(bot), GunPitchHi(bot));
        PlaceSeated(bot);
        KeepInArc(bot);
        bot.Motion = bot.Mode == ControlMode.Drive ? TakeWheel(vehicle) : null; // BotGame.Drive.cs
        string? weapon = bot.TurretData?.Weapon1;
        bot.GunSpread = _spreads?.Find(weapon) ?? WeaponSpread.Rifle;
        PlaceSeated(bot);
    }

    private static float GunPitchLo(Bot bot) => bot.TurretData is { } t ? BotTurret.PitchDeg(t)[0] * MathF.PI / 180f : -1.3f;
    private static float GunPitchHi(Bot bot) => bot.TurretData is { } t ? BotTurret.PitchDeg(t)[1] * MathF.PI / 180f : 1.3f;

    /// <summary>
    /// A seated bot is where its vehicle is, a gunner's eye at the gun: a
    /// gunport's at its own place on the vehicle (SeatPosOffset, turned with
    /// it [data]), else at the vehicle's middle [guess: the main gun's place
    /// on the model isn't read].
    /// </summary>
    private static void PlaceSeated(Bot bot)
    {
        VehicleRun vehicle = bot.Vehicle!;
        SpawnPosition at;
        Vector3 velocity;
        Quaternion rotation;
        lock (vehicle)
        {
            at = vehicle.Position;
            velocity = BotMath.ToBrain(vehicle.Velocity);
            rotation = vehicle.Rotation;
        }
        Vector3 offset = (uint)bot.VehicleSeat < (uint)vehicle.Model.Data.Seats.Count && BotTurret.SeatOffset(vehicle.Model.Data.Seats[bot.VehicleSeat]) is { } o
            ? Vector3.Transform(o, rotation) : default;
        Vector3 p = BotMath.ToBrain(at.ToVector() + offset);
        bot.Position = new Vector2(p.X, p.Y);
        // Going where the vehicle goes: the brain leads its aim by it (a moving gun's targets slide across the view).
        bot.Velocity = new Vector2(velocity.X, velocity.Y);
        float eye = offset != default ? BotTurret.GunportEye : vehicle.Model.Data.IsStationary ? BotTurret.EmplacementEye : BotTurret.GroundEye;
        bot.Height = p.Z + eye - EyeHeight;
    }

    /// <summary>A gunport's facing (SeatYawOffset, MAG degrees), 0 for any other seat.</summary>
    private static float SeatFacing(Bot bot) =>
        bot.Vehicle is { } v && (uint)bot.VehicleSeat < (uint)v.Model.Data.Seats.Count ? v.Model.Data.Seats[bot.VehicleSeat].SeatYawOffset ?? 0 : 0;

    /// <summary>A gunport's gun stays inside its yaw arc as the vehicle turns (the turret's yaw limits about the port's facing [data]).</summary>
    private static void KeepInArc(Bot bot)
    {
        if (bot.TurretData is not { } turret || bot.Vehicle is not { } vehicle || (uint)bot.VehicleSeat >= (uint)vehicle.Model.Data.Seats.Count
            || BotTurret.YawArcDeg(turret, vehicle.Model.Data.Seats[bot.VehicleSeat]) is not [float lo, float hi])
            return;
        Quaternion rotation;
        lock (vehicle)
            rotation = vehicle.Rotation;
        float facing = BotTurret.BrainYaw(rotation);
        float rel = BotMath.Wrap(bot.GunYaw - facing);
        bot.GunYaw = BotMath.Wrap(facing + Math.Clamp(rel, lo * MathF.PI / 180f, hi * MathF.PI / 180f));
    }

    /// <summary>
    /// One tick of a seated bot: a gun turns by the turret's look curve inside
    /// its pitch arc and fires by its own numbers and heat; a rider only looks.
    /// The character's own fields stay as the vehicle had them; the turret's
    /// aim goes to the clients in <see cref="Replicate"/>.
    /// </summary>
    private void Seated(Bot bot)
    {
        MagReservation seat = bot.Seat;
        if (bot.Mode == ControlMode.Drive)
            Drive(bot); // BotGame.Drive.cs: the server moves the vehicle
        PlaceSeated(bot);
        if (bot.Mode == ControlMode.Turret)
        {
            LookSpec look = BotTurret.Look;
            bot.GunYaw = BotMath.Wrap(bot.GunYaw - BotMath.StickCurve(bot.LookX, look.Deadzone, look.CurveExponent) * look.MaxTurnDegS * MathF.PI / 180f * Dt);
            bot.GunPitch = Math.Clamp(bot.GunPitch + BotMath.StickCurve(bot.LookY, look.Deadzone, look.CurveExponent) * look.MaxPitchDegS * MathF.PI / 180f * Dt,
                GunPitchLo(bot), GunPitchHi(bot));
            KeepInArc(bot);
            bot.Yaw = bot.GunYaw;
            bot.Pitch = bot.GunPitch;
            GunWeapon(bot);
        }
        else
            Turn(bot);
        seat.Position = BotMath.ToMag(bot.Position, bot.Height);
        seat.Yaw = BotMath.MagYaw(bot.Yaw);
        seat.Pitch = BotMath.MagPitch(bot.Pitch);
    }

    /// <summary>The gun's trigger: its refire, heat and spread (weapons.lua, the turret's .zpr); rounds never run out (infinite_ammo [data]).</summary>
    private void GunWeapon(Bot bot)
    {
        bot.FireCooldown -= Dt;
        bot.SinceGunShot += Dt;
        bot.GunSpreadNow = bot.GunSpread.Settle(bot.GunSpreadNow, 0, Dt);
        if (bot.TurretData is not { } turret || bot.Turret is not { } run)
            return;
        if (!BotTurret.CanFire(ref bot.Heat, ref bot.LockedFor, bot.SinceGunShot, bot.GunSpread.RefireTime, turret, Dt))
            return;
        if ((bot.Held & BitFire) == 0 || bot.FireCooldown > 0)
            return;
        bot.FireCooldown = bot.GunSpread.RefireTime;
        bot.SinceGunShot = 0;
        if (BotTurret.Fired(ref bot.Heat, ref bot.LockedFor, turret))
            Log.Debug("[mag/bots] game {Game}: {Bot}'s gun overheated", _game.Id, bot.Seat.AccountName);
        bot.GunRounds = bot.GunRounds <= 1 ? 250 : bot.GunRounds - 1; // the count the clients see run down, refilled at once [guess]
        Vector2 off = bot.GunSpread.Scatter(bot.GunSpreadNow, (float)_random.NextDouble(), (float)_random.NextDouble());
        bot.GunSpreadNow = bot.GunSpread.Fired(bot.GunSpreadNow);
        Shoot(bot, bot.GunYaw + off.X, bot.GunPitch + off.Y, BotTurret.Range, run.Items.Count > 0 ? run.Items[0] : null);
    }

    /// <summary>
    /// Seat commands (BotBrain's "seat"): get in (in reach of the vehicle, by
    /// the game's own mount rules), change seats, or get out, as a person's
    /// NetMessageMountSeat and NetMessageDisMountSeat. A refusal is silent.
    /// </summary>
    private void DoSeats()
    {
        (Bot Bot, CommandRecord Command)[] asks;
        lock (_gate)
        {
            if (_seatAsks.Count == 0)
                return;
            asks = [.. _seatAsks];
            _seatAsks.Clear();
        }
        IReadOnlyList<VehicleRun> vehicles = _host.BotVehicles(_game);
        foreach ((Bot bot, CommandRecord command) in asks)
        {
            MagReservation seat = bot.Seat;
            if (!seat.Alive || seat.Incapacitated)
                continue;
            if (command.TargetEntity == 0)
            {
                if (_host.BotDismount(seat) is not { } at)
                    continue;
                lock (_gate)
                    OnFoot(bot, at);
                continue;
            }
            int index = (int)(command.TargetEntity - BotTurret.VehicleIdBase);
            if (index < 0 || index >= vehicles.Count)
                continue;
            VehicleRun vehicle = vehicles[index];
            int place;
            lock (vehicle)
                place = float.IsNaN(command.X) ? FreeSeat(vehicle, command.Y == SeatCommand.AnyGunner) : (int)command.X;
            if (place < 0)
                continue;
            if (bot.Vehicle is null)
            {
                // In reach, as a person must be at the vehicle's prompt [guess: the reach].
                Vector3 at;
                lock (vehicle)
                    at = BotMath.ToBrain(vehicle.Position.ToVector());
                float reach = vehicle.Model.Data.IsStationary ? BotTurret.EmplacementReach : BotTurret.GroundReach;
                // A fixed gun up on a structure (a bunker's, 4.5 m up) from the ground beside it, as its repairs (2026-12-05).
                float up = vehicle.Model.Data.IsStationary ? EmplacementRepairHeight : 4f;
                if (Vector2.Distance(bot.Position, new Vector2(at.X, at.Y)) > reach + 0.5f || MathF.Abs(bot.Height - at.Z) > up)
                    continue;
            }
            else if (bot.Vehicle != vehicle)
                continue;
            if (!_host.BotMount(seat, vehicle, place))
                continue;
            lock (_gate)
                Mounted(bot, vehicle, place);
        }
    }

    /// <summary>The first free seat of a kind: a gun a bot can work, or a passenger's.</summary>
    private static int FreeSeat(VehicleRun vehicle, bool gunner)
    {
        for (int seat = 0; seat < vehicle.Model.Data.Seats.Count; seat++)
        {
            VehicleSeatData data = vehicle.Model.Data.Seats[seat];
            bool fits = gunner ? BotTurret.ModeOf(vehicle.Model.Data, seat) == ControlMode.Turret && vehicle.TurretAt(seat) is not null
                : !data.IsDriver && !data.IsGunner;
            if (fits && !vehicle.Occupants.Any(o => vehicle.SeatOf(o) == seat))
                return seat;
        }
        return -1;
    }

    /// <summary>Out of the seat, standing where the server put it, on the floor there.</summary>
    private void OnFoot(Bot bot, SpawnPosition at)
    {
        bot.Motion = null;
        bot.Vehicle = null;
        bot.VehicleSeat = -1;
        bot.Turret = null;
        bot.TurretData = null;
        bot.Mode = ControlMode.FootShooter;
        Vector3 p = BotMath.ToBrain(at.ToVector());
        Vector2 ground = new(p.X, p.Y);
        bot.Polygon = 0;
        if (_map.Nav is { } nav && nav.Snap(p, 4f, out Vector3 floor))
        {
            ground = new Vector2(floor.X, floor.Y);
            p.Z = floor.Z;
        }
        else if (!_map.OnMesh)
            p.Z = _map.GroundAt(ground);
        bot.Position = ground;
        bot.Height = p.Z;
        bot.Velocity = default;
        bot.FallSpeed = 0;
        bot.Yaw = bot.GunYaw;
        bot.Pitch = 0;
        bot.SentState = _host.BotStateBasic; // the dismount told everyone Basic and the place
        bot.SentPosition = at;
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
        bool busy = unchecked((int)(_host.Now - bot.BusyUntil)) < 0;
        if (busy)
            magnitude = MathF.Min(magnitude, BusyWalk); // hands busy with an item: a slow walk at most [guess]
        if (magnitude >= 0.15f)
        {
            bot.Sprinting = !busy && (bot.Held & BitSprint) != 0 && bot.MoveY > 0.7f && magnitude > 0.8f && bot.ReloadTimer <= 0 && (bot.Held & BitFire) == 0;
            // Move with a Purpose (kCharModMovementSpeed +0.15) from a squad leader near (MagGameComponent.Leaders.cs).
            wanted = (right * stick.X + forward * stick.Y) / stick.Length() * magnitude * Speed(stick, bot.Sprinting)
                * (1 + bot.Seat.Perk("kCharModMovementSpeed"));
        }
        Vector2 change = wanted - bot.Velocity;
        float limit = 40f * Dt;
        if (change.Length() > limit)
            change *= limit / change.Length();
        bot.Velocity += change;

        Vector2 target = bot.Position + bot.Velocity * Dt;
        // Not out of its side's boundary: MAG kills a player who stays out (Boundaries); a step that would leave
        // stops there, and the brain's stuck check takes it another way.
        if (OutOfBounds(bot.Seat.Team, target) && !OutOfBounds(bot.Seat.Team, bot.Position))
        {
            target = bot.Position;
            bot.Velocity = default;
        }
        // Not into a vehicle's hull (2026-12-05: a bot stood inside a parked transport's container, unseen, and
        // shot the owner from it): it slides along the side, as along a wall.
        if (IntoVehicle(target) && !IntoVehicle(bot.Position))
        {
            Vector2 alongX = new(target.X, bot.Position.Y), alongY = new(bot.Position.X, target.Y);
            target = !IntoVehicle(alongX) ? alongX : !IntoVehicle(alongY) ? alongY : bot.Position;
            if (target == bot.Position)
                bot.Velocity = default;
        }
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

    /// <summary>
    /// The floor straight under a point in the air (<see cref="GridMap.LandingUnder"/>). A parachutist
    /// does not stop on collision with no walkable floor (a leaning tree trunk on Darien, 2026-11-24):
    /// the game's physics pushes a person off it, so the bot keeps falling to the first floor below.
    /// </summary>
    internal static bool LandingUnder(GridMap map, Vector3 at, out float height, out long polygon) => map.LandingUnder(at, out height, out polygon);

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
        if (Launcher(bot))
            return; // the launcher is up: no rifle
        if (unchecked((int)(_host.Now - bot.BusyUntil)) < 0)
            return; // hands busy with an item: no firing, no reloading
        if (bot.ReloadTimer > 0)
        {
            bot.ReloadTimer -= Dt;
            if (bot.ReloadTimer <= 0)
                bot.Ammo = Magazine;
            return;
        }
        if ((bot.Held & BitReload) != 0 && bot.Ammo < Magazine)
        {
            bot.ReloadTimer = 2.4f * MathF.Max(0.5f, 1 + bot.Seat.Perk("kCharModReloadTime")); // Rapid Fire (-0.1) from a squad leader near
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
        Shoot(bot, yaw, pitch, 200f, null);
        // Recoil: the muzzle climbs and wanders, and the bot has to pull it back like anyone.
        bot.Pitch += 0.006f;
        bot.Yaw += Gaussian() * 0.003f;
    }

    /// <summary>
    /// One bullet from the bot's eye along a direction, stopped by the
    /// level's collision: the first enemy in its way is hit, with the gun in
    /// hand or the turret weapon it fires (<paramref name="turretItem"/>).
    /// </summary>
    /// <summary>A ground vehicle's hull for a bot's bullet: a ball this far above its position, this wide, metres [guess].</summary>
    private const float VehicleHullMiddle = 1.4f, VehicleHullRadius = 2.2f;

    private void Shoot(Bot bot, float yaw, float pitch, float range, int? turretItem)
    {
        Vector3 aim = new(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch));
        Vector3 eye = new(bot.Position, bot.Height + EyeHeight);
        float reach = _map.Mesh?.Raycast(eye, aim, range) ?? range;

        MagReservation? hit = null;
        foreach (MagReservation other in _game.Seats)
        {
            if (ReferenceEquals(other, bot.Seat) || !other.Alive || !other.CharacterCreated || other.Team == bot.Seat.Team || other.Position is not { } position)
                continue;
            if (_riding.Contains(other.CharacterIndex))
                continue; // inside a vehicle: out of a bullet's reach [guess]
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
            if (distance >= reach || height < (_atGuns.Contains(other.CharacterIndex) ? BodyHeight - GunnerExposed : 0) || height > BodyHeight)
                continue;
            reach = distance;
            hit = other;
        }
        // The other side's vehicles stop the bullet too (as a person's client reports a hit on one): the
        // hull as a ball about its middle, its hit size [guess: the hull is in the model, which isn't read].
        VehicleRun? struck = null;
        foreach (VehicleRun vehicle in _host.BotVehicles(_game))
        {
            Vector3 centre;
            float radius;
            lock (vehicle)
            {
                if (vehicle.Destroyed || vehicle.Team == bot.Seat.Team || ReferenceEquals(vehicle, bot.Vehicle))
                    continue;
                centre = BotMath.ToBrain(vehicle.Position.ToVector()) + new Vector3(0, 0, VehicleHullMiddle);
                radius = vehicle.Model.Data.IsStationary ? vehicle.HitRadius : VehicleHullRadius;
            }
            Vector3 toCentre = centre - eye;
            float along = Vector3.Dot(toCentre, aim);
            if (along <= 0 || along >= reach)
                continue;
            float miss = (toCentre - aim * along).LengthSquared();
            if (miss > radius * radius)
                continue;
            float entry = along - MathF.Sqrt(radius * radius - miss);
            if (entry >= reach)
                continue;
            reach = MathF.Max(0, entry);
            struck = vehicle;
            hit = null;
        }
        _events.Add(new EventRecord { Kind = EventKind.Shot, A = EntityId(bot.Seat), X = bot.Position.X, Y = bot.Position.Y, Z = eye.Z });
        if (struck is not null)
            _host.BotShotVehicle(bot.Seat, struck, turretItem);
        else if (hit is not null)
            _host.BotShot(bot.Seat, hit, turretItem);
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
        // Vehicles and who sits where (BotTurret): the vehicles as entities, a seat per character.
        Dictionary<ushort, (uint Vehicle, int Index, int Seat)> aboard = FillVehicles(frame);
        _aboard.Clear();
        _aboard.UnionWith(aboard.Keys);
        _riding.Clear();
        _atGuns.Clear();

        foreach (MagReservation seat in seats)
        {
            if (!seat.CharacterCreated)
                continue;
            bool alive = seat.Alive && !seat.Incapacitated;
            EntityFlags flags = alive ? EntityFlags.Alive : EntityFlags.None;
            if (seat.Incapacitated)
                flags |= EntityFlags.Downed;
            EntityRecord record = new() { Id = EntityId(seat), Kind = EntityKind.Player, Team = (byte)seat.Team, HeldItem = 1, Seat = 255 };
            if (aboard.TryGetValue(seat.CharacterIndex, out var place))
            {
                flags |= EntityFlags.InSeat;
                record.Parent = place.Vehicle;
                record.Seat = (byte)place.Seat;
                VehicleRun vehicle = _host.BotVehicles(_game)[place.Index];
                // Inside: a passenger, and a ground vehicle's driver and gunner (BotTurret, shielded seats).
                if (!vehicle.Model.Data.IsStationary || (BotTurret.ModeOf(vehicle.Model.Data, place.Seat) != ControlMode.Turret && !vehicle.Model.Data.Seats[place.Seat].IsDriver))
                    _riding.Add(seat.CharacterIndex);
                else if (vehicle.Model.Data.Seats[place.Seat].IsGunner)
                    _atGuns.Add(seat.CharacterIndex);
            }
            SeatEvent(seat, record.Parent, record.Seat);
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
                bool gun = bot.Vehicle is not null && bot.Mode == ControlMode.Turret;
                ControlMode mode = bot.Vehicle is null ? ControlMode.FootShooter : bot.Mode;
                frame.Agents[frame.AgentCount++] = new AgentRecord
                {
                    Slot = (ushort)bot.Slot,
                    Entity = record.Id,
                    ControlMode = mode,
                    // At a gun: rounds never run out, and the cooldown bytes are its heat (BotBrain's turret mode).
                    AmmoInMag = gun ? TurretHeat.Unlimited : (ushort)bot.Ammo,
                    AmmoReserve = 999,
                    Cooldowns = gun ? BotTurret.HeatByte(bot.Heat, bot.LockedFor) : Cooldowns(bot, now),
                };
                if (mode != bot.SentMode)
                {
                    bot.SentMode = mode;
                    _events.Add(new EventRecord { Kind = EventKind.ControlMode, A = record.Id, B = (uint)mode, C = mode == ControlMode.FootShooter ? record.Id : record.Parent });
                }
            }
            else
            {
                flags |= EntityFlags.Human;
                if (seat.Position is not { } position)
                    continue; // not spawned yet: nowhere to be
                Vector3 at = BotMath.ToBrain(position);
                if (record.Parent != 0)
                {
                    // Aboard: where the vehicle is, which its driver's client keeps up to date.
                    VehicleRun vehicle = _host.BotVehicles(_game)[(int)(record.Parent - BotTurret.VehicleIdBase)];
                    lock (vehicle)
                        at = BotMath.ToBrain(vehicle.Position.ToVector());
                }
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
            // The vehicles went in first: with 256 players (Domination) the frame's first 256 are not enough.
            if (frame.EntityCount == frame.Entities.Length)
                Array.Resize(ref frame.Entities, frame.EntityCount * 2);
            frame.Entities[frame.EntityCount++] = record;
        }

        // Gear on the ground (WO-v2-equipment): grenades with their fuse running, at the point they go off, and clouds.
        if (_data is not null)
        {
            foreach (PendingGrenade grenade in _game.Grenades)
            {
                if (BotGear.ManifestIdOfAmmo(grenade.Ammo.Id, _data.Items) is not { } item)
                    continue;
                Vector3 at = BotMath.ToBrain(grenade.Position);
                if (frame.EntityCount == frame.Entities.Length)
                    Array.Resize(ref frame.Entities, frame.EntityCount * 2);
                frame.Entities[frame.EntityCount++] = new EntityRecord
                {
                    Id = 0x40000000u | (grenade.ThrownAt & 0xFFFFF) << 8 | (uint)(grenade.Thrower.CharacterIndex & 0xFF), Kind = EntityKind.Projectile,
                    Team = (byte)grenade.Thrower.Team, Flags = EntityFlags.Alive, X = at.X, Y = at.Y, Z = at.Z, HeldItem = (ushort)item,
                    Parent = EntityId(grenade.Thrower), Health = 255,
                };
            }
            _clouds.RemoveAll(c => unchecked((int)(now - c.Until)) >= 0);
            foreach ((uint id, Vector3 at, int item, int team, _) in _clouds)
            {
                if (frame.EntityCount == frame.Entities.Length)
                    Array.Resize(ref frame.Entities, frame.EntityCount * 2);
                frame.Entities[frame.EntityCount++] = new EntityRecord { Id = id, Kind = EntityKind.Deployable, Team = (byte)team, Flags = EntityFlags.Alive,
                    X = at.X, Y = at.Y, Z = at.Z, HeldItem = (ushort)item, Health = 255 };
            }
        }
        _objectives?.Poll(now, _events);
        batch.Tick = _tick;
        batch.Count = 0;
        foreach (EventRecord e in _events)
            batch.Add(e);
        _events.Clear();
    }

    /// <summary>
    /// The game's vehicles as entities (kind vehicle, the class as their
    /// appearance, id <see cref="BotTurret.VehicleIdBase"/> plus their place in
    /// the list), and who sits in which seat of each.
    /// </summary>
    private Dictionary<ushort, (uint Vehicle, int Index, int Seat)> FillVehicles(ObserveFrame frame)
    {
        Dictionary<ushort, (uint, int, int)> aboard = [];
        IReadOnlyList<VehicleRun> vehicles = _host.BotVehicles(_game);
        for (int i = 0; i < vehicles.Count; i++)
        {
            VehicleRun vehicle = vehicles[i];
            int kind = _guns.ClassOf(vehicle.Model);
            if (kind < 0)
                continue;
            uint id = BotTurret.VehicleIdBase + (uint)i;
            SpawnPosition at;
            Quaternion rotation;
            bool alive;
            float health;
            lock (vehicle)
            {
                at = vehicle.Position;
                rotation = vehicle.Rotation;
                alive = !vehicle.Destroyed && !vehicle.Returning;
                health = vehicle.Health;
                foreach (ushort character in vehicle.Occupants)
                    if (vehicle.SeatOf(character) is { } seat)
                        aboard[character] = (id, i, seat);
            }
            Vector3 p = BotMath.ToBrain(at.ToVector());
            Vector2 velocity = VehicleVelocity(id, p);
            float max = vehicle.Model.Data.MaxHitpoints ?? 0;
            if (frame.EntityCount == frame.Entities.Length)
                Array.Resize(ref frame.Entities, frame.EntityCount * 2);
            frame.Entities[frame.EntityCount++] = new EntityRecord
            {
                Id = id, Kind = EntityKind.Vehicle, Team = (byte)vehicle.Team, Flags = alive ? EntityFlags.Alive : EntityFlags.None,
                X = p.X, Y = p.Y, Z = p.Z, Vx = velocity.X, Vy = velocity.Y, Yaw = BotTurret.BrainYaw(rotation),
                Appearance = (ushort)kind, Health = (byte)(max > 0 ? Math.Clamp(health / max * 254, 0, 254) : 255), Seat = 255,
            };
        }
        return aboard;
    }

    private readonly Dictionary<uint, (Vector3 At, uint Time, Vector2 Velocity)> _vehicleMotion = [];

    /// <summary>A vehicle's speed, from where its driver's client last put it (the server has no vehicle physics).</summary>
    private Vector2 VehicleVelocity(uint id, Vector3 at)
    {
        uint now = _host.Now;
        if (!_vehicleMotion.TryGetValue(id, out var last) || last.At == at)
        {
            Vector2 held = _vehicleMotion.TryGetValue(id, out last) && unchecked((int)(now - last.Time)) < 400 ? last.Velocity : default;
            if (!_vehicleMotion.ContainsKey(id))
                _vehicleMotion[id] = (at, now, default);
            return held;
        }
        float dt = unchecked((int)(now - last.Time)) / 1000f;
        Vector2 velocity = dt is > 0.02f and < 1f ? new Vector2(at.X - last.At.X, at.Y - last.At.Y) / dt : default;
        if (velocity.Length() > 40f)
            velocity = default; // a respawn, not driving
        _vehicleMotion[id] = (at, now, velocity);
        return velocity;
    }

    /// <summary>A seat_change event when a character's vehicle or seat changed since the last tick (BotBrain's seat_change: A the player, B the vehicle or 0, C the seat or 255).</summary>
    private void SeatEvent(MagReservation seat, uint vehicle, byte place)
    {
        (uint, byte) now = (vehicle, place);
        if (_seatsSeen.TryGetValue(seat.CharacterIndex, out var before) ? before == now : vehicle == 0)
            return;
        _seatsSeen[seat.CharacterIndex] = now;
        _events.Add(new EventRecord { Kind = EventKind.SeatChange, A = EntityId(seat), B = vehicle, C = place });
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
                if (bot.Vehicle is not null)
                {
                    // In a seat: the character is Mounted (sent when it took the seat) and goes with the
                    // vehicle; only a gun's aim and rounds go out, on the turret (BotTurret).
                    if (bot.Mode == ControlMode.Turret && bot.Turret is { } run && GunFields(bot) is { Count: > 0 } aim)
                        _aims.Add((run, aim));
                    continue;
                }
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
        (TurretRun Run, Dictionary<int, Action<FieldWriter>> Values)[] aims;
        lock (_gate)
        {
            aims = [.. _aims];
            _aims.Clear();
        }
        foreach ((TurretRun run, Dictionary<int, Action<FieldWriter>> values) in aims)
            _host.BotAimTurret(_game, run, values);
    }

    /// <summary>
    /// The turret's fields a gunner's client reports: the yaw and pitch
    /// floats (<see cref="BotTurret.MagYaw"/>, [guess] at their meaning) and,
    /// as it fires, its first NetInventoryItem with the rounds running down,
    /// as a character's gun is reported [guess for a turret]. Only what changed.
    /// </summary>
    private Dictionary<int, Action<FieldWriter>>? GunFields(Bot bot)
    {
        if (_host.BotTurretLayout is not { } layout || bot.Vehicle is not { } vehicle)
            return null;
        Dictionary<int, Action<FieldWriter>> values = [];
        Quaternion rotation;
        lock (vehicle)
            rotation = vehicle.Rotation;
        float yaw = BotTurret.MagYaw(bot.GunYaw, BotTurret.BrainYaw(rotation), SeatFacing(bot)), pitch = BotTurret.MagPitch(bot.GunPitch);
        if (float.IsNaN(bot.SentGunYaw) || MathF.Abs(BotMath.Wrap(yaw - bot.SentGunYaw)) > 0.005f)
        {
            bot.SentGunYaw = yaw;
            values[layout.Yaw] = f => f.Value(w => BotTurret.WriteSigned(w, yaw, 3, 7));
        }
        if (float.IsNaN(bot.SentGunPitch) || MathF.Abs(pitch - bot.SentGunPitch) > 0.005f)
        {
            bot.SentGunPitch = pitch;
            values[layout.Pitch] = f => f.Value(w => BotTurret.WriteSigned(w, pitch, 1, 8));
        }
        int held = layout.Fields.FirstOrDefault(f => f.Type == "NetInventoryItem")?.Index ?? -1;
        if (held >= 0 && bot.GunRounds != bot.SentGunRounds)
        {
            bot.SentGunRounds = bot.GunRounds;
            NetInventoryItem rounds = new(1, 0, 0, (byte)Math.Min(255, bot.GunRounds), false);
            values[held] = f => f.Value(rounds.Write);
        }
        return values;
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
            bot.SentHandSlot = -1;
            if (carried.Items.Length > 4 && carried.Items[4] != MagLoadout.Empty)
            {
                NetInventoryItem gear = new(inventory, 4, 0, 1, false);
                fields[second] = f => f.Value(gear.Write);
            }
            if (second + 1 < layout.Count && layout.TypeOf(second + 1) == "bool")
                fields[second + 1] = f => f.Bool(true);
        }
        // Gear in hand (WO-v2-equipment): while an item is in use, the
        // selected gear is that item and the flag after it puts it in the
        // hand, as a person's client reports switching to it (live
        // 2026-11-01: each client saw the other switch to every inventory
        // item); then back to the gun.
        if (bot.HandSlot != bot.SentHandSlot && second + 1 < layout.Count && layout.TypeOf(second + 1) == "bool")
        {
            bot.SentHandSlot = bot.HandSlot;
            if (bot.HandSlot >= 0)
            {
                int left = bot.Gear.FirstOrDefault(g => g.ItemSlot == bot.HandSlot).Left;
                NetInventoryItem gear = new(inventory, (byte)bot.HandSlot, 0, (byte)Math.Clamp(left < 0 ? 1 : left, 0, 255), false);
                fields[second] = f => f.Value(gear.Write);
            }
            bool gun = bot.HandSlot < 0;
            fields[second + 1] = f => f.Bool(gun);
        }
    }

    /// <summary>Smoke and gas clouds the brain is told about (the server does not model them): where (brain space), the item, whose, until when.</summary>
    private readonly List<(uint Id, Vector3 At, int Item, int Team, uint Until)> _clouds = [];
    private uint _nextCloudId = 0x50000000;

    /// <summary>
    /// Something went off, a person's or a bot's (WO-v2-equipment): an
    /// explosion event naming the thrower and the item (a flash blinds in
    /// the brain), and for smoke and gas a cloud for the item's duration, so
    /// bots respect a person's smoke even though other people cannot see it
    /// yet (E0b).
    /// </summary>
    public void OnExplosion(Vector3 magAt, ProjectileAmmo ammo, MagReservation thrower)
    {
        if (_data is null || BotGear.ManifestIdOfAmmo(ammo.Id, _data.Items) is not { } item)
            return;
        Vector3 at = BotMath.ToBrain(magAt);
        lock (_gate)
        {
            _events.Add(new EventRecord { Kind = EventKind.Explosion, A = EntityId(thrower), C = (uint)item, X = at.X, Y = at.Y, Z = at.Z,
                Value = MathF.Max(ammo.FullDamageRadius, 1f) });
            if (item is BotGear.Smoke or BotGear.Gas)
                _clouds.Add((_nextCloudId++, at, item, thrower.Team, _host.Now + (uint)((ammo.Duration ?? 30) * 1000)));
        }
    }

    /// <summary>Someone was revived (a person's revive or a bot's): the brain hears it (A patient, B medic).</summary>
    public void OnRevived(MagReservation patient, MagReservation doctor)
    {
        lock (_gate)
            _events.Add(new EventRecord { Kind = EventKind.Revive, A = EntityId(patient), B = EntityId(doctor) });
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
    /// <summary>A vehicle took damage: the brain hears it as a damage event on the vehicle (its gunner weighs getting off).</summary>
    public void OnVehicleHurt(VehicleRun vehicle, MagReservation attacker, float damage)
    {
        int index = -1;
        IReadOnlyList<VehicleRun> vehicles = _host.BotVehicles(_game);
        for (int i = 0; i < vehicles.Count && index < 0; i++)
            if (ReferenceEquals(vehicles[i], vehicle))
                index = i;
        if (index < 0)
            return;
        lock (_gate)
            _events.Add(new EventRecord { Kind = EventKind.Damage, A = BotTurret.VehicleIdBase + (uint)index, B = EntityId(attacker), Value = damage });
    }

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
