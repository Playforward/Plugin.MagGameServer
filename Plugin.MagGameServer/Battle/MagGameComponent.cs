using Plugin.MagGameServer.Protocol;
using Plugin.Medius;
using Plugin.Medius.Components;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.Medius.RT.Models;
using Plugin.Medius.Transport;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's game server, where a player lands after NetJoinGameResponse. The
/// client reaches it over SCE-RT (NetTransportScertClient; "Disconnecting
/// from voice dme prior to game dme connect") with the reservation's access
/// key, then exchanges Zipper plugin messages with it like it does with
/// MAPS. The connection sequence it implements is in docs/PROTOCOL.md.
/// </summary>
public sealed partial class MagGameComponent : MediusComponent
{
    public const string ComponentName = "MAGGAME";

    /// <summary>How often the spawn waves are checked.</summary>
    public static readonly TimeSpan WaveCheckInterval = TimeSpan.FromMilliseconds(250);

    private readonly MagSettings settings;

    /// <summary>The client build this title serves, and its ids and tables.</summary>
    private MagClientVersion version => settings.Version;
    private MagMessageIds ids => settings.Version.Messages;
    private GameData data => GameData.For(settings.Version);
    private NetObjectTypes types => data.ObjectTypes;
    private CharacterFields fieldsLayout => data.NetFields.Character;

    /// <summary>NetMessageTypePluginId: the type alone; the client takes the plugin id from the record header.</summary>
    private byte[] PluginIdMessage()
    {
        ZipperBitWriter writer = new();
        writer.WriteU16(ids.PluginId);
        return writer.ToArray();
    }
    private readonly MagBattleServer server;

    /// <summary>Runs the games' spawn waves. Components have no stop hook, so it lives as long as the component.</summary>
    private readonly Timer _waves;

    /// <summary>Adds battle experience to an account's soldier in the lobby (null: nothing is kept).</summary>
    private readonly Action<int, uint, ScertConnection?>? awardExperience;

    /// <summary>Adds a player's game to their soldier's career stats in the lobby (null: nothing is kept).</summary>
    private readonly Action<MagGameRecord>? recordGame;

    /// <summary>A PMC's experience bonus rates in a game type, from the lobby (its Shadow War contracts); null: none.</summary>
    private readonly Func<string, int, IReadOnlyDictionary<string, float>>? bonusRates;

    /// <summary>Moves the lobby's Shadow War for a game won (game type, winning PMC, major); null: nothing is kept.</summary>
    private readonly Action<string, int, bool>? recordWin;

    public MagGameComponent(MediusContext context, MagSettings settings, MagBattleServer server, Action<int, uint, ScertConnection?>? awardExperience = null,
        Action<MagGameRecord>? recordGame = null, Func<string, int, IReadOnlyDictionary<string, float>>? bonusRates = null,
        Action<string, int, bool>? recordWin = null) : base(context)
    {
        this.settings = settings;
        this.server = server;
        this.awardExperience = awardExperience;
        this.recordGame = recordGame;
        this.bonusRates = bonusRates;
        this.recordWin = recordWin;
        _waves = new Timer(_ => { RunWaves(); RunGrenades(); RunHeals(); RunBleedOuts(); RunObjectives(); RunBots(); RunAbilities(); }, null, WaveCheckInterval, WaveCheckInterval);
    }

    public override string Name => ComponentName;

    private static MagReservation? ReservationOf(ScertConnection connection) => connection.ComponentState as MagReservation;

    protected override bool AcceptConnect(ScertConnection connection, RT_MSG_CLIENT_CONNECT_TCP connect)
    {
        if (!base.AcceptConnect(connection, connect))
            return false;

        MagReservation? reservation = server.Claim(connect.AccessToken) ?? server.Claim(connect.SessionKey);
        if (reservation is null)
        {
            Log.Warning("{Tag} {Remote}: no reservation for access token {Token} / session key {Key} (world {World})",
                Tag, connection.Remote, connect.AccessToken, connect.SessionKey, connect.TargetWorldId);
            return false;
        }

        connection.ComponentState = reservation;
        reservation.Connection = connection;
        reservation.Game.Seat(reservation, settings.Matchmaking.FirstClientIndex);
        // The account's live session is the one holding the lobby connection the join came from.
        connection.Client = reservation.Lobby?.Client
            ?? Context.Lobby.Clients(connection.Title!).FirstOrDefault(c => c.AccountId == reservation.AccountId && c.Connection is not null);
        Log.Information("{Tag} {Connection}: {Account} took their seat in game {Game} (world {World}, session key {Key})",
            Tag, connection, reservation.AccountName, reservation.GameId, connect.TargetWorldId, connect.SessionKey);
        return true;
    }

    /// <summary>
    /// The game server speaks first: the plugin id the client has to address
    /// (it sends nothing until it has one), then ProtocolInfo, whose handler
    /// (0x1c2c28) answers with the client's own ProtocolInfo and completes
    /// its connect transaction, moving it from ConnectToDME to
    /// ClaimReservation. The join is confirmed on the lobby connection too.
    /// </summary>
    protected override void ConnectReady(ScertConnection connection, RT_MSG_CLIENT_CONNECT_READY_TCP ready)
    {
        base.ConnectReady(connection, ready);
        Reply(connection, PluginIdMessage());
        Reply(connection, MapsWriters.ProtocolInfo(version, settings.Protocol, settings.Build));

        // NetMessageJoinGameConfirm (1.00 0x39, 2.12 0x3B) on the lobby
        // connection: sent since 2026-10-23, when it put the 1.00 client in its
        // queue screen. Not yet known whether the claim flow needs it (2.12's
        // handler only stores one field); see docs/JOURNAL.md.
        if (ReservationOf(connection) is { Lobby: { } lobby } reservation)
        {
            lobby.Send(RtServerPluginToApp.Single(settings.PluginId, MapsWriters.JoinGameConfirm(version, new MagJoinGameConfirm(reservation.JoinTransId))));
            Log.Information("{Tag} {Connection}: confirmed {Account}'s join on {Lobby}", Tag, connection, reservation.AccountName, lobby);
        }
    }

    protected override bool HandleOther(ScertConnection connection, BaseScertMessage message)
    {
        if (message is RT_MSG_CLIENT_TIMEBASE_QUERY query)
        {
            // MAG queries every 3 s once seated and drops the connection after ~16 s without answers [live].
            connection.Send(new RT_MSG_SERVER_TIMEBASE_QUERY_NOTIFY { ClientTime = query.Timestamp, ServerTime = server.Now });
            return true;
        }
        if (message is not RtClientAppToPlugin plugin)
            return false;
        foreach (PluginRecord record in plugin.Records)
            HandleRecord(connection, record);
        return true;
    }

    private void HandleRecord(ScertConnection connection, PluginRecord record)
    {
        ZipperBitReader reader = new(record.Data);
        ushort type = reader.ReadU16();
        // The ids are the client build's (MagMessageIds), so they can't be case labels.
        switch (type)
        {
            case var _ when type == ids.Hello:
                Reply(connection, MapsWriters.ProtocolInfo(version, settings.Protocol, settings.Build));
                break;

            case var _ when type == ids.KeepAlive:
                Reply(connection, MapsWriters.KeepAlive(version));
                break;

            case var _ when type == ids.ProtocolInfo:
                Log.Debug("{Tag} {Connection}: protocol {Protocol} build {Build}", Tag, connection, reader.ReadU32(), reader.ReadU32());
                break;

            case var _ when type == ids.NetTimeRequest:
                Reply(connection, GameWriters.NetTimeResponse(ids, server.Now, reader.ReadU32()));
                break;

            case var _ when type == ids.ClientClaimReservation:
                ClaimSeat(connection, record.Data);
                break;

            case var _ when type == ids.ClientReady:
                Log.Information("{Tag} {Connection}: level loaded ({Bytes})", Tag, connection, Convert.ToHexString(record.Data));
                SendGameState(connection);
                break;

            case var _ when type == ids.FieldUpdate:
                ClientFieldUpdate(connection, reader, record.Data);
                break;

            case var _ when type == ids.CharacterSpawnSelection:
                if (ReservationOf(connection) is { } picker)
                {
                    picker.SpawnPoint = reader.ReadU16();
                    Log.Information("{Tag} {Connection}: picked spawn point {Point}", Tag, connection, picker.SpawnPoint);
                    AcceptSpawnPoint(connection, picker);
                }
                break;

            case var _ when type == ids.PingRequest:
                Reply(connection, GameWriters.PingResponse(ids, reader.ReadU32()));
                break;

            case var _ when type == ids.CorrectionAck:
                CorrectionsApplied(connection, CorrectionAck.Read(reader));
                break;

            case var _ when type == ids.SelectLoadout:
                if (ReservationOf(connection) is { } chooser)
                {
                    chooser.SelectedLoadout = reader.ReadU8();
                    Log.Information("{Tag} {Connection}: picked loadout {Loadout}", Tag, connection, chooser.SelectedLoadout);
                }
                break;

            case var _ when type == ids.Hit:
                Shot(connection, NetHit.Read(reader));
                break;

            case var _ when type == ids.FireGrenade:
                Throw(connection, FireGrenade.Read(reader));
                break;

            case var _ when type == ids.ConfirmRespawn:
                Reply(connection, GameWriters.RespawnResult(ids.ConfirmRespawnResult, QueueRespawn(connection)));
                break;

            case var _ when type == ids.CancelRespawn:
                bool cancelled = false;
                if (ReservationOf(connection) is { } waiting)
                {
                    waiting.RespawnRequested = false;
                    cancelled = true;
                    Log.Information("{Tag} {Connection}: {Account} cancelled their respawn", Tag, connection, waiting.AccountName);
                }
                Reply(connection, GameWriters.RespawnResult(ids.CancelRespawnResult, cancelled));
                break;

            // NetMessageSquadTaggedObject and NetMessageSquadPlatoonFrago share 0x217 in 2.12 (MagGameComponent.Leaders.cs).
            case var _ when type == (ids.Table.IdOf("NetMessageSquadTaggedObject") ?? 0):
                SquadOrder(connection, reader, record.Data);
                break;

            case var _ when type == ids.Table.IdOf("NetMessageCommandAbility") && settings.Version.Messages.Table.IdOf("NetMessageSquadPlatoonFrago") is not null:
                CommandAbility(connection, reader, record.Data); // 2.12 0x260 (MagGameComponent.Leaders.cs)
                break;

            case var _ when type == ids.Heal:
                Heal(connection, NetHeal.Read(reader));
                break;

            case var _ when type == ids.KillSelf:
                KillSelf(connection, NetKillSelf.Read(reader));
                break;

            case var _ when type == ids.Resuscitate:
                Resuscitate(connection, NetResuscitate.Read(reader));
                break;

            case var _ when type == ids.ObjectiveMessage:
                Objective(connection, NetObjectiveMessage.Read(reader), record.Data);
                break;

            case var _ when type == ids.Table.IdOf("NetMessageVehicle"):
                VehicleStruck(connection, reader.ReadU8(), reader.ReadU32(), reader.ReadU32(), record.Data);
                break;

            case var _ when type == ids.Repair:
                Repair(connection, reader.ReadU32(), record.Data);
                break;

            case var _ when type == ids.MountSeat:
                MountSeat(connection, NetMountSeat.Read(reader));
                break;

            case var _ when type == ids.DisMountSeat:
                DisMountSeat(connection, NetDisMountSeat.Read(reader));
                break;

            case var _ when type == ids.ClientEnterGame:
                Log.Information("{Tag} {Connection}: entered the game ({Bytes})", Tag, connection, Convert.ToHexString(record.Data));
                if (ReservationOf(connection) is { } seat)
                {
                    seat.EnteredGame = true;
                    seat.EnteredAt ??= server.Now;
                    SendObjectives(seat);
                    SendVehicles(seat);
                }
                break;

            default:
                Log.Warning("{Tag} {Connection}: unhandled game server message {Type} from plugin {Plugin} ({Bytes})",
                    Tag, connection, ids.Describe(type), record.PluginId, Convert.ToHexString(record.Data));
                break;
        }
    }

    /// <summary>
    /// Answers the claim with the game the player is seated in: its level,
    /// start time, the PMC on each team, the teams' points and the game type
    /// (see <see cref="ClientGameInfo"/>), and the player's client index
    /// (<see cref="MagReservation.ClientIndex"/>).
    /// </summary>
    private void ClaimSeat(ScertConnection connection, byte[] claim)
    {
        if (ReservationOf(connection) is not { } reservation)
            return;
        reservation.SquadIndex = (ushort)(reservation.Team * types.SquadsPerCompany);
        if (reservation.Character is { } soldier)
            reservation.Modifiers = MagSkillTable.Embedded(version).Modifiers(soldier.HasSkill, soldier.Faction);
        ClientGameInfo info = GameInfoFor(reservation.Game, reservation.ClientIndex);
        Log.Information("{Tag} {Connection}: {Account} claimed their seat ({Claim}); sending them to {Level} ({GameType}, PMC {Attacker} attacking {Defender}), team {Team}, client {Client}",
            Tag, connection, reservation.AccountName, Convert.ToHexString(claim), reservation.Level, reservation.GameType,
            info.AttackingFaction, info.DefendingFaction, reservation.Team, reservation.ClientIndex);
        foreach (byte[] message in info.Write(version))
            Reply(connection, message);
    }

    /// <summary>
    /// The game as ClientGameInfo describes it, with the game type in the
    /// client's numbering and each team's starting and current points (a
    /// player joining late sees the clock where it is).
    /// </summary>
    private ClientGameInfo GameInfoFor(MagGame game, ushort clientIndex)
    {
        uint gameType = settings.GameTypes.IdOf(game.GameType)
            ?? throw new InvalidOperationException($"the protocol {settings.Protocol} client has no number for {game.GameType}");
        return new ClientGameInfo(clientIndex, game.Level, game.StartTime, (sbyte)game.AttackingFaction, (sbyte)game.DefendingFaction,
            game.Score.StartingPoints, game.Score.Points, (byte)gameType)
        {
            ThirdFaction = (sbyte?)game.ThirdFaction ?? ClientGameInfo.NoFaction,
        };
    }

    /// <summary>
    /// Sends the game state object with the phase the client's loading screen
    /// waits for (see <see cref="GameStateObject"/>): activated once (a second
    /// activation makes the client re-create it), then the phase again with
    /// every update until the client enters the game. Read back from a stuck
    /// client on 2026-10-25, the object was live with phase 2 after the first
    /// send.
    /// </summary>
    private void SendGameState(ScertConnection connection)
    {
        if (ReservationOf(connection) is not { EnteredGame: false } seat)
            return;
        bool activate = !seat.GameStateActivated;
        seat.GameStateActivated = true;
        GameStateObject state = GameStateOf(seat.Game);
        if (activate)
            SetSpawnTimes(state, seat.Game, Enumerable.Range(0, seat.Game.TeamCount));
        byte[] update = BuildUpdate(seat, new FieldUpdateBuilder(types)
            .Object(types.GameState, GameStateObject.Index, fields => state.Write(fields, activate)));
        if (activate)
            Log.Information("{Tag} {Connection}: activating the game state (phase {Phase}, seqno {Sequence}): {Bytes}",
                Tag, connection, state.Phase, seat.UpdateSequence, Convert.ToHexString(update));
        else
            Log.Debug("{Tag} {Connection}: game state update (phase {Phase}, seqno {Sequence})", Tag, connection, state.Phase, seat.UpdateSequence);
        Reply(connection, update);
        if (activate)
        {
            SendSquadAndCharacter(connection, seat);
            if (seat.Game.Score.ClockEndsAt is { } clock && GameWriters.ClockEndGameTime(ids, clock) is { } message)
                Reply(connection, message);
            SendEndOfGame(seat);
            SendResults(seat);
        }
    }

    /// <summary>
    /// The player's own squad and character, which the loading screen
    /// (GameState_Joining) waits for: the local player's character in a live
    /// squad. The character is created server-owned and handed to the
    /// player's client index (see <see cref="CharacterObject"/>). Each goes in
    /// an update of its own because they are written truncated (see
    /// <see cref="FieldUpdateBuilder"/>). Then the player and the others in
    /// the game are shown to each other (<see cref="ShowEachOther"/>), so the
    /// deploy screen's rosters list both teams. (Shown only after entering for
    /// a while: before each character carried its player's client index,
    /// another player's character arriving during loading kept the loading
    /// screen up.)
    /// </summary>
    private void SendSquadAndCharacter(ScertConnection connection, MagReservation seat)
    {
        if (ClientSwitches.SquadsCreatedOnce)
            ForgetCreated(seat);              // a fresh client: nothing of ours on it yet (MagGameComponent.Leaders.cs)
        seat.CharacterCreated = true;
        SquadObject squadObject = SquadOf(seat.Game, seat.SquadIndex);
        CharacterObject character = CharacterOf(seat);
        byte[] squadUpdate = SquadUpdateFor(seat, squadObject);
        byte[] characterUpdate = BuildUpdate(seat, new FieldUpdateBuilder(types).Object(types.Character, character.Index, character.WriteCreate));
        byte[] ownerUpdate = BuildUpdate(seat, new FieldUpdateBuilder(types).Object(types.Character, character.Index, character.WriteOwner));
        Log.Information("{Tag} {Connection}: sending squad {Squad} and character {Character} ({Name}, faction {Faction}, client {Client}): {SquadBytes} / {CharacterBytes}",
            Tag, connection, squadObject.Index, character.Index, character.Info.Name, character.Info.Faction, seat.ClientIndex,
            Convert.ToHexString(squadUpdate), Convert.ToHexString(characterUpdate));
        Reply(connection, squadUpdate);
        Reply(connection, characterUpdate);
        Reply(connection, ownerUpdate);
        if (ClientSwitches.AllSquadsAtClaim)
            SendAllSquadsAtClaim(connection, seat); // the others too, before any platoon (MagGameComponent.Leaders.cs)
        AcceptSpawnPoint(connection, seat);   // the preview starts on the squad's point, not point 0
        ShowEachOther(seat);
        SendUnits(seat.Game, seat);           // who leads each platoon and the company (MagGameComponent.Leaders.cs)
    }

    /// <summary>
    /// Shows a player every other player in the game whose character exists
    /// (squad, character, and where it last spawned if it is alive), and
    /// each of those the newcomer the same way.
    /// </summary>
    private void ShowEachOther(MagReservation seat)
    {
        if (seat.Connection is not { } connection)
            return;
        List<MagReservation> others = [.. seat.Game.Seats.Where(s => s != seat && s.CharacterCreated && (s.Connection is not null || s.IsBot))];
        foreach (MagReservation other in others)
        {
            Show(seat, connection, other);
            if (other.Connection is { } theirs)
                Show(other, theirs, seat);
        }
        Log.Information("{Tag} {Connection}: {Account} shown {Count} other player(s) and shown to them", Tag, connection, seat.AccountName, others.Count);
    }

    /// <summary>Creates <paramref name="shown"/>'s squad and character on <paramref name="viewer"/>'s client, spawned where it last spawned if alive; once per viewer.</summary>
    private void Show(MagReservation viewer, ScertConnection connection, MagReservation shown)
    {
        lock (viewer.Shown)
        {
            if (!viewer.Shown.Add(shown.CharacterIndex))
                return;
        }
        SquadObject squad = SquadOf(viewer.Game, shown.SquadIndex);
        CharacterObject character = CharacterOf(shown);
        Reply(connection, SquadUpdateFor(viewer, squad));
        Reply(connection, BuildUpdate(viewer, new FieldUpdateBuilder(types).Object(types.Character, character.Index, character.WriteCreate)));
        Reply(connection, BuildUpdate(viewer, new FieldUpdateBuilder(types).Object(types.Character, character.Index, character.WriteOwner)));
        if (shown.Alive && shown.LastSpawn is { } spawn)
        {
            CharacterSpawn now = spawn with { Pitch = shown.Pitch ?? spawn.Pitch, Yaw = shown.Yaw ?? spawn.Yaw };
            if (shown.Position is { } p)
                now = now with { Position = new SpawnPosition(p.X, p.Y, p.Z) };
            Reply(connection, BuildUpdate(viewer, new FieldUpdateBuilder(types).Object(types.Character, character.Index,
                fields => CharacterObject.WriteRespawn(fields, fieldsLayout, now))));
        }
        Log.Information("{Tag} {Connection}: showed {Viewer} {Account} (character {Character}, squad {Squad}, team {Team}{Alive})",
            Tag, connection, viewer.AccountName, shown.AccountName, character.Index, squad.Index, shown.Team, shown.Alive ? ", alive" : "");
    }

    /// <summary>A squad with the characters of the seated players in it, by client index, and the level's spawn point for it (<see cref="SquadSpawns"/>).</summary>
    private SquadObject SquadOf(MagGame game, ushort squad)
    {
        SquadObject s = new()
        {
            Index = squad,
            Members = [.. game.Seats.Where(s => s.SquadIndex == squad && s.CharacterCreated).OrderBy(s => s.ClientIndex).Select(s => s.CharacterIndex)],
            SpawnPoint = SquadSpawns.DefaultOf(game.Level, squad, types),
        };
        Lead(game, squad, s); // its leader, mark and platoon order (MagGameComponent.Leaders.cs)
        return s;
    }

    /// <summary>A seated player's character: their soldier's PMC, the MAG class, name, squad and team, owned by their client index.</summary>
    private CharacterObject CharacterOf(MagReservation seat)
    {
        MagCharacter? soldier = seat.Character;
        return new CharacterObject
        {
            Index = seat.CharacterIndex,
            OwnerClient = seat.ClientIndex,
            Layout = fieldsLayout,
            Info = new CharacterInfo(soldier?.Faction ?? GameLevels.Sver, (sbyte)data.CharacterClasses.Mag, soldier?.Name ?? seat.AccountName, seat.SquadIndex)
            {
                Team = seat.Team,
                ClientIndex = seat.ClientIndex,
                TeamBits = data.NetStructs.CharacterInfoTeamBits,
                NpId = soldier?.NpId ?? new byte[36],
            },
            // NetDataMagInfo and the skills with the create: 2.12's meanings are read (1.00 registers the same members, not read).
            Soldier = Is212 && ClientSwitches.SoldierInfo ? MagInfoOf(soldier) : null,
            Skills = Is212 && ClientSwitches.SoldierInfo ? soldier?.Skills : null,
        };
    }

    /// <summary>
    /// NetDataMagInfo for a soldier, from its record as the in-client server
    /// fills it (0x754de4, <see cref="MagInfo"/>): the level, specialty, head,
    /// voice, veteran level and flags. Nominations and the leadership level are
    /// what the record keeps (the lobby keeps both at 0). Null without a soldier.
    /// </summary>
    private bool Is212 => settings.Version.Messages.Table.IdOf("NetMessageSquadPlatoonFrago") is not null;

    internal static MagInfo? MagInfoOf(MagCharacter? soldier) => soldier is null ? null
        : new MagInfo(0, soldier.Level, 0, soldier.SkillSpecialty, soldier.HeadId, soldier.VoiceId, soldier.VeteranLevel, soldier.Flags);

    /// <summary>
    /// Sends a character update to everyone in the game whose client has the
    /// character (the player's own included), each with their own seqno.
    /// </summary>
    private void ToEveryone(MagGame game, ushort characterIndex, Action<FieldWriter> fields, string what, MagReservation? except = null)
    {
        foreach (MagReservation seat in game.Seats)
        {
            // Everyone whose own character exists has been shown the others' (ShowEachOther).
            if (seat == except || seat.Connection is not { } connection || !seat.CharacterCreated)
                continue;
            byte[] update = BuildUpdate(seat, new FieldUpdateBuilder(types).Object(types.Character, characterIndex, fields));
            Log.Debug("{Tag} {Connection}: {What} for character {Character}: {Bytes}", Tag, connection, what, characterIndex, Convert.ToHexString(update));
            Reply(connection, update);
        }
    }

    /// <summary>
    /// The client's own update stream, one a second from the loading screen
    /// on. Only the header is decoded for now. Each one is answered with the
    /// game state until the client enters the game.
    /// </summary>
    private void ClientFieldUpdate(ScertConnection connection, ZipperBitReader reader, byte[] data)
    {
        try
        {
            FieldUpdateHeader header = FieldUpdateHeader.Read(reader, types);
            Log.Debug("{Tag} {Connection}: client update seqno {Sequence} nak {Nak} peer 0x{Peer:X} types 0x{Types:X5} time {Time} (+{Bits} bits)",
                Tag, connection, header.Sequence, header.Nak, header.Peer, header.TypeMask, header.TimeStamp, reader.BitsLeft);
            if (header.TypeMask != 0)
                ClientObjects(connection, new ZipperBitReader(data[2..]), data);
        }
        catch (EndOfStreamException)
        {
            Log.Warning("{Tag} {Connection}: short client update {Bytes}", Tag, connection, Convert.ToHexString(data));
        }
        SendGameState(connection);
    }

    /// <summary>The objects the client replicates (its own character): keeps what the server needs, its position.</summary>
    private void ClientObjects(ScertConnection connection, ZipperBitReader reader, byte[] data)
    {
        if (ReservationOf(connection) is not { } seat)
            return;
        ClientUpdate update;
        try
        {
            update = ClientUpdate.Read(reader, types, fieldsLayout, VehicleClasses, TurretClass);
        }
        catch (EndOfStreamException)
        {
            Log.Warning("{Tag} {Connection}: client update ran short: {Bytes}", Tag, connection, Convert.ToHexString(data));
            return;
        }
        if (!update.Complete)
            Log.Debug("{Tag} {Connection}: client update read up to {Where}: {Bytes}", Tag, connection, update.StoppedAt, Convert.ToHexString(data));
        foreach (ClientObjectUpdate o in update.Objects.Where(o => o.Type == types.Character && o.Index == seat.CharacterIndex))
        {
            if (o.Position is { } p)
                seat.Position = p.ToVector();
            if (o.Pitch is { } pitch)
                seat.Pitch = pitch;
            if (o.Yaw is { } yaw)
                seat.Yaw = yaw;
            if (o.State is { } state && state != seat.LastState)
            {
                Log.Information("{Tag} {Connection}: {Account}'s state: {State}{Flag}", Tag, connection, seat.AccountName, state,
                    o.Field13 is { } f13 ? $" (field 13 {f13})" : "");
                seat.LastState = state;
            }
            if ((o.Item11 is not null || o.Item12 is not null) && (o.Item11 ?? seat.HeldItems.A, o.Item12 ?? seat.HeldItems.B) is var held && held != seat.HeldItems)
            {
                // Detect human fire when primary/held NetInventoryItem ammo count drops without reloading.
                if (o.Item11 is { } cur11 && seat.HeldItems.A is { } prev11
                    && cur11.Unknown0 == prev11.Unknown0 && cur11.Unknown1 == prev11.Unknown1
                    && !cur11.Unknown4 && cur11.Unknown3 < prev11.Unknown3)
                    seat.LastFiredAt = server.Now;
                // What the client says it holds: the fields that, relayed, crashed the other client (see Relay).
                Log.Information("{Tag} {Connection}: {Account}'s held items: {A} / {B} (carried {Carried})",
                    Tag, connection, seat.AccountName, held.Item1, held.Item2,
                    seat.Carried is { } carried ? string.Join(",", carried.Items.Select(i => i == MagLoadout.Empty ? "-" : i.ToString())) : "none");
                seat.HeldItems = held;
            }
            Relay(seat, o);
        }
        foreach (ClientObjectUpdate o in update.Objects.Where(o => VehicleClasses.ContainsKey(o.Type)))
            VehicleMoved(seat, o);
        if (TurretClass is { } turret)
            foreach (ClientObjectUpdate o in update.Objects.Where(o => o.Type == turret.Type))
                TurretMoved(seat, o);
    }

    /// <summary>
    /// Passes the fields of a player's own character the server can read
    /// (state, position, pitch, yaw, the held items and the bool after them)
    /// on to the others. Until 2026-11-02 the yaw (field 7) was taken for the
    /// spawn point and not relayed, so remote characters never turned. Aiming
    /// down sights isn't carried by any field or message the clients send. The
    /// whole update relayed verbatim
    /// (<see cref="FieldUpdateBuilder.Relay"/>) crashed the receiving
    /// client at 0x7ffd40 (a null 16-byte-slot table, plausibly the remote
    /// character's inventory, whose NetInventoryHandle is sent as 0,0) once the
    /// sender spawned, twice (2026-11-01).
    /// </summary>
    private void Relay(MagReservation seat, ClientObjectUpdate own)
    {
        Dictionary<int, Action<FieldWriter>> values = [];
        if (own.State is { } state)
            values[fieldsLayout.State] = f => f.Value(state.Write);
        if (own.Position is { } position)
            values[fieldsLayout.Position] = f => f.Value(position.Write);
        if (own.Pitch is { } pitch)
            values[fieldsLayout.Pitch] = f => f.U8(pitch);
        if (own.Yaw is { } yaw)
            values[fieldsLayout.Yaw] = f => f.Value(w => w.WriteBits(yaw, CharacterSpawn.YawBits));
        // The held items [experiment]: with the inventory handle changing at every
        // respawn, to see whether the others' clients can now resolve them.
        if (fieldsLayout.Items is [var first, var second, ..])
        {
            if (own.Item11 is { } held)
                values[first] = f => f.Value(held.Write);
            if (own.Item12 is { } gear)
                values[second] = f => f.Value(gear.Write);
            // The bool after the items: which of the two the character has in hand (true the
            // first, false the second; 1.00 0x62f3a4 applies it on a remote character) [C].
            if (own.Field13 is { } flag && second + 1 < fieldsLayout.Count && fieldsLayout.TypeOf(second + 1) == "bool")
                values[second + 1] = f => f.Bool(flag);
        }
        if (values.Count > 0)
            ToEveryone(seat.Game, seat.CharacterIndex, fields => CharacterObject.Write(fields, fieldsLayout, values), "relayed", except: seat);
    }

    /// <summary>
    /// NetMessageHit: the shooter's client says its shot hit a character.
    /// The damage is the bullet's character damage (hitscanammo.lua, through
    /// the item the shooter carries in the slot <see cref="NetHit.Unknown14"/>
    /// names [guess: 0 was every sample, the primary]) less armour reduction,
    /// as for grenades; body zones and range falloff aren't applied yet (the
    /// ammo data has neither). Hits on a teammate, on a character not alive,
    /// or on anything but a character are ignored.
    /// </summary>
    private void Shot(ScertConnection connection, NetHit hit)
    {
        if (ReservationOf(connection) is not { } shooter)
            return;
        if (hit.HasTarget && VehicleHit(shooter.Game, hit.TargetType, hit.TargetIndex) is { } struck)
        {
            int weapon = GunnerItem(shooter, hit.Unknown14) ?? (shooter.Carried is { } held && hit.Unknown14 < held.Items.Length ? held.Items[hit.Unknown14] : -1);
            if (data.Items.Find(weapon)?.Details?.Ammo is { } bullet && data.Ammo.FindHitscan(bullet) is { Damage: { } hurts } round)
                HurtVehicle(shooter.Game, struck, shooter, hurts.Vehicle, round.Id);
            return;
        }
        if (!hit.HasTarget || hit.TargetType != types.Character)
        {
            Log.Debug("{Tag} {Connection}: {Account} hit object type {Type} index {Index}; ignored", Tag, connection, shooter.AccountName, hit.TargetType, hit.TargetIndex);
            return;
        }
        MagReservation? victim = shooter.Game.Seats.FirstOrDefault(s => s.CharacterIndex == hit.TargetIndex && s.CharacterCreated);
        // A bot has no connection; nothing below needs the victim's.
        if (victim is not { Alive: true } || (victim.Connection is null && !victim.IsBot))
            return;
        ScertConnection? victimConnection = victim.Connection;
        shooter.LastFiredAt = server.Now;
        BotsOf(shooter.Game)?.OnHumanShot(shooter);
        int item = GunnerItem(shooter, hit.Unknown14)
            ?? (shooter.Carried is { } carried && hit.Unknown14 < carried.Items.Length ? carried.Items[hit.Unknown14] : -1);
        string? ammoId = data.Items.Find(item)?.Details?.Ammo;
        if (ammoId is null || data.Ammo.FindHitscan(ammoId) is not { Damage: { } damage } ammo)
        {
            Log.Warning("{Tag} {Connection}: {Account} hit {Victim} with slot {Slot} (item {Item}, ammo {Ammo}), which has no bullet damage; ignored: {Hit}",
                Tag, connection, shooter.AccountName, victim.AccountName, hit.Unknown14, item, ammoId, hit);
            return;
        }
        float amount = damage.Character * (1 - damage.CharacterArmorReduction) * FriendlyFire(shooter, victim);
        Log.Information("{Tag} {Connection}: {Account} hit {Victim} with {Ammo} (zone {Zone}, +0x70 {Unknown70}): {Damage:0.#} damage",
            Tag, connection, shooter.AccountName, victim.AccountName, ammo.Id, hit.Zone, hit.Unknown70, amount);
        KillCause cause = new(data.Items.CategoryOf(item), hit.Zone, System.Numerics.Vector3.Distance(hit.From, hit.At));
        Hurt(victimConnection, victim, amount, shooter, cause);
    }

    /// <summary>The share of an attack's damage that lands: the level's FriendlyFireDamageMultiplier on a teammate (not on oneself), else all of it.</summary>
    private static float FriendlyFire(MagReservation attacker, MagReservation victim) =>
        attacker != victim && attacker.Team == victim.Team ? victim.Game.LevelData.FriendlyFireDamageMultiplier : 1;

    /// <summary>
    /// FireGrenade: the server flies the grenade (see <see cref="Grenades"/>)
    /// and makes it explode when its fuse runs out. The grenade is the item in
    /// the thrower's carried loadout at the message's slot.
    /// </summary>
    private void Throw(ScertConnection connection, FireGrenade thrown)
    {
        if (ReservationOf(connection) is { } seat)
            Throw(connection, seat, thrown);
    }

    /// <summary>A throw or launch by <paramref name="seat"/>, a person's (their message) or a bot's (<see cref="BotThrow"/>): the same rules for both.</summary>
    private void Throw(ScertConnection? connection, MagReservation seat, FireGrenade thrown)
    {
        int item = GunnerItem(seat, thrown.Slot) ?? (seat.Carried is { } carried && thrown.Slot < carried.Items.Length ? carried.Items[thrown.Slot] : -1);
        string? ammoId = data.Items.Find(item)?.Details?.Ammo;
        if (ammoId is null || data.Ammo.FindProjectile(ammoId) is not { } ammo)
        {
            // Its console's own projectile (if it made one) keeps pool thrown.Pool until the match ends: nothing here knows when to remove it.
            Log.Warning("{Tag} {Connection}: {Account} threw from slot {Slot} (item {Item}), which has no projectile ammo; ignored: {Throw}",
                Tag, connection, seat.AccountName, thrown.Slot, item, thrown);
            return;
        }
        // A person's console made its own projectile in the pool it names; it gets its own copy (MagGameComponent.Projectiles.cs).
        FireGrenade? own = connection is null ? null : thrown;
        if (ammo.DetonatesOnTrigger)
        {
            int itemId = BotGear.ManifestId(data.Items.Find(item), data.Items) ?? 0;
            int maxPlaced = itemId == BotGear.Claymore ? 2 : itemId == BotGear.AntiTankMine ? 3 : 2; // [guess] matches BotGear.Manifest
            PlaceMine(connection, seat, thrown.Position, thrown.Orientation, ammo, itemId, maxPlaced, own);
            return;
        }
        if (ammo.DetonatesOnImpact)
        {
            PendingRocket rocket = Grenades.Launch(thrown, ammo, seat, server.Now, RocketFloor(seat.Game, seat));
            rocket.Replica = ShowProjectile(seat.Game, ammo.Id, thrown.Position, thrown.Orientation, seat, own);
            seat.Game.Fire(rocket);
            Log.Information("{Tag} {Connection}: {Account} fired {Ammo} from {From} along {Aim} (range {Range:0} m)",
                Tag, connection, seat.AccountName, ammo.Id, thrown.Position, Grenades.AimOf(thrown), rocket.Range);
            return;
        }
        float ground = seat.Position?.Y ?? thrown.Position.Y;
        System.Numerics.Vector3 at = Grenades.Detonation(thrown, ammo, ground);
        uint explodesAt = server.Now + (uint)(ammo.DetonationTimer * 1000);
        seat.Game.Throw(new PendingGrenade(explodesAt, at, ammo, seat)
        {
            Thrown = thrown, Ground = ground, ThrownAt = server.Now,
            Replica = ShowProjectile(seat.Game, ammo.Id, thrown.Position, thrown.Orientation, seat, own),
        });
        Log.Information("{Tag} {Connection}: {Account} threw {Ammo} from {From} (strength {Strength:0.00}); it explodes at {At} in {Fuse} s",
            Tag, connection, seat.AccountName, ammo.Id, thrown.Position, thrown.Strength, at, ammo.DetonationTimer);
    }

    /// <summary>Sets off what is due: grenades whose fuse has run out and rockets that have arrived. Destroyed vehicles come back on the same tick.</summary>
    private void RunGrenades()
    {
        try
        {
            foreach (MagGame game in server.Games)
            {
                foreach (PendingGrenade grenade in game.DueGrenades(server.Now))
                {
                    EndProjectile(game, grenade.Replica, grenade.Position);
                    Explode(game, grenade.Position, grenade.Ammo, grenade.Thrower);
                }
                MoveProjectiles(game);
                RunRockets(game);
                RunMines(game);
                RunVehicleRespawns(game);
            }
            _later.RunDue(server.Now);
        }
        catch (Exception exception)
        {
            Log.Error(exception, "{Tag}: grenade failed", Tag);
        }
    }

    /// <summary>
    /// Takes health off a character and tells everyone. At none left it goes
    /// down (incapacitated: health 0, the damage model's
    /// <see cref="DamageModel.Incapacitated"/> flag, state Dying) for the
    /// build's fIncapacitatedTime (longer by kCharModIncapacitatedTime), or
    /// dies outright when the killing hit was at least
    /// fIncapacitatedDamageThreshold or it was in a state that can't go down
    /// (SimCharacter::ApplyDamage, 1.00 0x939b40) [C]. The kill counts as it
    /// goes down [guess]. Damage to a downed character adds up instead, and
    /// at the threshold finishes it off.
    /// </summary>
    private void Hurt(ScertConnection? connection, MagReservation seat, float damage, MagReservation? attacker, KillCause? cause = null)
    {
        if (attacker is not null && attacker != seat)
            seat.Attackers.Add(attacker);
        // An OIC near: Take the Pain (kCharModDamageTaken -0.1) [data: character_leadership_abilities].
        damage *= 1 + seat.Perk("kCharModDamageTaken");
        BotsOf(seat.Game)?.OnHurt(seat, attacker, damage);
        IncapacitationSettings incapacitation = data.BattleRules.Incapacitation;
        if (seat.Incapacitated)
        {
            seat.DamageWhileDown += damage;
            Log.Information("{Tag} {Connection}: downed {Account} took {Damage:0.#} damage from {Attacker} ({Total:0.#} of {Threshold} while down)",
                Tag, connection, seat.AccountName, damage, attacker?.AccountName ?? "nobody", seat.DamageWhileDown, incapacitation.DamageThreshold);
            if (seat.DamageWhileDown >= incapacitation.DamageThreshold)
                Die(seat, seat.DownedBy ?? attacker ?? seat, "finished off");
            return;
        }
        seat.Health = Math.Max(0, seat.Health - damage);
        Log.Information("{Tag} {Connection}: {Account} took {Damage:0.#} damage from {Attacker}, {Health:0.#} health left",
            Tag, connection, seat.AccountName, damage, attacker?.AccountName ?? "nobody", seat.Health);
        if (seat.Health > 0)
        {
            float health = seat.Health;
            ToEveryone(seat.Game, seat.CharacterIndex, fields => CharacterObject.WriteDamage(fields, fieldsLayout, new DamageModel(health), null), "damage");
            return;
        }
        seat.Healing = null;
        MagReservation killer = attacker ?? seat;
        Credit(seat, killer, cause);
        PlayerStates states = data.PlayerStates;
        int state = seat.LastState?.State ?? states.Basic;
        float time = incapacitation.Time * (1 + seat.Modifier("kCharModIncapacitatedTime"));
        // Downed in a seat isn't a thing the client can show: nobody to revive them in there [guess].
        if (killer == seat || damage >= incapacitation.DamageThreshold || time <= 0 || states.NoIncapacitation.Contains(state) || VehicleOf(seat) is not null)
        {
            Die(seat, killer, damage >= incapacitation.DamageThreshold ? $"killed outright ({damage:0.#} damage)" : $"killed (state {states.NameOf(state)})");
            return;
        }
        seat.BleedsOutAt = server.Now + (uint)(time * 1000);
        seat.DownedBy = killer;
        seat.DamageWhileDown = 0;
        Log.Information("{Tag} {Connection}: {Account} is down (by {Killer}); bleeds out in {Time:0.#} s", Tag, connection, seat.AccountName, killer.AccountName, time);
        NetCharacterState dying = NetCharacterState.Of(states.Dying);
        ToEveryone(seat.Game, seat.CharacterIndex,
            fields => CharacterObject.WriteDamage(fields, fieldsLayout, new DamageModel(0, Flags: DamageModel.Incapacitated), dying), "down");
    }

    /// <summary>
    /// The character is dead (outright, bled out, finished off or given up):
    /// health 0 without the incapacitated flag and state Dying on every
    /// client, and the death message (<see cref="NetDeath"/>, killer and
    /// victim by character index) for the kill feed. Its next respawn waits
    /// for a wave.
    /// </summary>
    private void Die(MagReservation victim, MagReservation killer, string how)
    {
        if (EjectDying(victim, () =>
            {
                if (victim.Alive)
                    Die(victim, killer, how);
            }))
            return;
        victim.Alive = false;
        victim.Healing = null;
        victim.BleedsOutAt = null;
        victim.DownedBy = null;
        victim.Health = 0;
        NetCharacterState dying = NetCharacterState.Of(data.PlayerStates.Dying);
        ToEveryone(victim.Game, victim.CharacterIndex, fields => CharacterObject.WriteDamage(fields, fieldsLayout, new DamageModel(0), dying), "death");
        byte[] message = new NetDeath(killer.CharacterIndex, victim.CharacterIndex).Write(ids);
        Log.Information("{Tag}: {Victim} {How} by {Killer}: {Bytes}", Tag, victim.AccountName, how, killer.AccountName, Convert.ToHexString(message));
        foreach (MagReservation seat in victim.Game.Seats)
            if (seat.Connection is { } connection && seat.CharacterCreated)
                Reply(connection, message);
        ChargeDeath(victim);
        BotsOf(victim.Game)?.OnDeath(victim, killer);
    }

    /// <summary>
    /// A character went down or died: the score is kept on the seats (kills,
    /// deaths, assists, battle experience from the build's awards) and sent
    /// as stats. A death with no attacker counts as the victim's own.
    /// Everyone else on the other team who hurt the victim since it spawned
    /// gets an assist [guess: retail's threshold, if any, isn't known].
    /// An enemy kill whose <paramref name="cause"/> is known also counts in the
    /// stats that sort kills (<see cref="KillCause.KillStats"/>) the build has.
    /// </summary>
    private void Credit(MagReservation victim, MagReservation killer, KillCause? cause = null)
    {
        BattleRules rules = data.BattleRules;
        victim.Deaths++;
        victim.KillStreak = 0;
        if (killer == victim)
            victim.Suicides++;
        else if (killer.Team == victim.Team)
        {
            killer.FriendliesKilled++;
            killer.BattleExperience += rules.Award("FriendlyKilled");
        }
        else
        {
            killer.Kills++;
            killer.KillStreak++;
            killer.KillStreakMax = Math.Max(killer.KillStreakMax, killer.KillStreak);
            killer.BattleExperience += rules.Award("EnemyKilled");
            if (cause is not null)
                lock (killer.ObjectiveStats)
                    foreach (string stat in cause.KillStats(rules))
                        if (data.CharacterStats.Stats.ContainsKey(stat))
                            killer.ObjectiveStats[stat] = killer.ObjectiveStats.GetValueOrDefault(stat) + 1;
        }
        List<MagReservation> assisting = [.. victim.Attackers.Where(a => a != killer && a.Team != victim.Team && a.Game == victim.Game)];
        foreach (MagReservation assist in assisting)
        {
            assist.Assists++;
            assist.BattleExperience += rules.Award("EnemyKillAssist");
        }
        victim.Attackers.Clear();
        Log.Information("{Tag}: {Killer} downed or killed {Victim} ({KillerKills} kills / {KillerDeaths} deaths; {VictimKills} / {VictimDeaths})",
            Tag, killer.AccountName, victim.AccountName, killer.Kills, killer.Deaths, victim.Kills, victim.Deaths);
        SendStats(killer);
        if (victim != killer)
            SendStats(victim);
        foreach (MagReservation assist in assisting)
            SendStats(assist);
    }

    /// <summary>
    /// KillSelf: the player gives up. A downed character bleeds out at once
    /// (its death stays with whoever downed it); a standing one dies by its
    /// own hand (a suicide).
    /// </summary>
    private void KillSelf(ScertConnection connection, NetKillSelf message)
    {
        if (ReservationOf(connection) is not { Alive: true } seat)
            return;
        if (NetHit.TypeOf(message.Character) != types.Character || NetHit.IndexOf(message.Character) != seat.CharacterIndex)
        {
            Log.Warning("{Tag} {Connection}: {Account} asked to kill object 0x{Handle:X8}, which isn't their character; ignored",
                Tag, connection, seat.AccountName, message.Character);
            return;
        }
        if (seat.Incapacitated)
        {
            Die(seat, seat.DownedBy ?? seat, "gave up");
            return;
        }
        Log.Information("{Tag} {Connection}: {Account} killed themselves", Tag, connection, seat.AccountName);
        Credit(seat, seat);
        Die(seat, seat, "killed themselves");
    }

    /// <summary>
    /// Resuscitate: a medic revives a downed teammate. The doctor must be up
    /// and on the patient's team (SimCharacter::RecvMessageResuscitate, 1.00
    /// 0x7cea58: "Doctor is dead!", "trying to resuscitate non-teammate");
    /// the patient gets back the doctor's kCharModResuscitatePercent of its
    /// full health (the Resuscitation skills: 0.5, +0.25, ...; damage kind 7,
    /// which clears the incapacitated flag, 0x3f9fd0) and stands up (state
    /// Basic, as SimCharacter::Update does for a Dying character with health)
    /// [C]. Without the skill there is nothing to give, so it's refused.
    /// </summary>
    private void Resuscitate(ScertConnection connection, NetResuscitate message)
    {
        if (ReservationOf(connection) is { Alive: true } doctor)
            Resuscitate(connection, doctor, message);
    }

    /// <summary>A revive by <paramref name="doctor"/>, a person's (from their message) or a bot's (<see cref="BotRevive"/>): the same rules for both.</summary>
    private void Resuscitate(ScertConnection? connection, MagReservation doctor, NetResuscitate message)
    {
        MagReservation? patient = NetHit.IsHandle(message.Patient) && NetHit.TypeOf(message.Patient) == types.Character
            ? doctor.Game.Seats.FirstOrDefault(s => s.CharacterIndex == NetHit.IndexOf(message.Patient) && s.CharacterCreated)
            : null;
        float percent = doctor.Modifier("kCharModResuscitatePercent");
        string? refused = doctor.Incapacitated ? "the doctor is down"
            : patient is null ? $"object 0x{message.Patient:X8} isn't a character"
            : !patient.Incapacitated ? $"{patient.AccountName} isn't down"
            : patient.Team != doctor.Team ? $"{patient.AccountName} is on the other team"
            : percent <= 0 ? $"{doctor.AccountName} has no Resuscitation skill (kCharModResuscitatePercent)"
            : null;
        if (refused is not null || patient is null)
        {
            Log.Warning("{Tag} {Connection}: {Account} tried to revive 0x{Patient:X8}; refused: {Reason}", Tag, connection, doctor.AccountName, message.Patient, refused);
            return;
        }
        patient.Health = Math.Max(DamageModel.HealthStep, patient.MaxHealth * Math.Min(1, percent));
        patient.BleedsOutAt = null;
        patient.DownedBy = null;
        patient.DamageWhileDown = 0;
        patient.RespawnRequested = false;
        doctor.Resuscitations++;
        doctor.BattleExperience += data.BattleRules.Award("Resuscitations");
        float health = patient.Health;
        NetCharacterState basic = NetCharacterState.Of(data.PlayerStates.Basic);
        Log.Information("{Tag} {Connection}: {Doctor} revived {Patient} with {Health:0.#} of {Max:0.#} health", Tag, connection, doctor.AccountName, patient.AccountName, health, patient.MaxHealth);
        ToEveryone(patient.Game, patient.CharacterIndex, fields => CharacterObject.WriteDamage(fields, fieldsLayout, new DamageModel(health), basic), "revive");
        SendStats(doctor);
        BotsOf(patient.Game)?.OnRevived(patient, doctor); // the brain hears of every revive, people's too
    }

    /// <summary>Kills every downed character whose bleed-out time has come.</summary>
    private void RunBleedOuts()
    {
        try
        {
            foreach (MagGame game in server.Games)
                foreach (MagReservation seat in game.Seats)
                    if (seat.BleedsOutAt is { } at && unchecked((int)(server.Now - at)) >= 0)
                        Die(seat, seat.DownedBy ?? seat, "bled out");
        }
        catch (Exception exception)
        {
            Log.Error(exception, "{Tag}: bleed-out failed", Tag);
        }
    }

    /// <summary>
    /// Heal: the player used a healing item (the one in their carried loadout
    /// at the message's slot) on the characters it names. Each living one is
    /// given the item's heal (active_items.lua: a percent of the target's
    /// full health, spread over the heal's duration; <see cref="RunHeals"/>).
    /// A new heal replaces one still running.
    /// </summary>
    private void Heal(ScertConnection connection, NetHeal heal)
    {
        if (ReservationOf(connection) is { Alive: true } healer)
            Heal(connection, healer, heal);
    }

    /// <summary>A heal by <paramref name="healer"/>, a person's (from their message) or a bot's (<see cref="BotHeal"/>): the same rules for both.</summary>
    private void Heal(ScertConnection? connection, MagReservation healer, NetHeal heal)
    {
        int item = healer.Carried is { } carried && heal.ItemSlot < carried.Items.Length ? carried.Items[heal.ItemSlot] : -1;
        string? itemName = data.Items.Find(item)?.Name;
        if (data.BattleRules.HealOf(itemName) is not { } rules)
        {
            Log.Warning("{Tag} {Connection}: {Account} healed with slot {Slot} (item {Item} {Name}), which doesn't heal; ignored: {Heal}",
                Tag, connection, healer.AccountName, heal.ItemSlot, item, itemName, heal);
            return;
        }
        foreach (uint target in heal.Targets.Take(NetHeal.MaxTargets))
        {
            if (!NetHit.IsHandle(target) || NetHit.TypeOf(target) != types.Character)
                continue;
            MagReservation? patient = healer.Game.Seats.FirstOrDefault(s => s.CharacterIndex == NetHit.IndexOf(target) && s.CharacterCreated);
            if (patient is not { Alive: true })
                continue;
            if (patient.Incapacitated)
            {
                // "SimCharacter::ApplyDamage: cannot heal incapacitated characters" (1.00 0x7cb2f0): a downed one needs a revive.
                Log.Information("{Tag} {Connection}: {Account} tried to heal downed {Patient}; ignored", Tag, connection, healer.AccountName, patient.AccountName);
                continue;
            }
            float amount = patient.MaxHealth * rules.Percent / 100 * (1 + healer.Modifier("kCharModHealAmount"));
            float rate = rules.Duration > 0 ? amount / rules.Duration : amount * 1000;
            patient.Healing = new HealInProgress(rate, amount, healer, server.Now);
            Log.Information("{Tag} {Connection}: {Account} healed {Patient} with {Item}: {Amount:0.#} health over {Duration} s ({Health:0.#} of {Max:0.#} now)",
                Tag, connection, healer.AccountName, patient.AccountName, itemName, amount, rules.Duration, patient.Health, patient.MaxHealth);
        }
    }

    /// <summary>
    /// Gives out the running heals: each character's share since the last
    /// tick, up to its full health, sent to everyone as its damage model. The
    /// healer is credited (AmountHealedSelf / AmountHealedOther, and battle
    /// experience by the build's ExperienceToHeal*Ratio) when the heal ends.
    /// </summary>
    private void RunHeals()
    {
        try
        {
            BattleRules rules = data.BattleRules;
            foreach (MagGame game in server.Games)
            {
                foreach (MagReservation seat in game.Seats)
                {
                    if (seat.Healing is not { } heal)
                        continue;
                    if (!seat.Alive || seat.Incapacitated)
                    {
                        seat.Healing = null;
                        continue;
                    }
                    uint now = server.Now;
                    float given = Math.Min(Math.Min(heal.Left, heal.Rate * unchecked(now - heal.LastAt) / 1000f), seat.MaxHealth - seat.Health);
                    seat.Health += given;
                    bool done = heal.Left - given <= 0 || seat.Health >= seat.MaxHealth;
                    seat.Healing = done ? null : heal with { Left = heal.Left - given, LastAt = now };
                    MagReservation healer = heal.Healer;
                    if (healer == seat)
                    {
                        healer.AmountHealedSelf += given;
                        healer.BattleExperience += given * rules.Award("ExperienceToHealSelfRatio");
                    }
                    else
                    {
                        healer.AmountHealedOther += given;
                        healer.BattleExperience += given * rules.Award("ExperienceToHealOtherRatio");
                    }
                    if (given > 0)
                    {
                        float health = seat.Health;
                        ToEveryone(game, seat.CharacterIndex, fields => CharacterObject.WriteDamage(fields, fieldsLayout, new DamageModel(health), null), "heal");
                    }
                    if (done)
                    {
                        Log.Information("{Tag}: {Account}'s heal from {Healer} ended at {Health:0.#} of {Max:0.#} health",
                            Tag, seat.AccountName, healer.AccountName, seat.Health, seat.MaxHealth);
                        if (healer.Game == game)
                            SendStats(healer);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Log.Error(exception, "{Tag}: heal failed", Tag);
        }
    }

    /// <summary>A player's scoreboard stats (NetCharacterStats, totals for the game) to everyone in the game.</summary>
    private void SendStats(MagReservation player)
    {
        byte[] message = StatsMessage(player);
        Log.Information("{Tag}: stats of {Account} (character {Character}): {Kills} kills, {Assists} assists, {Deaths} deaths, {Experience} battle experience: {Bytes}",
            Tag, player.AccountName, player.CharacterIndex, player.Kills, player.Assists, player.Deaths, MathF.Floor(player.BattleExperience), Convert.ToHexString(message));
        foreach (MagReservation seat in player.Game.Seats)
            if (seat.Connection is { } connection && seat.CharacterCreated)
                Reply(connection, message);
    }

    /// <summary>A player's NetCharacterStats: their totals for the game, the stats this build has.</summary>
    private byte[] StatsMessage(MagReservation player)
    {
        CharacterStatTypes ids = data.CharacterStats;
        List<(byte, uint)> stats = [];
        foreach ((string name, long value) in MatchStats(player))
            if (ids.Stats.TryGetValue(name, out int id))
                stats.Add(((byte)id, (uint)Math.Clamp(value, 0, uint.MaxValue)));
        return new NetCharacterStats(player.CharacterIndex, stats).Write(version);
    }

    /// <summary>
    /// A player's stats this game, by CharacterStatType name: the scoreboard
    /// counts, the experience (raw, bonuses once the game is over, total), the
    /// time played and spawns, and once the game is over its result
    /// (BattlesCompleted, a win or loss as attacker or defender, major or
    /// minor). The attackers are team 0, the team whose points run the clock
    /// (<see cref="MagGame.AttackingFaction"/>).
    /// </summary>
    private Dictionary<string, long> MatchStats(MagReservation player)
    {
        GameExperience experience = player.FinalExperience
            ?? GameResults.Experience(data.BattleRules, PlayExperience(player), 0, null, new Dictionary<string, float>());
        uint until = player.Game.Score.End?.EndedAt ?? server.Now;
        Dictionary<string, long> stats = new()
        {
            ["EnemiesKilled"] = player.Kills,
            ["Assists"] = player.Assists,
            ["Deaths"] = player.Deaths,
            ["Suicides"] = player.Suicides,
            ["FriendliesKilled"] = player.FriendliesKilled,
            ["KillStreakMax"] = player.KillStreakMax,
            ["AmountHealedSelf"] = (long)player.AmountHealedSelf,
            ["AmountHealedOther"] = (long)player.AmountHealedOther,
            ["Resuscitations"] = player.Resuscitations,
            ["SpawnCount"] = player.SpawnCount,
            ["RepairUnits"] = (long)player.RepairUnits,
            ["BattleExperienceRaw"] = experience.Raw,
            ["BattleExperience"] = experience.Total,
            // the lobby's soldier already has what was handed over
            ["TotalExperience"] = (player.Character?.Experience ?? 0) + experience.Total - player.ExperienceAwarded,
        };
        lock (player.ObjectiveStats)
            foreach ((string stat, int count) in player.ObjectiveStats)
                stats[stat] = count;
        foreach ((string bonus, int value) in experience.Bonuses)
            stats[bonus] = value;
        if (player.EnteredAt is { } entered && (int)(until - entered) > 0)
            stats["TimePlayedSec"] = (until - entered) / 1000;
        if (player.Ribbons is { Count: > 0 } ribbons)
            stats["RibbonCount"] = ribbons.Count;
        if (player.Result is { } result)
        {
            bool won = result is GameResult.MajorVictory or GameResult.MinorVictory;
            stats["BattlesCompleted"] = 1;
            stats[(won ? "WinsAs" : "LossesAs") + (player.Team == 0 ? "Attacker" : "Defender")] = 1;
            stats[result switch
            {
                GameResult.MajorVictory => "MajorVictories",
                GameResult.MinorVictory => "MinorVictories",
                GameResult.MajorDefeat => "MajorDefeats",
                _ => "MinorDefeats",
            }] = 1;
        }
        return stats;
    }

    /// <summary>The whole experience the player earned in play this game.</summary>
    private static int PlayExperience(MagReservation player) => (int)Math.Max(0, MathF.Floor(player.BattleExperience));

    /// <summary>
    /// ConfirmRespawn: the player waits for their team's next spawn wave
    /// (see <see cref="MagGame"/>). The client sends it on its own as soon
    /// as its character is waiting to spawn, unless its spawn screen has
    /// cancelled the request (Respawn_State slot 0x84, 0x679984; 
    /// NetRequest_CancelRespawn 0x4c6688) [C].
    /// </summary>
    /// <returns>Whether the player now waits for a wave (the ConfirmRespawnResult answer).</returns>
    private bool QueueRespawn(ScertConnection connection)
    {
        if (ReservationOf(connection) is not { } seat)
            return false;
        seat.RespawnRequested = true;
        // A downed player asking to respawn is giving up (the client's "press X to
        // bleed out" sends ConfirmRespawn, live 2026-11-02): they die now and take
        // the next wave, instead of waiting out the bleed-out timer.
        if (seat.Incapacitated)
            Die(seat, seat.DownedBy ?? seat, "bled out (gave up)");
        uint wave = seat.Game.NextWave(seat.Team);
        Log.Information("{Tag} {Connection}: {Account} waits to spawn at point {Point}; team {Team}'s next wave in {Seconds:0.0} s",
            Tag, connection, seat.AccountName, seat.SpawnPoint, seat.Team, unchecked((int)(wave - server.Now)) / 1000.0);
        return true;
    }

    /// <summary>
    /// For every game whose team's wave is due: tells every seated player
    /// the team's next wave time (GameState) and respawns that team's
    /// waiting players (character field 9, <see cref="CharacterObject.WriteRespawn"/>).
    /// </summary>
    private void RunWaves()
    {
        try
        {
            foreach (MagGame game in server.Games)
            {
                if (game.Score.End is not null)
                    continue;
                IReadOnlyList<int> due = game.AdvanceWaves(server.Now);
                if (due.Count == 0)
                    continue;
                Dictionary<int, int> spawned = due.ToDictionary(team => team, _ => 0);
                foreach (MagReservation seat in game.Seats)
                {
                    if (seat.IsBot)
                    {
                        // No client to tell the wave time: just the respawn, for everyone else to see.
                        if (seat.RespawnRequested && !seat.Incapacitated && due.Contains(seat.Team))
                        {
                            Respawn(null, seat);
                            if (seat.Alive)
                                spawned[seat.Team]++;
                        }
                        continue;
                    }
                    if (seat.Connection is not { } connection || !seat.GameStateActivated)
                        continue;
                    GameStateObject state = GameStateOf(game);
                    SetSpawnTimes(state, game, due);
                    Reply(connection, BuildUpdate(seat, new FieldUpdateBuilder(types)
                        .Object(types.GameState, GameStateObject.Index, fields => state.Write(fields, activate: false))));
                    // A downed player waits to bleed out or be revived first.
                    if (seat.RespawnRequested && !seat.Incapacitated && due.Contains(seat.Team))
                    {
                        Respawn(connection, seat);
                        if (seat.Alive)
                            spawned[seat.Team]++;
                    }
                }
                ChargeWaves(game, spawned);
            }
        }
        catch (Exception exception)
        {
            Log.Error(exception, "{Tag}: spawn wave failed", Tag);
        }
    }

    /// <summary>
    /// Respawns the player's character, on every client in the game, at their
    /// chosen spawn point, level, with their class's health.
    /// </summary>
    private void Respawn(ScertConnection? connection, MagReservation seat)
    {
        seat.RespawnRequested = false;
        ushort point = SpawnPoints.ForTeam(seat.Level, seat.Team, seat.SpawnPoint, SquadSpawns.DefaultOf(seat.Level, seat.SquadIndex, types), seat.Game.SpawnPointsActive);
        if (point != seat.SpawnPoint)
        {
            Log.Information("{Tag} {Connection}: {Account} (team {Team}) picked spawn point {Picked}, which isn't an active point of their team; spawning at {Point}",
                Tag, connection, seat.AccountName, seat.Team, seat.SpawnPoint, point);
            seat.SpawnPoint = point;
        }
        if (SpawnPoints.Info(seat.Level, seat.SpawnPoint) is not { Position: var position } spawnPoint)
        {
            Log.Warning("{Tag} {Connection}: {Account} picked spawn point {Point}, which {Level} doesn't have; not respawning",
                Tag, connection, seat.AccountName, seat.SpawnPoint, seat.Level);
            return;
        }
        int faction = seat.Character?.Faction ?? GameLevels.Sver;
        CharacterClassInfo? classInfo = data.CharacterClasses.Find(faction, data.CharacterClasses.Mag);
        // kCharModHealth raises the class's health (the client works out the same from the skills sent with the respawn).
        float health = (classInfo?.Health ?? 0) * (1 + seat.Modifier("kCharModHealth"));
        // A drop zone puts the player in the air above it, parachuting [guess: retail flew them in on the
        // point's aircraft first (its aircraftPath, inbound flight time); SimCharacter::Respawn's own
        // state for it isn't read yet]. Elsewhere SetCharacterState(Basic) (0x435fc4).
        int state = spawnPoint.IsParachuteDrop ? data.PlayerStates.IdOf("Parachuting") : data.PlayerStates.Basic;
        // At a spawning vehicle (an APC, a bunker): the seat is taken now, standing where the vehicle
        // is (it may have been driven off its point), and the clients are told of the seat
        // straight after the respawn (MountAfterSpawn).
        var aboard = SpawnInVehicle(seat, seat.SpawnPoint);
        if (aboard is { } inSeat)
            lock (inSeat.Vehicle)
                position = inSeat.Vehicle.Position;
        CharacterSpawn spawn = new(NetCharacterState.Of(state), position, CharacterSpawn.PitchByte(0), CharacterSpawn.YawOf(spawnPoint.Yaw ?? 0),
            new DamageModel(health), InventoryOf(seat, faction), seat.Character?.Skills);
        seat.Alive = true;
        seat.Health = health;
        seat.MaxHealth = health;
        seat.Healing = null;
        seat.BleedsOutAt = null;
        seat.DownedBy = null;
        seat.Attackers.Clear();
        seat.LastSpawn = spawn;
        seat.Carried = spawn.Inventory?.Current;
        seat.Position = position.ToVector();
        seat.Pitch = spawn.Pitch;
        seat.Yaw = spawn.Yaw;
        seat.LastState = null;
        seat.LastFiredAt = null;
        seat.SpawnCount++;
        Log.Information("{Tag} {Connection}: respawning {Account} (character {Character}) at spawn point {Point} of {Level}, {Position}, health {Health}{Drop}",
            Tag, connection, seat.AccountName, seat.CharacterIndex, seat.SpawnPoint, seat.Level, position, health, spawnPoint.IsParachuteDrop ? ", parachuting (drop zone)" : "");
        ToEveryone(seat.Game, seat.CharacterIndex, fields => CharacterObject.WriteRespawn(fields, fieldsLayout, spawn), "respawn");
        if (aboard is { } mount)
            MountAfterSpawn(seat, mount.Vehicle, mount.Seat, mount.Mounted, seat.SpawnCount);
    }

    /// <summary>
    /// The soldier's five loadouts and the one they carry. A loadout the lobby
    /// stored with no items (a new soldier's) is the class's default kit of
    /// the same index from character_class.zpr [guess: what the client offers
    /// a new soldier]; the one carried is the loadout picked in the game, else
    /// the soldier's last used. The handle is left at zero [guess].
    /// </summary>
    private CharacterInventory InventoryOf(MagReservation seat, int faction)
    {
        List<ushort[]> defaults = data.CharacterClasses.Find(faction, data.CharacterClasses.Mag)?.DefaultLoadouts ?? [];
        MagLoadout[] stored = seat.Character?.Loadouts ?? [];
        List<MagLoadout> loadouts = [];
        for (int i = 0; i < CharacterInventory.LoadoutCount; i++)
        {
            MagLoadout? own = i < stored.Length ? stored[i] : null;
            bool empty = own is null || own.Items.All(item => item == MagLoadout.Empty);
            loadouts.Add(!empty ? own! : i < defaults.Count ? new MagLoadout { Items = [.. defaults[i]] } : new MagLoadout());
        }
        int selected = seat.SelectedLoadout ?? seat.Character?.LastUsedLoadout ?? 0;
        if (selected >= loadouts.Count)
            selected = 0;
        MagLoadout current = loadouts[selected];
        if (current.Items.All(item => item == MagLoadout.Empty) && defaults.Count > 0)
            current = new MagLoadout { Items = [.. defaults[0]] };
        seat.InventoryRevision = (byte)(seat.InventoryRevision % InventoryHandle.IdCycle + 1);
        return new CharacterInventory(loadouts, current, new InventoryHandle(seat.InventoryRevision, (byte)selected));
    }

    /// <summary>The client applied corrections to fields it owns (logged; nothing waits on it yet).</summary>
    private void CorrectionsApplied(ScertConnection connection, CorrectionAck ack)
    {
        if (ReservationOf(connection) is { })
            Log.Debug("{Tag} {Connection}: corrections applied: {Entries}", Tag, connection, string.Join(", ", ack.Entries));
    }

    /// <summary>The game state as the game stands: its phase and global flags (the spawn times are added where they change).</summary>
    private GameStateObject GameStateOf(MagGame game) => new()
    {
        TeamSlots = data.NetStructs.Teams,
        Phase = game.Score.Phase,
        GlobalFlags = game.Score.GlobalFlags,
    };

    /// <summary>
    /// Tells the player which spawn point they'll spawn at, as the game's
    /// SimCharacter::SetSpawnPointID did: the pick, or the point it falls back
    /// to (<see cref="SpawnPoints.ForTeam"/>), in the character's spawn point
    /// field (<see cref="CharacterFields.SpawnPointId"/>), which the deploy
    /// screen's preview shows.
    /// </summary>
    private void AcceptSpawnPoint(ScertConnection connection, MagReservation seat)
    {
        if (!seat.CharacterCreated)
            return;
        ushort point = SpawnPoints.ForTeam(seat.Level, seat.Team, seat.SpawnPoint, SquadSpawns.DefaultOf(seat.Level, seat.SquadIndex, types), seat.Game.SpawnPointsActive);
        int field = fieldsLayout.SpawnPointId, bits = fieldsLayout.RangedBits(field);
        uint value = point < 1u << bits ? point : 0u;   // the setter's own clamp
        Dictionary<int, Action<FieldWriter>> fields = new() { [field] = f => f.Value(w => w.WriteBits(value, bits)) };
        byte[] update = BuildUpdate(seat, new FieldUpdateBuilder(types).Object(types.Character, seat.CharacterIndex,
            f => CharacterObject.Write(f, fieldsLayout, fields)));
        Log.Debug("{Tag} {Connection}: spawn point {Point} accepted for {Account}: {Bytes}", Tag, connection, value, seat.AccountName, Convert.ToHexString(update));
        Reply(connection, update);
    }

    /// <summary>Sets the next wave time of <paramref name="teams"/> for spawn manager user class 0 (players).</summary>
    private static void SetSpawnTimes(GameStateObject state, MagGame game, IEnumerable<int> teams)
    {
        foreach (int team in teams)
            state.NextSpawnTime[0, team] = game.NextWave(team);
    }

    /// <summary>Builds an update with the seat's next seqno; seqnos have to grow per client, whichever thread sends.</summary>
    private byte[] BuildUpdate(MagReservation seat, FieldUpdateBuilder builder)
    {
        lock (seat)
            return builder.Build(ids, ++seat.UpdateSequence, server.Now);
    }

    protected override void Disconnected(ScertConnection connection)
    {
        if (ReservationOf(connection) is { } reservation)
        {
            AwardExperience(reservation);
            RecordStats(reservation);
            LeaveVehicle(reservation);
            foreach (PendingMine mine in reservation.Game.RemoveMinesOf(reservation))
                HideProjectile(reservation.Game, mine.Replica);
            reservation.Game.Unseat(reservation);
            reservation.Connection = null;
            if (reservation.CharacterCreated)
                ToEveryone(reservation.Game, reservation.CharacterIndex,
                    fields => CharacterObject.Write(fields, fieldsLayout, new Dictionary<int, Action<FieldWriter>> { [0] = f => f.Bool(false) }), "leaving player's character deactivated");
            // The others no longer have the character, so whoever takes the slot next (the
            // same player rejoining, live 2026-11-02) is shown to them afresh: kept in their
            // Shown sets, a rejoining Deck stayed invisible to the PC.
            foreach (MagReservation other in reservation.Game.Seats)
                lock (other.Shown)
                    other.Shown.Remove(reservation.CharacterIndex);
            Log.Information("{Tag} {Connection}: {Account} left game {Game}", Tag, connection, reservation.AccountName, reservation.GameId);
        }
    }

    /// <summary>
    /// Gives the player's soldier the battle experience earned since the last
    /// award: the end-of-game total once the game is over, else what they
    /// earned in play (when they leave early).
    /// </summary>
    private void AwardExperience(MagReservation seat)
    {
        uint earned = (uint)(seat.FinalExperience?.Total ?? PlayExperience(seat));
        if (earned <= seat.ExperienceAwarded)
            return;
        uint award = earned - seat.ExperienceAwarded;
        seat.ExperienceAwarded = earned;
        Log.Information("{Tag}: {Account} gets {Experience} battle experience", Tag, seat.AccountName, award);
        if (seat.IsBot)
            AwardBotExperience(seat, award); // a bot's soldier is this server's to keep (MagGameComponent.BotSoldiers.cs)
        else
            awardExperience?.Invoke(seat.AccountId, award, seat.Lobby);
    }

    /// <summary>
    /// The game is over for the player: their result, the end-of-game
    /// experience bonuses (<see cref="GameResults.Experience"/>), the
    /// experience handed to their soldier and the game added to their career.
    /// </summary>
    private void Conclude(MagReservation seat)
    {
        if (seat.Game.Score.End is not { } end || seat.Result is not null)
            return;
        seat.Result = GameResults.Of(seat.Team, end);
        CreditEndOfGame(seat);
        if (bonusRates is not null)
            seat.BonusRates = bonusRates(seat.Game.GameType, seat.Game.FactionOf(seat.Team));
        seat.FinalExperience = GameResults.Experience(data.BattleRules, PlayExperience(seat), 0, seat.Result, seat.BonusRates);
        Log.Information("{Tag}: {Account} (team {Team}) game {Game}: {Result}, {Raw} battle experience + {Bonuses} = {Total}",
            Tag, seat.AccountName, seat.Team, seat.GameId, seat.Result, seat.FinalExperience.Raw,
            seat.FinalExperience.Bonuses.Count == 0 ? "no bonus" : string.Join(" + ", seat.FinalExperience.Bonuses.Select(b => $"{b.Value} {b.Key}")),
            seat.FinalExperience.Total);
        AwardExperience(seat);
        seat.Ribbons = data.Awards.RibbonsWon(MatchStats(seat));
        if (seat.Ribbons.Count > 0)
            Log.Information("{Tag}: {Account} won {Ribbons} ({Cash} CP)", Tag, seat.AccountName,
                string.Join(", ", seat.Ribbons.Select(i => data.Awards.Ribbons[i]!.Name)), data.Awards.CashFor(seat.Ribbons));
        RecordStats(seat);
    }

    /// <summary>The player's game to their soldier's career (once; a player leaving early is recorded without a result).</summary>
    private void RecordStats(MagReservation seat)
    {
        if (seat.StatsRecorded || !seat.CharacterCreated)
            return;
        seat.StatsRecorded = true;
        MagGameRecord record = new(seat.AccountId, seat.Game.GameType, seat.Result?.ToString(), MatchStats(seat),
            seat.Ribbons, data.Awards.CashFor(seat.Ribbons ?? []));
        if (seat.IsBot)
            RecordBotGame(seat, record);
        else
            recordGame?.Invoke(record);
    }

    private void Reply(ScertConnection connection, byte[] stream) =>
        connection.Send(RtServerPluginToApp.Single(settings.PluginId, stream));
}
