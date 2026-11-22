using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>The career stats that sort kills: by weapon category, headshots and long-distance kills (<see cref="KillCause"/>).</summary>
public sealed class KillStatsTests
{
    private static GameData Data => GameData.For(MagClientVersion.Patch212);

    [Theory]
    [InlineData("m4a1", "AssaultRifle")]
    [InlineData("l96a1", "SniperRifle")]
    [InlineData("knife_green", "Knife")]
    [InlineData("minigun_green", "TurretGun")]
    [InlineData("stryker_maingun", "VehicleWeapon")]
    public void A_weapon_s_category_comes_from_weapons_lua(string weapon, string category) =>
        Assert.Equal(category, Data.Items.CategoryOf(Data.Items.FindByName(weapon)!.Id));

    [Fact]
    public void Grenades_and_rockets_are_known_by_their_ammo()
    {
        string grenadeAmmo = Data.Items.FindByName("grenade_frag_green")!.Details!.Ammo!;
        Assert.Equal("Grenade", Data.Items.CategoryOfAmmo(grenadeAmmo));
        Assert.Null(Data.Items.CategoryOf(Data.Items.FindByName("first_aid_pack")!.Id));
    }

    [Fact]
    public void Every_weapon_category_with_items_names_a_kill_stat_of_the_build()
    {
        IEnumerable<string> categories = Data.Items.All.Select(i => Data.Items.CategoryOf(i.Id)).OfType<string>().Distinct();
        Assert.All(categories, c => Assert.Contains(c + "Kills", Data.CharacterStats.Stats.Keys));
    }

    [Fact]
    public void A_headshot_from_far_counts_three_ways()
    {
        BattleRules rules = Data.BattleRules;
        Assert.Equal(120f, rules.LongDistanceKillRange);   // experience.zpr
        Assert.Equal(["SniperRifleKills", "HeadshotKills", "LongDistanceKills"], new KillCause("SniperRifle", KillCause.HitLocationHead, 150).KillStats(rules));
        Assert.Equal(["SniperRifleKills"], new KillCause("SniperRifle", 3, 119).KillStats(rules));   // chest, under range
        Assert.Empty(new KillCause(null).KillStats(rules));
    }
}
