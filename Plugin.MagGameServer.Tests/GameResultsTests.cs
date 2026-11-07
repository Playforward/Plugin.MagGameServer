using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>The end-of-game result and experience, as MagCharacterStats::GetGameResult and AwardExperience work them out.</summary>
public sealed class GameResultsTests
{
    private static BattleRules Rules => GameData.For(MagClientVersion.Patch212).BattleRules;

    [Fact]
    public void Each_side_gets_the_result_of_the_end()
    {
        GameEnd major = new(Winner: 0, MajorVictory: true, 0, 0), minor = new(Winner: 1, MajorVictory: false, 0, 0);
        Assert.Equal((GameResult.MajorVictory, GameResult.MajorDefeat), (GameResults.Of(0, major), GameResults.Of(1, major)));
        Assert.Equal((GameResult.MinorDefeat, GameResult.MinorVictory), (GameResults.Of(0, minor), GameResults.Of(1, minor)));
    }

    [Theory]
    [InlineData(GameResult.MajorVictory, 20)]    // VictoryModifier 0.2
    [InlineData(GameResult.MinorVictory, 10)]    // 0.1
    [InlineData(GameResult.MajorDefeat, 0)]
    [InlineData(GameResult.MinorDefeat, 0)]
    public void The_victory_bonus_is_the_results_share_of_the_battle_experience(GameResult result, int bonus)
    {
        GameExperience experience = GameResults.Experience(Rules, raw: 100, ribbons: 0, result, new Dictionary<string, float>());
        Assert.Equal(100, experience.Raw);
        Assert.Equal(bonus, experience.Bonuses.GetValueOrDefault("VictoryBonus"));
        Assert.Equal(100 + bonus, experience.Total);
    }

    [Fact]
    public void Ribbons_take_no_bonus_and_the_players_own_rates_add_theirs()
    {
        Assert.Equal(5f, Rules.Award("RibbonEarned"));
        GameExperience experience = GameResults.Experience(Rules, raw: 110, ribbons: 2, GameResult.MajorVictory,
            new Dictionary<string, float> { ["ShadowWarBonus"] = 0.05f });
        Assert.Equal(20, experience.Bonuses["VictoryBonus"]);     // (110 − 2 × 5) × 0.2
        Assert.Equal(5, experience.Bonuses["ShadowWarBonus"]);    // 100 × 0.05
        Assert.Equal(135, experience.Total);
    }

    [Fact]
    public void Leaving_early_has_no_victory_bonus()
    {
        GameExperience experience = GameResults.Experience(Rules, 42, 0, null, new Dictionary<string, float>());
        Assert.Empty(experience.Bonuses);
        Assert.Equal(42, experience.Total);
    }
}
