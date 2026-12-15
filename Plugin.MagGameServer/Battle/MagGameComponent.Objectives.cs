using System.Runtime.CompilerServices;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Transport;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// The level's objectives (Sabotage's uplinks, Acquisition's and Domination's
/// points, the demolition targets): players start and undo them with
/// NetMessageObjectiveMessage, the server answers, times the steps
/// (<see cref="ObjectiveRun"/>) and replicates each objective's state to
/// everyone as its NetObjectGameObjective.
/// </summary>
public sealed partial class MagGameComponent
{
    private ObjectiveFields objectiveLayout => data.NetFields.Objective;
    private ObjectiveStates objectiveStates => data.ObjectiveStates;

    /// <summary>Each game's level scripts (<see cref="ObjectiveScripting"/>), made on first use.</summary>
    private readonly ConditionalWeakTable<MagGame, ObjectiveScripting> _scripting = new();

    private ObjectiveScripting ScriptingFor(MagGame game) => _scripting.GetValue(game, g =>
        new ObjectiveScripting(g.Level, settings.GameScriptsPath, objectiveStates, g.ObjectivesWith(objectiveStates), new ScriptHost(this, g)));

    /// <summary>
    /// An objective changed state: everyone hears it, the player whose step
    /// it ended is told to stop, then the level's hook for the new state runs.
    /// </summary>
    private void Changed(MagGame game, ObjectiveRun run, string by)
    {
        Replicate(game, run, by);
        InformStepEnded(game, run);
        Score(game, run);
        Credit(game, run);
        FollowForwardSpawn(game, run);
        Detonate(game, run);
        RestoreVehicles(game, run);
        ScriptingFor(game).Entered(run, server.Now);
    }

    /// <summary>
    /// A charge going off: the target's own explosion at its position. The
    /// client's Completed plays the effect only from Activated or Deactivating
    /// (2.12 0x514964) [C]; a target a script simply marks done doesn't blow up.
    /// The blast is what destroys a bunker, a vehicle on the objective's spawn
    /// point: DamageValue 3000 through its armour is 180, over its 175 points.
    /// </summary>
    private void Detonate(MagGame game, ObjectiveRun run)
    {
        ObjectiveBlast? blast = run.Info.Blast;
        (byte previous, ushort actor) = run.Previous;
        byte state;
        lock (run)
            state = run.State;
        if (blast is null || state != objectiveStates.Completed || (previous != objectiveStates.Activated && previous != objectiveStates.Deactivating))
            return;
        if (run.Info.Position is not { Length: >= 3 } at)
            return;
        // Whoever armed it, or anyone on the other side if they have since left.
        MagReservation? by = game.Seats.FirstOrDefault(s => s.CharacterIndex == actor) ?? game.Seats.FirstOrDefault(s => s.Team != run.Team);
        if (by is null)
            return;
        Blast(game, new System.Numerics.Vector3(at[0], at[1], at[2]),
            distance => Grenades.Falloff(blast.FullRadius, blast.HalfRadius, distance) * blast.Damage,
            distance => Grenades.Falloff(blast.FullRadius, blast.HalfRadius, distance) * blast.Damage, run.Info.ToString() ?? "objective", by,
            fromObjective: true);
    }

    /// <summary>A repaired objective brings back what stood on its spawn point, as a repaired bunker.</summary>
    private void RestoreVehicles(MagGame game, ObjectiveRun run)
    {
        byte state;
        lock (run)
            state = run.State;
        if (run.Info.ForwardSpawnPoint is not { } point || !objectiveStates.States.TryGetValue("Repaired", out int repaired) || state != repaired)
            return;
        foreach (VehicleRun vehicle in VehiclesOf(game).Where(v => v.SpawnPoint == point && v.Destroyed))
            RespawnVehicle(game, vehicle);
    }

    /// <summary>
    /// A forward spawn follows its objective (<see cref="ObjectiveStates.ForwardSpawnUsable"/>;
    /// SimObjective::ActivateForwardSpawnPoint, 1.00: "objective %d now
    /// activating FSP %d"; DeactivateForwardSpawnPoint puts squads back on
    /// their insertion points) [C: strings]. A point whose vehicle is
    /// destroyed waits for it (<see cref="RemakeVehicle"/>).
    /// </summary>
    private void FollowForwardSpawn(MagGame game, ObjectiveRun run)
    {
        if (run.Info.ForwardSpawnPoint is not { } point)
            return;
        byte state;
        lock (run)
            state = run.State;
        if (objectiveStates.ForwardSpawnUsable(state, SpawnPoints.Info(game.Level, point)?.Active == true) is not { } active)
            return;
        active &= !VehiclesOf(game).Any(v => v.SpawnPoint == point && SpawnsInto(game.Level, v) && v.Destroyed);
        if (game.SetSpawnPointActive(point, active))
            Log.Information("{Tag}: {Objective} is {State}: spawn point {Point} of {Level} is {Usable}",
                Tag, run.Info, objectiveStates.NameOf(state), point, game.Level, active ? "usable" : "not usable");
    }

    /// <summary>
    /// SimObjective::HandleScoring (1.00 0x8100b0): completing an objective
    /// takes its <see cref="ObjectiveInfo.CompletionCost"/> from the team that
    /// owns it, repairing it gives <see cref="ObjectiveInfo.RepairRefund"/>
    /// back; an objective with no owner counts for the acting player's team
    /// ("Owner team is neutral. Setting to character's team") [C].
    /// </summary>
    private void Score(MagGame game, ObjectiveRun run)
    {
        byte state;
        (byte previous, ushort actor) = run.Previous;
        lock (run)
            state = run.State;
        if (state == previous)
            return;
        int points = state == objectiveStates.Completed ? -run.Info.CompletionCost
            : objectiveStates.States.TryGetValue("Repaired", out int repaired) && state == repaired ? run.Info.RepairRefund
            : 0;
        if (points == 0)
            return;
        int? team = (run.Team != ObjectiveRun.NoTeam ? (int?)run.Team : null) ?? game.Seats.FirstOrDefault(s => s.CharacterIndex == (actor != ObjectiveState.NoActor ? actor : run.Actor))?.Team;
        if (team is not { } owner)
            return;
        Log.Information("{Tag}: {Objective} is {State}: team {Team} {Change} {Points} points", Tag, run.Info, objectiveStates.NameOf(state), owner, points < 0 ? "loses" : "gets back", Math.Abs(points));
        ChangePoints(game, owner, points, ScoreChangeReasons.PrimaryObjective);
    }

    /// <summary>
    /// The test knob <see cref="Plugin.Medius.Extensions.Mag.MagMatchmakingSettings.EndGameAfterSeconds"/>:
    /// once the first person has been in the game that long, the team with
    /// the fewest points loses the rest (one NetMessageScoreChange, reason
    /// TimedBleed), and <see cref="AdvanceGame"/> ends the game as it ends any
    /// other, so the clients see the score change, the end-of-game countdown
    /// and the post game a real match end sends.
    /// </summary>
    private void EndEarlyIfDue(MagGame game, uint now)
    {
        if (settings.Matchmaking.EndGameAfterSeconds is var seconds and > 0 && game.Score.End is null
            && EarlyEnd.Due(game.Seats, seconds, now) && game.Score.Trailing is var (team, points) && points > 0)
        {
            Log.Information("{Tag}: game {Game} on {Level}: ending it early (EndGameAfterSeconds {Seconds}): team {Team} loses its last {Points} points",
                Tag, game.Id, game.Level, seconds, team, points);
            ChangePoints(game, team, -points, ScoreChangeReasons.TimedBleed);
        }
    }

    /// <summary>Moves a team's points and tells everyone (NetMessageScoreChange); a team running out ends the game.</summary>
    private void ChangePoints(MagGame game, int team, int delta, byte reason)
    {
        if (game.Score.Change(team, delta, reason) is not { } change)
            return;
        TellScore(game, change);
        AdvanceGame(game);
    }

    /// <summary>
    /// Takes each due team's spawn wave cost from its points (<see cref="GameLevelData.Reinforcement"/>).
    /// The spawn manager (1.00 0x85e9a8) spawns whoever waits, then calls
    /// OnPlayerSpawnWave(team, spawned) for every wave that comes due, even one
    /// nobody spawned in [C]. A team already at 0 isn't charged (2.12 0x697dbc) [C].
    /// </summary>
    /// <param name="spawned">How many spawned in each due team's wave, by team.</param>
    private void ChargeWaves(MagGame game, IReadOnlyDictionary<int, int> spawned)
    {
        foreach ((int team, int count) in spawned)
        {
            if (game.Score.Points[team] == 0)
                continue;
            int teamSize = game.PlayersOn(team);
            (int cost, byte reason) = game.LevelData.Reinforcement(team, count, teamSize);
            Log.Debug("{Tag}: game {Game}: team {Team}'s wave spawned {Count} of {Size}; reinforcement cost {Cost} (reason {Reason})",
                Tag, game.Id, team, count, teamSize, cost, reason);
            ChangePoints(game, team, -cost, reason);
        }
    }

    /// <summary>A death costs the victim's team its PointsLostPerDeath (<see cref="GameLevelData.PointsLostPerDeath"/>).</summary>
    private void ChargeDeath(MagReservation victim)
    {
        if (victim.Game.LevelData.PointsLostPerDeath(victim.Team) is var lost and > 0)
            ChangePoints(victim.Game, victim.Team, -lost, ScoreChangeReasons.Death);
    }

    private void TellScore(MagGame game, PointsChange change)
    {
        byte[] message = new NetScoreChange(change.Team, change.Points, change.Reason).Write(ids, data.NetStructs.CharacterInfoTeamBits);
        if (change.Reason != ScoreChangeReasons.TimedBleed || change.Points % 60 == 0)
            Log.Information("{Tag}: game {Game}: team {Team} has {Points} points (reason {Reason}): {Bytes}", Tag, game.Id, change.Team, change.Points, change.Reason, Convert.ToHexString(message));
        foreach (MagReservation seat in game.Seats)
            if (seat.Connection is { } connection && seat.GameStateActivated)
                Reply(connection, message);
    }

    /// <summary>Ends the game once a team is out of points, and moves it on to the post game after EndGameDelay; everyone gets the new phase.</summary>
    private void AdvanceGame(MagGame game)
    {
        if (!game.Score.Advance(server.Now))
            return;
        GameScore score = game.Score;
        if (score.End is { } end)
            Log.Information("{Tag}: game {Game} on {Level}: phase {Phase}; team {Winner} wins ({Victory}), points {Points}",
                Tag, game.Id, game.Level, score.Phase, end.Winner, end.MajorVictory ? "major victory" : "minor victory", string.Join("/", score.Points));
        SendGameStateToAll(game);
        if (score.Phase == GameStateObject.PhaseEndOfGameCountdown)
        {
            if (score.End is { } ended)
                BotsOf(game)?.OnGameEnd(ended.Winner, game.TeamCount);
            foreach (MagReservation seat in game.Seats)
                SendEndOfGame(seat);
        }
        else if (score.Phase == GameStateObject.PhasePostGame)
        {
            // the bonuses are the contracts held when the game ended, before this win moves them
            foreach (MagReservation seat in game.Seats)
                Conclude(seat);
            if (score.End is { } won)
                recordWin?.Invoke(game.GameType, game.FactionOf(won.Winner), won.MajorVictory);
            foreach (MagReservation seat in game.Seats)
                SendResults(seat);
        }
    }

    /// <summary>
    /// The final scoreboard to a player once the post game has begun: every
    /// character's stats, then NetMessageCharacterStatsComplete, which lets
    /// the post game screen be left (<see cref="GameWriters.CharacterStatsComplete"/>).
    /// To everyone at the post game, and to a player whose game state is
    /// activated after it (retail sent results to a client joining after the
    /// end, "joined after game end, sending results", 1.00 0x79bd8c) [C].
    /// Retail sent the MVPs (NetMessageGameMvp) first; that isn't sent yet.
    /// </summary>
    private void SendResults(MagReservation seat)
    {
        MagGame game = seat.Game;
        if (seat.Connection is not { } connection || !seat.GameStateActivated || game.Score.Phase != GameStateObject.PhasePostGame)
            return;
        // the player's own ribbons first, as the game server's 0x73bfa4 did before their stats
        if (seat.Ribbons is { Count: > 0 } ribbons)
            Reply(connection, GameWriters.CharacterGameAwards(ids, ribbons));
        foreach (MagReservation player in game.Seats)
            if (player.CharacterCreated)
                Reply(connection, StatsMessage(player));
        Log.Information("{Tag} {Connection}: the scoreboard of game {Game} is final for {Account}", Tag, connection, game.Id, seat.AccountName);
        Reply(connection, GameWriters.CharacterStatsComplete(ids));
    }

    /// <summary>NetMessageEndOfGame to a player, once the game has ended (from EndGame to everyone, or to a player joining after).</summary>
    private void SendEndOfGame(MagReservation seat)
    {
        if (seat.Connection is not { } connection || !seat.GameStateActivated || seat.Game.Score.End is not { } end)
            return;
        byte[] message = new NetEndOfGame(end.Winner, end.MajorVictory, end.PostGameAt).Write(ids, data.NetStructs.CharacterInfoTeamBits);
        Log.Information("{Tag} {Connection}: telling {Account} game {Game} is over (team {Winner} won, countdown ends at {EndsAt}): {Bytes}",
            Tag, connection, seat.AccountName, seat.GameId, end.Winner, end.PostGameAt, Convert.ToHexString(message));
        Reply(connection, message);
    }

    /// <summary>The game state's phase and flags to everyone who has it.</summary>
    private void SendGameStateToAll(MagGame game)
    {
        foreach (MagReservation seat in game.Seats)
        {
            if (seat.Connection is not { } connection || !seat.GameStateActivated)
                continue;
            GameStateObject state = GameStateOf(game);
            Reply(connection, BuildUpdate(seat, new FieldUpdateBuilder(types)
                .Object(types.GameState, GameStateObject.Index, fields => state.Write(fields, activate: false))));
        }
    }

    /// <summary>
    /// The objective left a step someone was working (arming, defusing,
    /// retaking), however it ended, their timer, a script or letting go: their
    /// client gets ActivatingExit, as every worked state's OnStateExit sent it
    /// through SimObjective::InformClientOnActivatingExit "to client %u"
    /// (1.00: SecureAndHold Activating 0x840b54, Deactivating 0x8401e8,
    /// Retaking 0x83f6c4, CancelRetaken 0x83d460, and the other classes') [C].
    /// Not told after letting go, the player's console kept waiting and the
    /// objective couldn't be worked again (live, 2026-11-03 23:04).
    /// </summary>
    private void InformStepEnded(MagGame game, ObjectiveRun run)
    {
        (byte state, ushort actor) = run.Previous;
        if (actor == ObjectiveState.NoActor || state == run.State || ObjectiveRun.StepOf(state, objectiveStates) is not { Worked: true })
            return;
        if (game.Seats.FirstOrDefault(s => s.CharacterIndex == actor && s.Connection is not null) is not { Connection: { } connection } seat)
            return;
        NetObjectiveMessage exit = new(ObjectiveObject.ObjectId(types.Objective, run.Info.Index), ObjectiveEvents.ActivatingExit, actor, 0);
        Log.Information("{Tag} {Connection}: telling {Account} their {Step} of {Objective} is over (now {State})",
            Tag, connection, seat.AccountName, objectiveStates.NameOf(state), run.Info, objectiveStates.NameOf(run.State));
        Reply(connection, exit.Write(ids));
    }

    /// <summary>What a level script sets: states applied like any other change, the game's bleed and flags.</summary>
    private sealed class ScriptHost(MagGameComponent component, MagGame game) : IObjectiveScriptHost
    {
        public int TeamCount => game.TeamCount;

        public uint Now => component.server.Now;

        public void SetObjectiveState(ObjectiveRun run, byte state, string by)
        {
            bool changed;
            lock (run)
                changed = run.ForceState(state, component.server.Now, component.objectiveStates);
            if (changed)
                component.Changed(game, run, by);
        }

        public void SetScoreBleed(int team, uint interval, int amount) =>
            game.Score.SetBleed(team, interval, amount, component.server.Now);

        public void SetGlobalFlag(int flag, bool value)
        {
            if (game.Score.SetFlag(flag, value))
                component.SendGameStateToAll(game);
        }

        public void ChangeTeamScore(int team, int amount) =>
            component.ChangePoints(game, team, amount, ScoreChangeReasons.PrimaryObjective);

        public void ObjectiveChanged(ObjectiveRun run) => component.Replicate(game, run, "script");
    }

    private void Objective(ScertConnection connection, NetObjectiveMessage message, byte[] raw)
    {
        if (ReservationOf(connection) is not { } seat)
            return;
        IReadOnlyList<ObjectiveRun> objectives = seat.Game.ObjectivesWith(objectiveStates);
        Log.Information("{Tag} {Connection}: {Account} (character {Character}) objective message: event {Event}, object 0x{Object:X8}, actor {Actor}, trigger {Trigger} ({Bytes})",
            Tag, connection, seat.AccountName, seat.CharacterIndex, message.Event, message.Objective, message.Actor, message.Trigger, Convert.ToHexString(raw));
        if (message.ObjectiveType != types.Objective || message.ObjectiveIndex >= objectives.Count)
        {
            Log.Warning("{Tag} {Connection}: object 0x{Object:X8} isn't one of {Level}'s {Count} objectives (type {Type})",
                Tag, connection, message.Objective, seat.Game.Level, objectives.Count, types.Objective);
            if (message.Event is ObjectiveEvents.StartActivating or ObjectiveEvents.StartDeactivating)
                Answer(connection, message, ObjectiveEvents.Deny);
            return;
        }
        ObjectiveRun run = objectives[message.ObjectiveIndex];
        uint now = server.Now;
        bool released = false;
        lock (run)
        {
            switch (message.Event)
            {
                case ObjectiveEvents.StartActivating:
                case ObjectiveEvents.StartDeactivating:
                    bool activating = message.Event == ObjectiveEvents.StartActivating;
                    if ((activating ? WhyNotActivate(seat, run) : WhyNotDeactivate(seat, run)) is { } refusal)
                    {
                        Log.Information("{Tag} {Connection}: {Account} can't {Step} {Objective}: {Reason}",
                            Tag, connection, seat.AccountName, activating ? "activate" : "deactivate", run.Info, refusal);
                        Answer(connection, message, ObjectiveEvents.Deny);
                        return;
                    }
                    Answer(connection, message, ObjectiveEvents.Accept);
                    run.Start(activating, objectiveStates, seat.CharacterIndex, now, DemolitionScale(seat, run));
                    break;

                case ObjectiveEvents.ActionRelease:
                    released = run.Actor == seat.CharacterIndex && run.Abandon(objectiveStates, now);
                    break;

                default:
                    Log.Warning("{Tag} {Connection}: unknown objective event {Event}", Tag, connection, message.Event);
                    return;
            }
        }
        if (message.Event != ObjectiveEvents.ActionRelease)
            Changed(seat.Game, run, seat.AccountName);
        else
        {
            // SimObjective::HandleReleaseAction (1.00 0x807358): the release
            // (OnRelease, whose state exit tells the actor to stop), then an
            // Accept echoing the actor and trigger, "acking objective release
            // request", sent even when nothing was being worked. The client
            // holds the objective "released while action ack pending" until
            // then: unanswered, it never started it again (live, 2026-11-03 23:27) [C].
            if (released)
                Changed(seat.Game, run, seat.AccountName);
            Answer(connection, message, ObjectiveEvents.Accept);
        }
    }

    /// <summary>
    /// What an objective's change earned: the stats and experience of
    /// <see cref="ObjectiveAwards.ForChange"/> for the player who acted (retail
    /// took the player from the objective's actor, 2.12 0x73d658), and the
    /// repaired stat for everyone who worked on a finished repair. A change
    /// with no actor (a level script, repairers walking off) earns nothing.
    /// </summary>
    private void Credit(MagGame game, ObjectiveRun run)
    {
        byte state;
        ushort actor;
        IReadOnlyList<ushort> repairers;
        lock (run)
            (state, actor, repairers) = (run.State, run.Actor, run.RepairedBy);
        byte previous = run.Previous.State;
        if (state == previous)
            return;
        string from = objectiveStates.NameOf(previous), to = objectiveStates.NameOf(state);
        bool escort = run.Info.ForwardSpawnPoint is { } point && SpawnPoints.Info(game.Level, point)?.TypeName == ObjectiveAwards.EscortSpawnType;
        if (actor != ObjectiveState.NoActor && game.Seats.FirstOrDefault(s => s.CharacterIndex == actor) is { } worker)
            Credit(worker, run, ObjectiveAwards.ForChange(run.Info, from, to, escort, game.GameType));
        if (ObjectiveAwards.ForRepair(run.Info, from, to) is { } repaired)
            foreach (MagReservation seat in game.Seats.Where(s => repairers.Contains(s.CharacterIndex)))
                Credit(seat, run, [repaired]);
    }

    /// <summary>Counts each stat for the player, pays what it is worth (<see cref="ObjectiveAwards.AwardOf"/>) and shows it on the scoreboard.</summary>
    private void Credit(MagReservation seat, ObjectiveRun? run, IReadOnlyList<string> stats)
    {
        if (stats.Count == 0)
            return;
        float experience = 0;
        lock (seat.ObjectiveStats)
            foreach (string stat in stats)
            {
                seat.ObjectiveStats[stat] = seat.ObjectiveStats.GetValueOrDefault(stat) + 1;
                experience += ObjectiveAwards.AwardOf(stat) is { } award ? data.BattleRules.Award(award) : 0;
            }
        seat.BattleExperience += experience;
        Log.Information("{Tag}: {Account} gets {Stats} for {Objective}: {Experience:0.#} experience", Tag, seat.AccountName, string.Join(", ", stats),
            run?.Info.ToString() ?? "the game's end", experience);
        if (seat.Result is null)
            SendStats(seat);
    }

    /// <summary>
    /// The end of a player's game: their squad's objectives, as they stand
    /// (retail's 2.12 0x761e90, called from the player's finalize 0x7636c4 before
    /// the experience is totalled) [C]. Each counts once however often its
    /// squad list names it, which <see cref="SquadSpawns.ObjectivesOf"/> sees to.
    /// </summary>
    private void CreditEndOfGame(MagReservation seat)
    {
        IReadOnlyList<ObjectiveRun> objectives = seat.Game.ObjectivesWith(objectiveStates);
        List<string> stats = [];
        foreach (ushort index in SquadSpawns.ObjectivesOf(seat.Level, seat.SquadIndex, types))
            if (index < objectives.Count && objectives[index] is var run
                && ObjectiveAwards.AtEndOfGame(run.Info, seat.Team, objectiveStates.NameOf(run.State)) is { } stat)
                stats.Add(stat);
        Credit(seat, null, stats);
    }

    /// <summary>
    /// The points each repairer restored: their RepairUnits, each worth
    /// ExperiencePerRepairUnit (0.3). Patch 2.00 made repairing "3 per 10
    /// points" (wiki Patch Updates), so a unit is a point of the objective's
    /// health; here a point of its integrity's 100 [guess: the scale].
    /// </summary>
    private void CreditRepairs(MagGame game, IReadOnlyDictionary<ushort, float> points)
    {
        if (points.Count == 0)
            return;
        float experience = data.BattleRules.Award("ExperiencePerRepairUnit");
        foreach (MagReservation seat in game.Seats)
            if (points.TryGetValue(seat.CharacterIndex, out float restored))
            {
                seat.RepairUnits += restored;
                seat.BattleExperience += restored * experience;
            }
    }

    /// <summary>
    /// NetMessageRepair: a player's repair kit hit an object (its id, then two
    /// float vectors, not read). A destroyed objective of their own team that
    /// can be repaired starts or keeps being repaired (<see cref="ObjectiveRun.Repair"/>),
    /// the repairer counting 1 + kCharModRepairAmount (Improved Repairing).
    /// Retail's handler (1.00 0x7d7290) added a repair
    /// instance for the character (SimObjective::AddRepairInstance 0x80533c)
    /// after the objective's team check [C]. A vehicle (or its turret) is
    /// repaired since 2026-12-01 (<see cref="RepairVehicle"/>); other objects
    /// are only logged.
    /// </summary>
    private void Repair(ScertConnection connection, uint objectId, byte[] raw)
    {
        if (ReservationOf(connection) is not { } seat)
            return;
        Repair(connection, seat, objectId, raw);
    }

    /// <summary>A bot's repair kit on a structure (WO-v2-equipment item 3): the person's NetMessageRepair path, by the objective's handle.</summary>
    internal void BotRepair(MagReservation seat, ObjectiveRun run) =>
        Repair(null, seat, ((uint)types.Objective << 24) | NetHit.HandleFlag | run.Info.Index, []);

    private void Repair(ScertConnection? connection, MagReservation seat, uint objectId, byte[] raw)
    {
        int type = (int)(objectId >> 24);
        ushort index = (ushort)objectId;
        IReadOnlyList<ObjectiveRun> objectives = seat.Game.ObjectivesWith(objectiveStates);
        if (type != types.Objective && VehicleHit(seat.Game, type, index) is { } vehicle)
        {
            RepairVehicle(connection, seat, vehicle); // a vehicle (2026-12-01, MagGameComponent.Armour.cs)
            return;
        }
        if (type != types.Objective || index >= objectives.Count)
        {
            Log.Debug("{Tag} {Connection}: {Account} repairs object 0x{Object:X8}, which isn't an objective ({Bytes})",
                Tag, connection, seat.AccountName, objectId, Convert.ToHexString(raw));
            return;
        }
        ObjectiveRun run = objectives[index];
        string? refusal = !seat.Alive || seat.Incapacitated ? "not alive"
            : run.Info.CanRepair != true ? "it can't be repaired"
            : run.Team != seat.Team ? $"team {run.Team} owns it"
            : null;
        if (refusal is not null)
        {
            Log.Debug("{Tag} {Connection}: {Account} can't repair {Objective}: {Reason}", Tag, connection, seat.AccountName, run.Info, refusal);
            return;
        }
        bool started;
        lock (run)
            started = run.Repair(objectiveStates, seat.CharacterIndex, server.Now, 1 + seat.Modifier("kCharModRepairAmount"));
        if (started)
            Changed(seat.Game, run, seat.AccountName);
    }

    /// <summary>Why <paramref name="seat"/> can't start <paramref name="run"/>, or null if they can: alive, not the owners, and an activate starts a step from its state (arming; on an uplink being retaken, cancelling the retake).</summary>
    private string? WhyNotActivate(MagReservation seat, ObjectiveRun run)
    {
        if (!seat.Alive || seat.Incapacitated)
            return "not alive";
        if (run.Info.Active == false)
            return "the objective isn't active in this level";
        if (!run.MayWork(seat.Team, TeamOf(seat.Game, run.Actor), objectiveStates))
            return $"team {seat.Team} may not take it from team {run.Team}";
        if (run.StartTarget(activate: true, objectiveStates) is null)
            return $"it is {objectiveStates.NameOf(run.State)}";
        return null;
    }

    /// <summary>Why <paramref name="seat"/> can't undo <paramref name="run"/>, or null if they can: alive, its owners, it can be undone, and a deactivate starts a step from its state (defusing; on a held uplink, retaking it).</summary>
    private string? WhyNotDeactivate(MagReservation seat, ObjectiveRun run)
    {
        if (!seat.Alive || seat.Incapacitated)
            return "not alive";
        if (run.Team != ObjectiveRun.NoTeam && run.Team != seat.Team && !IsContested(seat, run))
            return $"team {run.Team} owns it";
        if (run.Info.CanDeactivate == false)
            return "it can't be deactivated";
        if (run.StartTarget(activate: false, objectiveStates) is null)
            return $"it is {objectiveStates.NameOf(run.State)}";
        return null;
    }

    /// <summary>A team that isn't the owner undoing someone else's capture in a game of three teams: it ends with them capturing it (<see cref="ObjectiveRun.Advance"/>).</summary>
    private bool IsContested(MagReservation seat, ObjectiveRun run) =>
        run.State == objectiveStates.Activated && TeamOf(seat.Game, run.Actor) is { } capturing && capturing != seat.Team;

    /// <summary>A character's team, if they're in the game.</summary>
    private static int? TeamOf(MagGame game, ushort character) =>
        character == ObjectiveState.NoActor ? null : game.Seats.FirstOrDefault(s => s.CharacterIndex == character)?.Team;

    /// <summary>The server's answer to a start, echoing the objective, actor and trigger.</summary>
    private void Answer(ScertConnection connection, NetObjectiveMessage request, byte answer) =>
        Reply(connection, (request with { Event = answer }).Write(ids));

    /// <summary>Ends the timed steps that are due, runs the scripts' delayed calls and the score bleed, and ends the game when it's over.</summary>
    private void RunObjectives()
    {
        try
        {
            uint now = server.Now;
            foreach (MagGame game in server.Games)
            {
                foreach (ObjectiveRun run in game.ObjectivesWith(objectiveStates))
                {
                    bool changed;
                    ObjectiveRun.RepairStep repair;
                    lock (run)
                    {
                        changed = run.Advance(objectiveStates, now, character => TeamOf(game, character));
                        repair = run.AdvanceRepair(objectiveStates, now);
                    }
                    if (changed)
                        Changed(game, run, "the timer");
                    CreditRepairs(game, repair.Points);
                    if (repair.State)
                        Changed(game, run, run.State == objectiveStates.Completed ? "the repairers stopping" : "the repair");
                    else if (repair.Integrity)
                        Replicate(game, run, $"the repair ({run.RepairProgress:P0})");
                }
                if (unchecked((int)(now - game.StartTime)) >= 0)
                    ScriptingFor(game).StartMission(game.ObjectivesWith(objectiveStates), now);
                ScriptingFor(game).RunDue(now);
                foreach (PointsChange change in game.Score.RunBleed(now))
                    TellScore(game, change);
                EndEarlyIfDue(game, now);
                AdvanceGame(game);
            }
        }
        catch (Exception exception)
        {
            Log.Error(exception, "{Tag}: objectives failed", Tag);
        }
    }

    /// <summary>Sends an objective's state to everyone in the game.</summary>
    private void Replicate(MagGame game, ObjectiveRun run, string by)
    {
        Log.Information("{Tag}: {Objective} in {Level} is {State} (actor {Actor}, sequence {Sequence}, by {By})",
            Tag, run.Info, game.Level, objectiveStates.NameOf(run.State), run.Actor, run.Sequence, by);
        foreach (MagReservation seat in game.Seats)
        {
            if (seat.Connection is not { } connection || !seat.EnteredGame)
                continue;
            byte[] update = BuildUpdate(seat, new FieldUpdateBuilder(types).Object(types.Objective, run.Info.Index, WriteObjective(run)));
            Log.Debug("{Tag} {Connection}: objective {Index}: {Bytes}", Tag, connection, run.Info.Index, Convert.ToHexString(update));
            Reply(connection, update);
        }
    }

    /// <summary>
    /// Every objective's state, for a player who has just entered the game:
    /// the level's initial state, or what play has made of it. Until
    /// 2026-11-02 nothing was sent and the uplinks of Sabotage showed on the
    /// HUD but weren't in the world: an objective plays its state's sequence
    /// (which places its model) when it resolves a net update
    /// (ClientObjective*::ResolveNetObjectUpdate, e.g. 1.00 0x5d2aa4), and the
    /// client's own copy never got one [guess, to be confirmed live].
    /// </summary>
    private void SendObjectives(MagReservation seat)
    {
        if (seat.Connection is not { } connection)
            return;
        IReadOnlyList<ObjectiveRun> objectives = seat.Game.ObjectivesWith(objectiveStates);
        if (objectives.Count == 0)
            return;
        FieldUpdateBuilder builder = new(types);
        foreach (ObjectiveRun run in objectives)
            builder.Object(types.Objective, run.Info.Index, WriteObjective(run));
        byte[] update = BuildUpdate(seat, builder);
        Log.Information("{Tag} {Connection}: sending {Level}'s {Count} objectives to {Account} ({Touched} changed in play): {Bytes}",
            Tag, connection, seat.Game.Level, objectives.Count, seat.AccountName, objectives.Count(r => r.Touched), Convert.ToHexString(update));
        Reply(connection, update);
    }

    private Action<FieldWriter> WriteObjective(ObjectiveRun run)
    {
        ObjectiveState state;
        uint? activation, deactivation, sequenceAt;
        byte integrity;
        bool? repaired;
        int? sequence;
        lock (run)
        {
            (state, activation, deactivation, integrity, repaired) = (run.Net, run.ActivationTime, run.DeactivationTime, run.Integrity, run.Repaired);
            (sequence, sequenceAt) = run.Sequence == ObjectiveRun.NoSequence ? (null, null) : ((int?)run.Sequence, (uint?)run.SequenceAt);
        }
        return fields => ObjectiveObject.Write(fields, objectiveLayout, data.NetStructs.StateActor, state, activation, deactivation, integrity, repaired, sequence, sequenceAt);
    }
}
