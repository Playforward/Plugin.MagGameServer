using System.Net;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Transport;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Bots in a game: what the game server does for <see cref="BotGame"/>.
/// A bot is a seat like a player's (<see cref="MagReservation.IsBot"/>) with
/// no connection: its character is created, spawned, hurt and killed by the
/// same code as anyone's, and shown to the people in the game the same way
/// another player is.
/// </summary>
public sealed partial class MagGameComponent
{
    /// <summary>How many bots at most go in one update to a client (about 14 bytes each).</summary>
    private const int BotsPerUpdate = 16;

    private readonly Dictionary<uint, BotGame> _botGames = [];
    /// <summary>Map packages loaded, by folder and level. Concurrent: the in-process brain looks here from its own thread (<see cref="LoadedMaps"/>).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GridMap?> _botMaps = new();
    private BrainServer? _brain;
    private string? _brainRosterPath;
    private readonly BrainOptions _brainOptions = new() { Seed = (ulong)Environment.TickCount64 };
    private int _brainPort;
    private uint _botsRetryAt;

    internal uint Now => server.Now;
    internal CharacterFields BotFieldLayout => fieldsLayout;
    internal int BotStateBasic => data.PlayerStates.Basic;
    internal int BotStateSprint => data.PlayerStates.IdOf("Sprint");
    internal int BotStateParachuting => data.PlayerStates.IdOf("Parachuting");
    internal int BotStateJumpfall => data.PlayerStates.IdOf("Jumpfall");
    internal int BotStateProne => data.PlayerStates.IdOf("Prone");
    internal bool BotShowWeapons => settings.Bots.ShowWeapons;

    /// <summary>The game's objectives as the brain is to see them (<see cref="BotObjectives"/>).</summary>
    internal BotObjectives BotObjectivesFor(MagGame game) => new(game.GameType, game.ObjectivesWith(objectiveStates), objectiveStates,
        game.Level, VehiclesOf(game), actor => game.Seats.FirstOrDefault(s => s.CharacterIndex == actor)?.Team, LanesOf(game));

    /// <summary>A seat's squad's spawn points (the level's platoon objects).</summary>
    internal IReadOnlyList<SquadSpawnPoint> SquadSpawnPointsOf(MagReservation seat) => SquadSpawns.Of(seat.Level, seat.SquadIndex, types);

    /// <summary>Each objective's squads, for the brain (<see cref="BotObjectives.Lanes"/>).</summary>
    internal Dictionary<int, int[]> LanesOf(MagGame game) => BotObjectives.Lanes(game.Level, game.TeamCount, types);

    /// <summary>
    /// A bot holding interact at an objective: starts what a person's
    /// NetMessageObjectiveMessage would (<see cref="Objective"/>), activate if
    /// it may, else deactivate (undo the other side's hold, retake an uplink),
    /// under the same checks. False when it may do neither.
    /// </summary>
    internal bool BotWork(MagReservation bot, ObjectiveRun run)
    {
        bool activate;
        lock (run)
        {
            if (WhyNotActivate(bot, run) is null)
                activate = true;
            else if (WhyNotDeactivate(bot, run) is null)
                activate = false;
            else
                return false;
            if (!run.Start(activate, objectiveStates, bot.CharacterIndex, server.Now, DemolitionScale(bot, run)))
                return false;
        }
        Log.Information("{Tag}: bot {Account} starts to {Step} {Objective}", Tag, bot.AccountName, activate ? "activate" : "deactivate", run.Info);
        Changed(bot.Game, run, bot.AccountName);
        return true;
    }

    /// <summary>A bot let go of interact, walked off or died: its step ends as a person's release does.</summary>
    internal void BotLetGo(MagReservation bot, ObjectiveRun run)
    {
        bool released;
        lock (run)
            released = run.Actor == bot.CharacterIndex && run.Abandon(objectiveStates, server.Now);
        if (released)
            Changed(bot.Game, run, bot.AccountName);
    }

    /// <summary>
    /// Run with the spawn waves: gives bots to games that have a person in
    /// them (from the moment they connect, so the bots are there while they
    /// load) and a map package for their level, and takes them away once the
    /// last person has left. Each team is filled to <see cref="MagBotSettings.FillPerTeam"/>,
    /// or to the game type's team size with <see cref="MagBotSettings.FillToTeamSize"/>;
    /// BotGame keeps it there as people come and go.
    /// </summary>
    private void RunBots()
    {
        MagBotSettings bots = settings.Bots;
        try
        {
            lock (_botGames)
            {
                IReadOnlyList<MagGame> games = server.Games;
                foreach ((uint id, BotGame running) in _botGames.ToList())
                {
                    bool people = running.Game.Seats.Any(s => !s.IsBot && s.Connection is not null);
                    if (bots.Enabled && people && running.Running && games.Contains(running.Game))
                        continue;
                    Log.Information("{Tag}: game {Game}: taking its {Count} bots out ({Why})", Tag, id, running.Count,
                        !people ? "nobody left to play with" : !running.Running ? "they stopped" : "bots are off");
                    running.Dispose();
                    _botGames.Remove(id);
                }
                if (!bots.Enabled || unchecked((int)(server.Now - _botsRetryAt)) < 0)
                    return;
                foreach (MagGame game in games)
                {
                    if (game.Ended || _botGames.ContainsKey(game.Id) || !game.Seats.Any(s => !s.IsBot && s.Connection is not null))
                        continue;
                    if (MapFor(game.Level, bots) is not { } map)
                        continue;
                    (string host, int port) = BrainAddress(bots);
                    BotGame started = new(this, game, map);
                    int fill = bots.FillToTeamSize ? game.Rules.MaxPlayersPerTeam : Math.Min(bots.FillPerTeam, game.Rules.MaxPlayersPerTeam);
                    if (started.Start(host, port, fill, version))
                        _botGames[game.Id] = started;
                    else
                        _botsRetryAt = server.Now + 5000;
                }
            }
        }
        catch (Exception exception)
        {
            Log.Error(exception, "{Tag}: bots failed", Tag);
            _botsRetryAt = server.Now + 5000;
        }
    }

    /// <summary>The level's map package: the newest <c>&lt;level&gt;-*.bbmap</c> in the map folder, or null (said once) if there is none.</summary>
    private GridMap? MapFor(string level, MagBotSettings bots)
    {
        string folder = Path.GetFullPath(bots.MapDirectory);
        string key = Path.Combine(folder, level); // by folder too: a changed MapDirectory loads afresh
        if (_botMaps.TryGetValue(key, out GridMap? known))
            return known;
        GridMap? map = null;
        try
        {
            map = MapPackageResolver.LoadFromDirectory(folder, level + "-*.bbmap");
            if (map is null)
                Log.Warning("{Tag}: no map package for {Level} in {Folder}; games on it get no bots", Tag, level, folder);
            else
                Log.Information("{Tag}: map package loaded for {Level}: {Width} x {Height} cells", Tag, level, map.Width, map.Height);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.Warning("{Tag}: the map package for {Level} could not be read: {Error}", Tag, level, e.Message);
        }
        _botMaps[key] = map;
        return map;
    }

    /// <summary>Where the brain is: the configured service, or one started in this process on first use.</summary>
    private (string Host, int Port) BrainAddress(MagBotSettings bots)
    {
        if (!string.IsNullOrEmpty(bots.BrainHost))
            return (bots.BrainHost, bots.BrainPort);
        // Read again for every match, so a changed setting applies to the next one.
        _brainOptions.RecordDirectory = string.IsNullOrWhiteSpace(bots.RecordDirectory) ? null : Path.GetFullPath(bots.RecordDirectory);
        string? rosterPath = string.IsNullOrWhiteSpace(bots.RosterPath) ? null : Path.GetFullPath(bots.RosterPath);
        _brainOptions.RosterPath = rosterPath;
        if (_brain is not null && !string.Equals(rosterPath, _brainRosterPath, StringComparison.Ordinal))
        {
            _brain.Dispose();
            _brain = null;
        }
        if (_brain is null)
        {
            _brainRosterPath = rosterPath;
            // BotBrain's live inspector (off unless a port is set): watch games with bots as they are played.
            _brainOptions.InspectPort = bots.InspectPort > 0 ? bots.InspectPort : null;
            _brainOptions.InspectAddress = bots.InspectAddress switch
            {
                null or "" => IPAddress.Loopback,
                "any" or "*" => IPAddress.Any,
                string text => IPAddress.TryParse(text, out IPAddress? parsed) ? parsed : IPAddress.Loopback,
            };
            _brain = new BrainServer(new LoadedMaps(this), _brainOptions);
            _brain.Log += line => Log.Information("{Tag}: brain: {Line}", Tag, line);
            _brain.WorldClosed += world => Log.Information("{Tag}: brain: {Report}", Tag, world.Stats.Report(world.AgentCount, BotGame.TickHz));
            _brainPort = _brain.Start(IPAddress.Loopback, 0);
            Log.Information("{Tag}: bot brain started in this process on 127.0.0.1:{Port}", Tag, _brainPort);
        }
        return ("127.0.0.1", _brainPort);
    }

    /// <summary>
    /// The in-process brain's maps: the very packages the bodies loaded
    /// (<see cref="MapFor"/>), so each is in memory once, else whatever is in
    /// the map folder as it is set now (not as it was when the brain started).
    /// </summary>
    private sealed class LoadedMaps(MagGameComponent host) : IMapStore
    {
        public GridMap? Find(string id, string hash)
        {
            foreach (GridMap? map in host._botMaps.Values)
                if (map is not null && map.Id == id && map.Hash() == hash)
                    return map;
            return new DirectoryMapStore(Path.GetFullPath(host.settings.Bots.MapDirectory)).Find(id, hash);
        }
    }

    private BotGame? BotsOf(MagGame game)
    {
        lock (_botGames)
            return _botGames.GetValueOrDefault(game.Id);
    }

    /// <summary>
    /// The brain world serving a game's bots (the in-process brain numbers
    /// its worlds), for tests and tools. Null before the bots start, or with
    /// an external BrainHost — then there is no world of this process to
    /// number.
    /// </summary>
    internal int? BotWorldId(MagGame game)
    {
        lock (_botGames)
            return _botGames.TryGetValue(game.Id, out BotGame? body) ? body.WorldId : null;
    }

    /// <summary>
    /// The party id of one seated bot slot as reported over the wire (<c>SeatTake.PartyId</c>),
    /// or null when solo / not seated.
    /// </summary>
    internal int? BotPartyOf(MagGame game, int slot)
    {
        lock (_botGames)
            return _botGames.TryGetValue(game.Id, out BotGame? body) ? body.PartyOf(slot) : null;
    }

    internal IReadOnlyList<BotReservationParty> BotPartiesOf(MagGame game)
    {
        lock (_botGames)
            return _botGames.TryGetValue(game.Id, out BotGame? body) ? body.PartiesSnapshot() : [];
    }

    internal readonly record struct BotReservationParty(int Slot, int PartyId, MagReservation Seat);

    /// <summary>The seat a brain slot was taken under (a bot's seat), for tests and tools; null when the slot is not seated here.</summary>
    internal MagReservation? BotSeat(MagGame game, int slot)
    {
        lock (_botGames)
            return _botGames.TryGetValue(game.Id, out BotGame? body) ? body.SeatOf(slot) : null;
    }

    /// <summary>
    /// The squads the bot-seating searches for room, in order: the team's
    /// company's squads but the platoon's last one (<see cref="SeatBot"/>
    /// leaves that free for people), eight seats to each
    /// (SquadObject.MemberSlots).
    /// </summary>
    /// <summary><see cref="SquadSearch"/>, then the team's squads it leaves free for people: where an overfull squad's extra bots may go.</summary>
    internal IEnumerable<int> SquadSearchThenAll(int team, MagGame? game = null) =>
        SquadSearch(team, game).Concat(Enumerable.Range(team * types.SquadsPerCompany, types.SquadsPerCompany)).Distinct();

    internal IEnumerable<int> SquadSearch(int team, MagGame? game = null)
    {
        // A mode bigger than one platoon a side (Acquisition and Interdiction
        // 64, Domination 128) fills every platoon it has room for: each
        // platoon's squads but its last, platoon by platoon. One platoon is
        // the same search as before.
        int first = team * types.SquadsPerCompany, per = types.SquadsPerPlatoon;
        for (int platoon = 0; platoon < PlatoonsFor(game); platoon++)
            for (int squad = first + platoon * per; squad < first + platoon * per + per - 1; squad++)
                yield return squad;
    }

    /// <summary>How many platoons a side of this game fills: its team size over a platoon's eight-seat squads.</summary>
    internal int PlatoonsFor(MagGame? game) =>
        game is null ? 1 : PlatoonsFor(game.Rules.MaxPlayersPerTeam, types.SquadsPerPlatoon, types.PlatoonsPerCompany);

    internal static int PlatoonsFor(int playersPerTeam, int squadsPerPlatoon, int platoonsPerCompany)
    {
        int seats = squadsPerPlatoon * SquadObject.MemberSlots;
        return Math.Clamp((playersPerTeam + seats - 1) / seats, 1, platoonsPerCompany);
    }

    /// <summary>The squads a team's bots fill in order: <see cref="SquadSearch"/>'s, then each platoon's last squad (people's) when those are full.</summary>
    internal static List<int> SquadFillOrder(int team, int squadsPerCompany, int squadsPerPlatoon, int platoons)
    {
        int first = team * squadsPerCompany;
        List<int> order = [];
        for (int platoon = 0; platoon < platoons; platoon++)
            for (int squad = first + platoon * squadsPerPlatoon; squad < first + (platoon + 1) * squadsPerPlatoon - 1; squad++)
                order.Add(squad);
        for (int platoon = 0; platoon < platoons; platoon++)
            order.Add(first + (platoon + 1) * squadsPerPlatoon - 1);
        return order;
    }

    /// <summary>
    /// Seats a bot: its own soldier of the team's PMC (<see cref="BotSoldier"/>:
    /// the one this server saved after its last match, or a new one), in the
    /// first squad of its company with room, its character created (shown to
    /// the others by <see cref="ShowBot"/>). The <paramref name="accountId"/>
    /// the brain took the seat under names the soldier in the store; a new
    /// soldier's level is the game's reading of the seat's wire hints
    /// (<see cref="BotPersona"/>). What it buys and how it builds its five
    /// loadouts is then the brain's to say (<see cref="BotLoadoutState"/>,
    /// <see cref="ApplyBotLoadoutUpdate"/>) under MAG's rules.
    /// </summary>
    internal IBotPersonaSource PersonaSource => WireBotPersonaSource.Instance;

    internal MagReservation SeatBot(MagGame game, int team, string name, int number, string accountId, BotBrain.Protocol.SeatTake? seatTake = null)
    {
        MagSkillTable table = MagSkillTable.Embedded(version);
        int faction = game.FactionOf(team);
        // The bot's own soldier, kept by this server like a person's (BotCharacterStore, Rule 10): saved
        // from its last match, or a new one whose starting level the seat's skill hints (BotPersona).
        BotProfile? profile = PersonaSource.BuildProfile(accountId, (sbyte)faction, table, seatTake);
        MagCharacter soldier = BotSoldier(accountId, name, faction, profile, game.GameType).Character;
        MagReservation seat = new(accountId, -(1000 + number), name, game.Id, 0, DateTime.MaxValue, 0)
        {
            Game = game,
            Team = team,
            Character = soldier,
            IsBot = true,
        };
        game.Hold(seat);
        game.Seat(seat, settings.Matchmaking.FirstClientIndex);
        // Squads hold eight (SquadObject.MemberSlots); a platoon has four. Bots
        // fill each platoon's squads but its last (left for people), platoon
        // by platoon (SquadSearch); when those are full, the last squads, and
        // past that the last one takes the rest, as before.
        IReadOnlyList<MagReservation> seats = game.Seats;
        int Count(int squad) => seats.Count(s => !ReferenceEquals(s, seat) && s.SquadIndex == squad && s.Team == team);
        List<int> order = SquadFillOrder(team, types.SquadsPerCompany, types.SquadsPerPlatoon, PlatoonsFor(game));
        seat.SquadIndex = (ushort)(order.FirstOrDefault(squad => Count(squad) < SquadObject.MemberSlots, order[^1]));
        seat.Modifiers = table.Modifiers(soldier.HasSkill, soldier.Faction);

        seat.EnteredGame = true;
        seat.EnteredAt = server.Now;
        seat.CharacterCreated = true;
        return seat;
    }

    /// <summary>Creates a bot's squad and character on the client of everyone in the game.</summary>
    internal void ShowBot(MagReservation bot)
    {
        foreach (MagReservation viewer in bot.Game.Seats)
            if (viewer.Connection is { } connection && viewer.CharacterCreated)
                Show(viewer, connection, bot);
    }

    /// <summary>Takes a bot out of its game: its seat, and its character on everyone's client, as when a player leaves.</summary>
    internal void RemoveBot(MagReservation bot)
    {
        // A bot leaving mid-game keeps what it earned, as a person leaving does (Disconnected).
        AwardExperience(bot);
        RecordStats(bot);
        LeaveVehicle(bot);
        foreach (PendingMine mine in bot.Game.RemoveMinesOf(bot))
            HideProjectile(bot.Game, mine.Replica);
        bot.Game.Unseat(bot);
        if (!bot.CharacterCreated)
            return;
        ToEveryone(bot.Game, bot.CharacterIndex,
            fields => CharacterObject.Write(fields, fieldsLayout, new Dictionary<int, Action<FieldWriter>> { [0] = f => f.Bool(false) }), "bot's character deactivated");
        foreach (MagReservation other in bot.Game.Seats)
            lock (other.Shown)
                other.Shown.Remove(bot.CharacterIndex);
    }

    /// <summary>
    /// The bots' characters as they moved, to each person who has been shown
    /// them: what a player's own client sends about its character, relayed.
    /// </summary>
    internal void ReplicateBots(MagGame game, IReadOnlyList<(ushort Character, Dictionary<int, Action<FieldWriter>> Fields)> changes)
    {
        foreach (MagReservation viewer in game.Seats)
        {
            if (viewer.Connection is not { } connection || !viewer.CharacterCreated)
                continue;
            List<(ushort Character, Dictionary<int, Action<FieldWriter>> Fields)> shown;
            lock (viewer.Shown)
                shown = [.. changes.Where(c => viewer.Shown.Contains(c.Character))];
            for (int start = 0; start < shown.Count; start += BotsPerUpdate)
            {
                FieldUpdateBuilder builder = new(types);
                foreach ((ushort character, Dictionary<int, Action<FieldWriter>> values) in shown.Skip(start).Take(BotsPerUpdate))
                    builder.Object(types.Character, character, fields => CharacterObject.Write(fields, fieldsLayout, values));
                Reply(connection, BuildUpdate(viewer, builder));
            }
        }
    }

    /// <summary>
    /// A bot's shot hit a character: the bullet of the bot's primary weapon,
    /// by the rules a player's NetMessageHit goes through (<see cref="Shot"/>).
    /// </summary>
    /// <summary>The spread of the gun a bot carries (its first item), or an M4A1's if it is not a gun with a cone.</summary>
    /// <summary>
    /// A bot uses the healing item in its carried loadout at
    /// <paramref name="itemSlot"/> on <paramref name="patient"/> (itself for a
    /// self heal): the same path as a person's NetMessageHeal, which names its
    /// targets the same way (object handles) [C]. The bot's body has checked
    /// what the server does not: uses, cooldown, reach and sight.
    /// </summary>
    internal void BotHeal(MagReservation healer, MagReservation patient, byte itemSlot)
    {
        if (!healer.Alive || healer.Incapacitated)
            return;
        uint handle = ((uint)types.Character << 24) | NetHit.HandleFlag | patient.CharacterIndex;
        Heal(null, healer, new NetHeal([handle], itemSlot));
    }

    /// <summary>
    /// A bot throws the grenade at <paramref name="itemSlot"/> of its carried
    /// loadout from <paramref name="hand"/> (MAG space) to land as near
    /// <paramref name="target"/> as the throw can reach: the server's own
    /// flight (<see cref="Grenades.Detonation"/>) is tried at pitches from
    /// level to 60° up and the lower arc that lands closest is thrown, at
    /// full strength (every person's throw seen live had 1.0 [live]); then
    /// it goes the person's way (the FireGrenade handler).
    /// </summary>
    internal void BotThrow(MagReservation seat, byte itemSlot, System.Numerics.Vector3 hand, System.Numerics.Vector3 target)
    {
        if (!seat.Alive || seat.Incapacitated || seat.Carried is not { } carried || itemSlot >= carried.Items.Length
            || data.Items.Find(carried.Items[itemSlot])?.Details?.Ammo is not { } ammoId || data.Ammo.FindProjectile(ammoId) is not { } ammo)
            return;
        System.Numerics.Vector2 flat = new(target.X - hand.X, target.Z - hand.Z);
        float want = flat.Length();
        System.Numerics.Vector2 dir = want > 1e-3f ? flat / want : new System.Numerics.Vector2(0, 1);
        uint owner = ((uint)types.Character << 24) | NetHit.HandleFlag | seat.CharacterIndex;
        FireGrenade best = default;
        float bestError = float.MaxValue;
        for (int degrees = -10; degrees <= 60; degrees += 2)
        {
            float pitch = degrees * MathF.PI / 180f;
            System.Numerics.Vector3 forward = new(dir.X * MathF.Cos(pitch), MathF.Sin(pitch), dir.Y * MathF.Cos(pitch));
            System.Numerics.Quaternion turn = RotationTo(System.Numerics.Vector3.UnitZ, forward);
            FireGrenade thrown = new(hand, turn, default, itemSlot, 1f, 0xffffffff, owner, FieldUpdateHeader.ServerPeer, 0);
            System.Numerics.Vector3 lands = Grenades.Detonation(thrown, ammo, seat.Position?.Y ?? hand.Y - 1.5f);
            float error = MathF.Abs(new System.Numerics.Vector2(lands.X - hand.X, lands.Z - hand.Z).Length() - want);
            if (error < bestError - 0.05f)
            {
                bestError = error;
                best = thrown;
            }
        }
        Throw(null, seat, best);
    }

    /// <summary>A bot fires the launcher at <paramref name="itemSlot"/> from <paramref name="hand"/> toward <paramref name="along"/> (MAG space): the person's FireGrenade path, which flies it as a rocket.</summary>
    internal void BotLaunch(MagReservation seat, byte itemSlot, System.Numerics.Vector3 hand, System.Numerics.Vector3 along)
    {
        if (!seat.Alive || seat.Incapacitated)
            return;
        System.Numerics.Vector3 dir = along - hand;
        if (dir.LengthSquared() < 1e-6f)
            return;
        uint owner = ((uint)types.Character << 24) | NetHit.HandleFlag | seat.CharacterIndex;
        Throw(null, seat, new FireGrenade(hand, RotationTo(System.Numerics.Vector3.UnitZ, System.Numerics.Vector3.Normalize(dir)), default, itemSlot, 1f, 0xffffffff, owner, FieldUpdateHeader.ServerPeer, 0));
    }

    /// <summary>The rotation that turns <paramref name="from"/> onto <paramref name="to"/> (both unit length).</summary>
    private static System.Numerics.Quaternion RotationTo(System.Numerics.Vector3 from, System.Numerics.Vector3 to)
    {
        System.Numerics.Vector3 axis = System.Numerics.Vector3.Cross(from, to);
        float dot = Math.Clamp(System.Numerics.Vector3.Dot(from, to), -1f, 1f);
        if (axis.LengthSquared() < 1e-8f)
            return dot > 0 ? System.Numerics.Quaternion.Identity : System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitY, MathF.PI);
        return System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.Normalize(axis), MathF.Acos(dot));
    }

    /// <summary>Whether other consoles can be shown a bot's throw (the experimental projectile objects, E0b): bots throw only then, never an invisible grenade.</summary>
    internal bool BotThrowsVisible => settings.ReplicateProjectiles;

    /// <summary>A downed bot gives up (the brain's give_up): as a downed person's press to respawn early, it dies now, the kill staying with whoever downed it; it then waits for the next wave.</summary>
    internal void BotGiveUp(MagReservation seat)
    {
        if (seat.Alive && seat.Incapacitated)
            Die(seat, seat.DownedBy ?? seat, "gave up (bot)");
    }

    /// <summary>A bot revives a downed teammate: the same path as a person's NetMessageResuscitate (the patient's handle) [C]. The body has checked reach and sight.</summary>
    internal void BotRevive(MagReservation doctor, MagReservation patient)
    {
        if (!doctor.Alive || doctor.Incapacitated)
            return;
        Resuscitate(null, doctor, new NetResuscitate(((uint)types.Character << 24) | NetHit.HandleFlag | patient.CharacterIndex));
    }

    /// <summary>The bot's kits: the class's three defaults, then a medic and an engineer (<see cref="BotGear.FieldSupport"/>).</summary>
    internal IReadOnlyList<ushort[]> DefaultKits(int faction) => data.CharacterClasses.Find(faction, data.CharacterClasses.Mag)?.DefaultLoadouts ?? [];

    internal GameData Data => data;

    internal WeaponSpread BotGun(MagReservation bot, int itemSlot = 0)
    {
        int item = bot.Carried is { } carried && (uint)itemSlot < (uint)carried.Items.Length ? carried.Items[itemSlot] : -1;
        return WeaponSpreadTable.For(settings.Version).Find(data.Items.Find(item)?.Name) ?? WeaponSpread.Rifle;
    }

    /// <summary>Places a Claymore or AT Mine for <paramref name="seat"/> at <paramref name="magAt"/>, sharing the server path with human placements.</summary>
    internal PendingMine? BotPlaceMine(MagReservation seat, byte itemSlot, System.Numerics.Vector3 magAt, float brainYawRad, int maxPlaced)
    {
        if (!seat.Alive || seat.Incapacitated || seat.Carried is not { } carried || itemSlot >= carried.Items.Length)
            return null;
        int rawId = carried.Items[itemSlot];
        if (data.Items.Find(rawId)?.Details?.Ammo is not { } ammoId || data.Ammo.FindProjectile(ammoId) is not { DetonatesOnTrigger: true } ammo)
            return null;
        int manifestId = BotGear.ManifestId(data.Items.Find(rawId), data.Items) ?? 0;
        float magYaw = MathF.PI / 2f - brainYawRad;
        System.Numerics.Quaternion orientation = System.Numerics.Quaternion.CreateFromYawPitchRoll(magYaw, 0, 0);
        return PlaceMine(null, seat, magAt, orientation, ammo, manifestId, maxPlaced);
    }

    private PendingMine PlaceMine(ScertConnection? connection, MagReservation seat, System.Numerics.Vector3 position, System.Numerics.Quaternion orientation,
        ProjectileAmmo ammo, int itemId, int maxPlaced, FireGrenade? thrown = null)
    {
        PendingMine mine = seat.Game.PlaceMine(position, orientation, ammo, seat, server.Now, itemId, maxPlaced, out PendingMine? evicted);
        if (evicted is not null)
            HideProjectile(seat.Game, evicted.Replica);
        mine.Replica = ShowProjectile(seat.Game, ammo.Id, position, orientation, seat, thrown);
        Log.Information("{Tag} {Connection}: {Account} placed {Ammo} at {At} (max {Max})",
            Tag, connection, seat.AccountName, ammo.Id, position, maxPlaced);
        return mine;
    }

    /// <summary>Checks armed mines/claymores against enemy vehicles and on-foot characters and detonates triggered ones.</summary>
    internal void RunMines(MagGame game)
    {
        uint now = server.Now;
        foreach (PendingMine mine in game.Mines)
        {
            if (unchecked((int)(now - mine.ArmedAt)) < 0)
                continue;
            bool vehicleOnly = string.Equals(mine.Ammo.TriggerType, "kWepTriggerTypeVehicle", StringComparison.Ordinal);
            bool triggered = false;
            if (vehicleOnly)
            {
                float radius = mine.Ammo.TriggerRadius is > 0 and var r ? r : 3f;
                foreach (VehicleRun vehicle in VehiclesOf(game))
                {
                    bool hit;
                    lock (vehicle)
                    {
                        if (vehicle.Destroyed || vehicle.Team == mine.Owner.Team)
                            continue;
                        float d = System.Numerics.Vector3.Distance(vehicle.Position.ToVector(), mine.Position);
                        hit = d <= radius + vehicle.HitRadius * 0.5f;
                    }
                    if (hit)
                    {
                        triggered = true;
                        break;
                    }
                }
            }
            else
            {
                float radius = mine.Ammo.TriggerRadius is > 0 and var r ? r : 6f;
                float height = mine.Ammo.TriggerHeight is > 0 and var h ? h : 2f;
                foreach (MagReservation seat in game.Seats)
                {
                    if (!seat.Alive || seat.Incapacitated || seat.Team == mine.Owner.Team || seat.Position is not { } pos || VehicleOf(seat) is not null)
                        continue;
                    float dx = pos.X - mine.Position.X, dz = pos.Z - mine.Position.Z;
                    if (dx * dx + dz * dz <= radius * radius && MathF.Abs(pos.Y - mine.Position.Y) <= height)
                    {
                        triggered = true;
                        break;
                    }
                }
            }
            if (!triggered || !game.RemoveMine(mine))
                continue;
            EndProjectile(game, mine.Replica, mine.Position);
            Explode(game, mine.Position, mine.Ammo, mine.Owner);
        }
    }

    /// <summary>A bot's bullet hit: the gun in its hands, or the turret weapon it fires (<paramref name="turretItem"/>, as <see cref="GunnerItem"/> for a person).</summary>
    internal void BotShot(MagReservation shooter, MagReservation victim, int? turretItem = null)
    {
        if (!victim.Alive)
            return;
        int item = turretItem ?? (shooter.Carried is { Items.Length: > 0 } carried ? carried.Items[0] : -1);
        string? ammoId = data.Items.Find(item)?.Details?.Ammo;
        if (ammoId is null || data.Ammo.FindHitscan(ammoId) is not { Damage: { } damage })
        {
            Log.Debug("{Tag}: bot {Bot} carries no gun with bullet damage (item {Item}); its hit on {Victim} is ignored", Tag, shooter.AccountName, item, victim.AccountName);
            return;
        }
        Hurt(victim.Connection, victim, damage.Character * (1 - damage.CharacterArmorReduction) * FriendlyFire(shooter, victim), shooter);
    }

    /// <summary>
    /// A bot's bullet that hit a vehicle: the bullet's vehicle damage through
    /// the vehicle's armour, as a person's hit on a vehicle does
    /// (<see cref="Shot"/>). An APC's main gun does 108–120 a round [data];
    /// a rifle's is mostly stopped by the armour.
    /// </summary>
    internal void BotShotVehicle(MagReservation shooter, VehicleRun vehicle, int? turretItem = null)
    {
        int item = turretItem ?? (shooter.Carried is { Items.Length: > 0 } carried ? carried.Items[0] : -1);
        if (data.Items.Find(item)?.Details?.Ammo is not { } ammoId || data.Ammo.FindHitscan(ammoId) is not { Damage: { } damage } round)
            return;
        HurtVehicle(shooter.Game, vehicle, shooter, damage.Vehicle, round.Id);
    }
}
