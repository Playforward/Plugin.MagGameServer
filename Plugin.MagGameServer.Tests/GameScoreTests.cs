using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>The teams' points, the clock's bleed and the end of the game, as SimGameState keeps them.</summary>
public sealed class GameScoreTests
{
    private static GameLevelData Sabotage(string level) =>
        GameData.For(MagClientVersion.Patch212).GameTypes.Find(MagGameTypes.Sabotage)!.Levels.Single(l => l.Level == level);

    [Theory]
    // 2.12 Suppression (Faction Exercise): 10% / 25% / 50%, costing 17 / 34 / 51 a wave.
    [InlineData(0, 32, 17, ScoreChangeReasons.LightReinforcement)]    // a wave nobody spawns in still costs the light cost
    [InlineData(3, 32, 17, ScoreChangeReasons.LightReinforcement)]
    [InlineData(4, 40, 34, ScoreChangeReasons.MediumReinforcement)]   // exactly 10% is medium: 10 × 0.01f is just under 0.1f, in the game's single-precision maths too
    [InlineData(5, 40, 34, ScoreChangeReasons.MediumReinforcement)]
    [InlineData(8, 32, 34, ScoreChangeReasons.MediumReinforcement)]   // exactly 25% is medium
    [InlineData(9, 32, 51, ScoreChangeReasons.HeavyReinforcement)]
    [InlineData(32, 32, 51, ScoreChangeReasons.HeavyReinforcement)]   // past the heavy share is still heavy
    [InlineData(1, 0, 17, ScoreChangeReasons.LightReinforcement)]     // no team to share: light
    public void A_suppression_wave_costs_by_the_share_of_the_team_spawning(int spawning, int teamSize, int cost, byte reason)
    {
        GameLevelData level = GameData.For(MagClientVersion.Patch212).GameTypes.Find(MagGameTypes.Suppression)!.Levels.First();
        Assert.Equal((cost, reason), level.Reinforcement(0, spawning, teamSize));
        Assert.Equal((cost, reason), level.Reinforcement(1, spawning, teamSize));
        Assert.Equal(0, level.PointsLostPerDeath(0));
    }

    [Fact]
    public void The_clock_bleeds_a_point_each_interval_and_holds_at_zero()
    {
        GameScore score = new([1200, 1000], 50, 2000);
        score.SetBleed(0, 1000, 1, 0);
        Assert.Empty(score.RunBleed(1000));                    // due once past the time, as the tick compares
        Assert.Equal([new PointsChange(0, 1199, ScoreChangeReasons.TimedBleed)], score.RunBleed(1001));
        Assert.Empty(score.RunBleed(1500));
        Assert.Single(score.RunBleed(2001));
        score.SetBleed(0, 1000, 0, 2001);                      // TimerControlHold: (1, 0, 0)
        Assert.Empty(score.RunBleed(10_000));
        Assert.Equal(1198, score.Points[0]);
    }

    [Fact]
    public void A_team_out_of_points_gets_none_added_and_the_other_wins()
    {
        GameScore score = new([1200, 1000], 50, 2000);
        Assert.Equal(new PointsChange(1, 0, ScoreChangeReasons.PrimaryObjective), score.Change(1, -1500, ScoreChangeReasons.PrimaryObjective));
        Assert.Null(score.Change(1, 400, ScoreChangeReasons.PrimaryObjective));
        Assert.True(score.Advance(5000));
        Assert.Equal(new GameEnd(0, true, 5000, 7000), score.End);   // attackers kept all 1200
        Assert.Equal(GameStateObject.PhaseEndOfGameCountdown, score.Phase);
        Assert.False(score.Advance(6999));
        Assert.True(score.Advance(7000));
        Assert.Equal(GameStateObject.PhasePostGame, score.Phase);
        Assert.Null(score.Change(0, -1, ScoreChangeReasons.TimedBleed));   // over: nothing scores
    }

    [Fact]
    public void Running_out_the_clock_wins_it_for_the_defenders_and_a_close_win_is_minor()
    {
        GameScore score = new([1200, 1000], 50, 2000);
        score.Change(1, -600, ScoreChangeReasons.PrimaryObjective);
        score.Change(0, -1200, ScoreChangeReasons.TimedBleed);
        Assert.True(score.Advance(0));
        Assert.Equal(1, score.End!.Value.Winner);
        Assert.False(score.End.Value.MajorVictory);            // 400 of 1000 is under 50 %
    }

    [Theory]
    [InlineData("mag_kennicott_final")]
    [InlineData("mag_cosmodrome_final")]
    public void Sabotage_defenders_lose_exactly_their_points_with_dummy_c_and_c(string level)
    {
        IReadOnlyList<ObjectiveInfo> objectives = ObjectiveTable.For(level);
        int[] costs = [.. objectives.Where(o => o.OwnerTeam == 1 && o.CompletionCost > 0).Select(o => o.CompletionCost).Order()];
        Assert.Equal([400, 600], costs);
        Assert.Equal(Sabotage(level).StartingPoints(1), costs.Sum());
        Assert.Equal(400, objectives.Single(o => o.DisplayName == "OBJ_PRI_DATA_CENTER_C").CompletionCost);
    }

    [Fact]
    public void Ending_early_takes_the_trailing_teams_last_points_and_ends_the_game_as_running_out_does()
    {
        GameScore score = new([1200, 1000], majorVictoryPercent: 50, endGameDelay: 2000);
        score.Change(0, -300, ScoreChangeReasons.TimedBleed);       // 900 / 1000
        Assert.Equal((0, 900), score.Trailing);
        (int team, int points) = score.Trailing;
        Assert.Equal(new PointsChange(0, 0, ScoreChangeReasons.TimedBleed), score.Change(team, -points, ScoreChangeReasons.TimedBleed));
        Assert.True(score.Advance(5000));
        Assert.Equal(new GameEnd(1, true, 5000, 7000), score.End);
        Assert.Equal(GameStateObject.PhaseEndOfGameCountdown, score.Phase);
        Assert.True(score.Advance(7000));
        Assert.Equal(GameStateObject.PhasePostGame, score.Phase);
    }

    [Fact]
    public void Ending_early_counts_from_the_first_person_in_not_from_bots()
    {
        MagReservation Seat(bool bot, uint? entered) => new("k", 1, "a", 1, 0, DateTime.MaxValue, 0) { Game = null!, IsBot = bot, EnteredAt = entered };
        Assert.False(EarlyEnd.Due([Seat(true, 0)], 60, 100_000));                       // a bot in for 100 s
        Assert.False(EarlyEnd.Due([Seat(false, null)], 60, 100_000));                   // a person still loading
        Assert.False(EarlyEnd.Due([Seat(false, 50_000)], 60, 109_999));
        Assert.True(EarlyEnd.Due([Seat(false, 50_000), Seat(false, null)], 60, 110_000));
        Assert.True(EarlyEnd.Due([Seat(false, uint.MaxValue - 1000)], 60, 59_000));     // across the clock's wrap
    }

    [Fact]
    public void Score_change_is_the_team_in_the_builds_team_bits_the_total_and_the_reason()
    {
        MagMessageIds ids212 = MagClientVersion.Patch212.Messages, ids100 = MagClientVersion.Retail.Messages;
        Assert.Equal(0x219, ids212.ScoreChange);
        Assert.Equal(0x207, ids100.ScoreChange);            // 1.00's constructor 0x454110: li r4, 0x207
        NetScoreChange change = new(0, 1199, ScoreChangeReasons.TimedBleed);
        // 2.12: 00 (2 bits), 0000010010101111 (1199), 100 (4)
        Assert.Equal("0219012BE0", Convert.ToHexString(change.Write(ids212, GameData.For(MagClientVersion.Patch212).NetStructs.CharacterInfoTeamBits)));
        // 1.00: 0 (1 bit), then the same
        Assert.Equal("02070257C0", Convert.ToHexString(change.Write(ids100, GameData.For(MagClientVersion.Retail).NetStructs.CharacterInfoTeamBits)));
        Assert.Equal("0207800000", Convert.ToHexString(new NetScoreChange(1, 0, 9).Write(ids100, 1)));   // a reason above 6 goes as 0
    }

    [Fact]
    public void End_of_game_is_the_winner_in_the_builds_team_bits_major_victory_and_the_countdowns_end()
    {
        Assert.Equal(0x20d, MagClientVersion.Patch212.Messages.EndOfGame);
        Assert.Equal(0x1fe, MagClientVersion.Retail.Messages.EndOfGame);
        NetEndOfGame end = new(1, true, 0x01020304);
        // 2.12: 01 (team 1, 2 bits), 1 (major), 0x01020304
        Assert.Equal("020D6020406080", Convert.ToHexString(end.Write(MagClientVersion.Patch212.Messages, 2)));
        // 1.00: 1 (1 bit), 1, then the time
        Assert.Equal("01FEC04080C100", Convert.ToHexString(end.Write(MagClientVersion.Retail.Messages, 1)));
    }

    [Fact]
    public void The_final_scoreboard_is_the_stats_complete_id_alone()
    {
        Assert.Equal("0216", Convert.ToHexString(GameWriters.CharacterStatsComplete(MagClientVersion.Patch212.Messages)));
        Assert.Equal("0205", Convert.ToHexString(GameWriters.CharacterStatsComplete(MagClientVersion.Retail.Messages)));   // 1.00 ctor 0x4620fc: li r4, 0x205
    }

    [Fact]
    public void The_clock_ends_a_game_with_the_most_points_winning()
    {
        GameScore score = new([1000, 1000], 50, 2000, clockEndsAt: 5000);
        score.Change(0, -600, ScoreChangeReasons.TimedBleed);
        Assert.False(score.Advance(4999));
        Assert.True(score.Advance(5000));
        Assert.Equal(1, score.End!.Value.Winner);
        Assert.True(score.End.Value.MajorVictory);
    }

    [Fact]
    public void In_a_game_of_three_the_first_to_empty_their_meter_wins_outright()
    {
        GameScore score = new([800, 800, 800], 50, 2000, clockEndsAt: 1200000, lowestWins: true);
        score.Change(2, -800, ScoreChangeReasons.TimedBleed);
        Assert.True(score.Advance(1000));
        Assert.Equal(2, score.End!.Value.Winner);
        Assert.True(score.End.Value.MajorVictory);
    }

    [Fact]
    public void A_game_of_three_that_runs_out_of_time_goes_to_the_team_furthest_on()
    {
        GameScore score = new([800, 800, 800], 50, 2000, clockEndsAt: 5000, lowestWins: true);
        score.Change(1, -100, ScoreChangeReasons.TimedBleed);
        score.Change(0, -50, ScoreChangeReasons.TimedBleed);
        Assert.True(score.Advance(5000));
        Assert.Equal(1, score.End!.Value.Winner);
        Assert.False(score.End.Value.MajorVictory);
    }
}
