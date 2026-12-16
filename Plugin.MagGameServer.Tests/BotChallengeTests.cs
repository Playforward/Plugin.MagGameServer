using BotBrain.Protocol;
using Plugin.MagGameServer.Battle;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Tests;

/// <summary>MAG's ribbons and medals as challenges for the brain's grinders (2026-12-15).</summary>
public sealed class BotChallengeTests
{
    [Fact]
    public void Ribbons_and_medals_become_challenges_with_career_progress_and_none_already_won()
    {
        CharacterAwards awards = GameData.For(MagClientVersion.Patch212).Awards;
        Dictionary<string, long> career = new() { ["SideArmKills"] = 200, ["AssaultRifleKills"] = 5000 };
        List<ChallengeSpec> challenges = BotChallenges.Of(awards, career);

        ChallengeSpec ribbon = Assert.Single(challenges, c => c.Id == "RIBBONS_Combat_Sidearm");
        Assert.Equal((ChallengeKinds.KillsWith, "sidearm", false, 0L, 10L), (ribbon.Kind, ribbon.Tag, ribbon.Career, ribbon.Progress, ribbon.Target));
        ChallengeSpec medal = Assert.Single(challenges, c => c.Id == "MEDALS_Sidearm_Master_Specialist");
        Assert.Equal((true, 200L, 250L), (medal.Career, medal.Progress, medal.Target));
        Assert.DoesNotContain(challenges, c => c.Id == "MEDALS_Assault_Master_Specialist"); // won
        Assert.DoesNotContain(challenges, c => c.Id.Contains("Purple_Heart") || c.Id.Contains("Butterfinger") || c.Id.Contains("MVP"));
        Assert.Contains(challenges, c => c.Kind == ChallengeKinds.KillsWith && c.Tag == "melee");
        Assert.Contains(challenges, c => c.Kind == ChallengeKinds.Heals);
        Assert.Contains(challenges, c => c.Kind == ChallengeKinds.PlantCharges);
        Assert.True(challenges.Count >= 60, $"only {challenges.Count} challenges");
    }
}
