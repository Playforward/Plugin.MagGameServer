using Plugin.MagGameServer.Battle;
using Plugin.Medius.Extensions.Mag;
using Xunit;

namespace Plugin.MagGameServer.Tests;

public sealed class WeaponSpreadTests
{
    [Fact]
    public void Every_gun_in_both_builds_has_its_spread_and_names_a_real_item()
    {
        foreach (MagClientVersion version in new[] { MagClientVersion.Retail, MagClientVersion.Patch212 })
        {
            WeaponSpreadTable table = WeaponSpreadTable.For(version);
            GameData data = GameData.For(version);
            Assert.True(table.Weapons.Count > 50, $"{version.DataFolder}: {table.Weapons.Count} guns");
            Assert.All(table.Weapons.Keys, name => Assert.NotNull(data.Items.All.FirstOrDefault(i => i.Name == name)));
            WeaponSpread m4 = Assert.IsType<WeaponSpread>(table.Find("M4A1"));
            Assert.Equal("WEAPON_M4A1", m4.Item);
            // Patch 2.12 slowed the M4A1 (and changed its bloom): the two builds' tables differ.
            Assert.Equal(version == MagClientVersion.Retail ? 0.085f : 0.095f, m4.RefireTime, 3);
            Assert.Equal(1.6f, m4.Stand.ConeMin);
            Assert.Null(table.Find("frag_grenade_m67"));
        }
    }

    [Fact]
    public void The_cone_widens_with_each_shot_and_with_moving_and_closes_again()
    {
        WeaponSpread lmg = WeaponSpreadTable.For(MagClientVersion.Patch212).Find("mk46_mod0")
            ?? WeaponSpreadTable.For(MagClientVersion.Patch212).Weapons.Values.First(w => w.Item == "WEAPON_MK46_Mod0");
        const float dt = 1f / 30;
        float spread = 0, rest = lmg.HalfAngle(0);
        // A long burst, standing: each shot adds more than a refire's worth of recovery takes away.
        for (float t = 0, next = 0; t < 1.5f; t += dt)
        {
            spread = lmg.Settle(spread, 0, dt);
            if (t >= next)
            {
                spread = lmg.Fired(spread);
                next += lmg.RefireTime;
            }
        }
        Assert.True(lmg.HalfAngle(spread) > rest * 1.1f, $"after a long burst the cone is {lmg.HalfAngle(spread) / rest:F2}x its rest width");
        // Let go and stand: back to rest within a second.
        for (float t = 0; t < 1f; t += dt)
            spread = lmg.Settle(spread, 0, dt);
        Assert.Equal(0, spread);
        // Running holds it open.
        for (float t = 0; t < 1f; t += dt)
            spread = lmg.Settle(spread, 1, dt);
        Assert.Equal(lmg.Stand.SpreadMove, spread, 3);

        // Shots stay inside the cone and fill it.
        Random random = new(5);
        float widest = 0;
        for (int i = 0; i < 2000; i++)
        {
            float off = lmg.Scatter(0, random.NextSingle(), random.NextSingle()).Length();
            Assert.True(off <= rest + 1e-6f);
            widest = MathF.Max(widest, off);
        }
        Assert.True(widest > rest * 0.95f);
    }

    /// <summary>A gun's sight narrows its aimed cone as attachments.lua says: iron sights to 0.4 (1.00: 0.3), scopes to 0.001.</summary>
    [Fact]
    public void The_guns_sight_narrows_the_aimed_cone()
    {
        WeaponSpreadTable table = WeaponSpreadTable.For(MagClientVersion.Patch212);
        WeaponSpread m4 = table.Find("M4A1")!, sniper = table.Find("sv_98")!;
        Assert.Equal(0.4f, m4.SightConeScale);
        Assert.Equal(0.3f, WeaponSpreadTable.For(MagClientVersion.Retail).Find("M4A1")!.SightConeScale);
        Assert.Equal(0.001f, sniper.SightConeScale);
        Assert.Equal(0.5f * m4.Stand.ConeMin * m4.AimConeScale * 0.4f * MathF.PI / 180f, m4.HalfAngle(0), 6);
        Assert.True(sniper.HalfAngle(1) < 0.0002f, $"a scoped rifle's widest cone is {sniper.HalfAngle(1) * 180 / MathF.PI:F4} degrees");
    }

    /// <summary>A bot runs at character.zpr's rates: 4.5 forward, 4 to the side, sprinting 6 and 5.5.</summary>
    [Fact]
    public void Bots_run_at_the_games_forward_and_side_rates()
    {
        Assert.Equal(4.5f, BotGame.Speed(new System.Numerics.Vector2(0, 1), false), 4);
        Assert.Equal(4.5f, BotGame.Speed(new System.Numerics.Vector2(0, -0.5f), false), 4);
        Assert.Equal(4.0f, BotGame.Speed(new System.Numerics.Vector2(1, 0), false), 4);
        Assert.Equal(6.0f, BotGame.Speed(new System.Numerics.Vector2(0, 1), true), 4);
        Assert.Equal(5.5f, BotGame.Speed(new System.Numerics.Vector2(-1, 0), true), 4);
        float diagonal = BotGame.Speed(new System.Numerics.Vector2(1, 1), false);
        Assert.InRange(diagonal, 4.0f, 4.5f);
    }
}
