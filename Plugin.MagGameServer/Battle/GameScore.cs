namespace Plugin.MagGameServer.Battle;

/// <summary>
/// ScoreChangeReason, why a team's points changed (NetMessageScoreChange's
/// reason, 3 bits, anything above 6 sent as 0). No registration of the
/// names was found; the values are the ones the game's server passes
/// (1.00): Death 6 (SimGameState's death scoring, 0x7e89e4), TimedBleed 4
/// (the bleed tick 0x7eb64c), PrimaryObjective 3 (SimObjective::HandleScoring,
/// 0x8106d0) [C], which put the names in the order the ELF stores them
/// (kScoreChangeLightReinforcement first, kScoreChangeDeath last) [C for
/// 3, 4, 6; the rest follow that order].
/// </summary>
public static class ScoreChangeReasons
{
    public const byte LightReinforcement = 0;
    public const byte MediumReinforcement = 1;
    public const byte HeavyReinforcement = 2;
    public const byte PrimaryObjective = 3;
    public const byte TimedBleed = 4;
    public const byte Initial = 5;
    public const byte Death = 6;
}

/// <summary>A team's points after a change, and why.</summary>
public readonly record struct PointsChange(int Team, int Points, byte Reason);

/// <summary>How a game ended: who won, whether by a major victory, and when it ends for good.</summary>
public readonly record struct GameEnd(int Winner, bool MajorVictory, uint EndedAt, uint PostGameAt);

/// <summary>
/// A game's score as the game's own server keeps it (SimGameState): each
/// team's points, the score bleed level scripts set, the global flags, and
/// the end of the game.
/// </summary>
/// <remarks>
/// <para>Points. Each team starts with its StartingPoints (1.00 table
/// 0x1de05d0: points at +0, +4, starting points at +0xa, +0xc). A change
/// (ChangeTeamPoints, 0x7e7bc8) to a team with 0 points that would add is
/// discarded; otherwise the points move, stop at 0, and everyone is told
/// with NetMessageScoreChange (team, new total, reason) [C].</para>
/// <para>Bleed. Game_SetScoreBleed(seconds, amount, team) (the Lua binding
/// 0x7bfaa8 scales seconds by 1000; SimGameState 0x7eb310) keeps an
/// interval, an amount and a next time per team; 0 for either stops the
/// bleed, otherwise the next time is now + interval or the time already
/// set, whichever is sooner. Each tick past it (0x7eb64c) takes the amount
/// from the team (reason TimedBleed) and moves the time on by the interval
/// [C]. Sabotage's attackers start with 1200 points and bleed 1 a second:
/// the 20-minute clock; arming C holds it (bleed 0) [C: scripts; that the
/// HUD's clock shows these points is a guess].</para>
/// <para>The end. MagSimGameState's "game goes on" (0x9414cc) is both
/// teams having points; when one runs out SimGameState::Update (0x7e6d74)
/// ends the game (EndGame 0x7e644c): the winner is team 1 if team 0 ran out
/// and team 0 otherwise, a major victory if the winner kept at least
/// MajorVictoryPercent of its starting points, the game state goes to the
/// end-of-game countdown (3), and EndGameDelay later to the post game (4) [C].
/// In 2.12 (MagSimGameState 0x7559a0, winner 0x6979e8) the game also ends at
/// its ClockEndGameTime, the winner is the team with the most points, and in
/// Escalation, where a team's meter fills as its points fall, the team with
/// the fewest (slot 0x84, 0x75595c, is 0 for game type 1) [C].</para>
/// </remarks>
public sealed class GameScore
{
    private readonly ushort[] _starting;
    private readonly int[] _points;
    private readonly Bleed[] _bleeds;
    private readonly int _majorVictoryPercent;
    private readonly uint _endGameDelay;
    private readonly uint? _clockEndsAt;
    private readonly bool _lowestWins;
    private readonly object _lock = new();

    private struct Bleed
    {
        public uint Interval;
        public int Amount;
        public uint Next;
    }

    /// <param name="startingPoints">Each team's StartingPoints.</param>
    /// <param name="majorVictoryPercent">MajorVictoryPercent from the rules.</param>
    /// <param name="endGameDelay">EndGameDelay from the rules (ms).</param>
    /// <param name="clockEndsAt">When the rules' ClockEndGameTime runs out, on the server clock; null without one.</param>
    /// <param name="lowestWins">The team with the fewest points wins, a major victory at 0: Escalation.</param>
    public GameScore(IReadOnlyList<ushort> startingPoints, int majorVictoryPercent, uint endGameDelay, uint? clockEndsAt = null, bool lowestWins = false)
    {
        _starting = [.. startingPoints];
        _points = [.. startingPoints.Select(p => (int)p)];
        _bleeds = new Bleed[startingPoints.Count];
        _majorVictoryPercent = majorVictoryPercent;
        _endGameDelay = endGameDelay;
        _clockEndsAt = clockEndsAt;
        _lowestWins = lowestWins;
    }

    /// <summary>When the game's clock runs out (server clock, ms); null if only points end it.</summary>
    public uint? ClockEndsAt => _clockEndsAt;

    public int TeamCount => _points.Length;

    /// <summary>Each team's points now (what ClientGameInfo sends a player joining late).</summary>
    public ushort[] Points
    {
        get { lock (_lock) return [.. _points.Select(p => (ushort)p)]; }
    }

    public ushort[] StartingPoints => [.. _starting];

    /// <summary>The global flags (Game_SetGlobalFlag) as the game state's u8 holds them: bit n is flag n.</summary>
    public byte GlobalFlags { get; private set; }

    /// <summary>The game state's phase: <see cref="Protocol.GameStateObject.PhaseReady"/> while it's played, then the end's.</summary>
    public ushort Phase { get; private set; } = Protocol.GameStateObject.PhaseReady;

    /// <summary>How the game ended, once it has.</summary>
    public GameEnd? End { get; private set; }

    /// <summary>The team with the fewest points (the first of those tied) and its points.</summary>
    public (int Team, int Points) Trailing
    {
        get
        {
            lock (_lock)
            {
                int fewest = _points.Min();
                return (Array.IndexOf(_points, fewest), fewest);
            }
        }
    }

    /// <summary>Moves a team's points by <paramref name="delta"/>; null when nothing changed (no points to add to, a zero change, or the game is over).</summary>
    public PointsChange? Change(int team, int delta, byte reason)
    {
        lock (_lock)
        {
            if (End is not null || delta == 0 || team < 0 || team >= _points.Length)
                return null;
            if (delta > 0 && _points[team] == 0)
                return null;
            _points[team] = Math.Max(0, _points[team] + delta);
            return new PointsChange(team, _points[team], reason);
        }
    }

    /// <summary>Game_SetScoreBleed: <paramref name="team"/> loses <paramref name="amount"/> every <paramref name="interval"/> ms; 0 for either stops it.</summary>
    public void SetBleed(int team, uint interval, int amount, uint now)
    {
        lock (_lock)
        {
            if (team < 0 || team >= _bleeds.Length)
                return;
            ref Bleed bleed = ref _bleeds[team];
            bleed.Interval = interval;
            bleed.Amount = amount;
            if (interval == 0 || amount == 0)
            {
                bleed.Next = 0;
                return;
            }
            uint next = now + interval;
            if (bleed.Next == 0 || unchecked((int)(next - bleed.Next)) < 0)
                bleed.Next = next;
        }
    }

    /// <summary>The bleed a team is set to, as (interval ms, amount); (0, 0) for none.</summary>
    public (uint Interval, int Amount) BleedOf(int team)
    {
        lock (_lock)
            return _bleeds[team].Next == 0 ? (0, 0) : (_bleeds[team].Interval, _bleeds[team].Amount);
    }

    /// <summary>Takes the bleeds that are due by <paramref name="now"/> and returns the changes they made.</summary>
    public IReadOnlyList<PointsChange> RunBleed(uint now)
    {
        List<PointsChange> changes = [];
        for (int team = 0; team < _bleeds.Length; team++)
        {
            int amount;
            lock (_lock)
            {
                ref Bleed bleed = ref _bleeds[team];
                if (bleed.Next == 0 || unchecked((int)(now - bleed.Next)) <= 0)
                    continue;
                amount = bleed.Amount;
                bleed.Next += bleed.Interval;
            }
            if (Change(team, -amount, ScoreChangeReasons.TimedBleed) is { } change)
                changes.Add(change);
        }
        return changes;
    }

    /// <summary>Sets or clears global flag <paramref name="flag"/>; true if that changed the flags.</summary>
    public bool SetFlag(int flag, bool value)
    {
        if (flag < 0 || flag >= 8)
            throw new ArgumentOutOfRangeException(nameof(flag), flag, "the game state's flags are a u8");
        lock (_lock)
        {
            byte flags = value ? (byte)(GlobalFlags | (1 << flag)) : (byte)(GlobalFlags & ~(1 << flag));
            if (flags == GlobalFlags)
                return false;
            GlobalFlags = flags;
            return true;
        }
    }

    /// <summary>
    /// Ends the game when a team has run out of points or the clock has, and moves it on to the
    /// post game when the end's delay is over; true when the phase changed.
    /// </summary>
    public bool Advance(uint now)
    {
        lock (_lock)
        {
            if (End is null)
            {
                bool outOfTime = _clockEndsAt is { } clock && unchecked((int)(now - clock)) >= 0;
                if (!outOfTime && _points.All(p => p > 0))
                    return false;
                int best = _lowestWins ? _points.Min() : _points.Max();
                int winner = Array.IndexOf(_points, best);
                bool major = _lowestWins ? best == 0
                    : _starting[winner] > 0 && _points[winner] * 100 >= _majorVictoryPercent * _starting[winner];
                End = new GameEnd(winner, major, now, now + _endGameDelay);
                Phase = Protocol.GameStateObject.PhaseEndOfGameCountdown;
                return true;
            }
            if (Phase == Protocol.GameStateObject.PhaseEndOfGameCountdown && unchecked((int)(now - End.Value.PostGameAt)) >= 0)
            {
                Phase = Protocol.GameStateObject.PhasePostGame;
                return true;
            }
            return false;
        }
    }
}

/// <summary>When <see cref="Plugin.Medius.Extensions.Mag.MagMatchmakingSettings.EndGameAfterSeconds"/> ends a game.</summary>
internal static class EarlyEnd
{
    /// <summary>Whether a person (not a bot) entered the game at least <paramref name="seconds"/> before <paramref name="now"/> (server ms).</summary>
    public static bool Due(IEnumerable<MagReservation> seats, uint seconds, uint now) =>
        seats.Any(seat => !seat.IsBot && seat.EnteredAt is { } entered && unchecked((int)(now - entered)) >= (long)seconds * 1000);
}
