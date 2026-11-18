using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>Ribbons: a game's stat reaching the ribbon's value, per build's character_awards.zpr.</summary>
public sealed class CharacterAwardsTests
{
    private static CharacterAwards Awards(MagClientVersion version) => GameData.For(version).Awards;

    private static int RibbonIndex(CharacterAwards awards, string name) => awards.Ribbons.FindIndex(r => r?.Name == name);

    [Fact]
    public void Two_suicides_win_Butterfinger_in_2_12_but_not_in_1_00()
    {
        Dictionary<string, long> stats = new() { ["Suicides"] = 2 };
        CharacterAwards patch = Awards(MagClientVersion.Patch212);
        int butterfinger = RibbonIndex(patch, "RIBBONS_Butterfinger");
        Assert.Equal(5, butterfinger);
        Assert.Equal([butterfinger], patch.RibbonsWon(stats));
        Assert.Equal(5u, patch.CashFor([butterfinger]));
        Assert.Empty(Awards(MagClientVersion.Retail).RibbonsWon(stats));         // 1.00 needed 5, and gave no CP
        Assert.Equal(0u, Awards(MagClientVersion.Retail).CashFor([butterfinger]));
    }

    [Fact]
    public void Several_stats_win_several_ribbons_and_their_CP_adds_up()
    {
        CharacterAwards awards = Awards(MagClientVersion.Patch212);
        Dictionary<string, long> stats = new() { ["EnemiesKilled"] = 35, ["Assists"] = 15, ["Deaths"] = 29 };
        IReadOnlyList<int> won = awards.RibbonsWon(stats);
        Assert.Equal(["RIBBONS_Grim_Reaper", "RIBBONS_Purple_Sidekick"], won.Select(i => awards.Ribbons[i]!.Name));
        Assert.Equal(150u, awards.CashFor(won));                                   // 100 + 50
        Assert.All(awards.Ribbons.Where(r => r is not null), r => Assert.StartsWith("RIBBONS_", r!.Name));
        Assert.True(awards.Ribbons.Count <= CharacterAwards.RibbonBits);
    }

    [Fact]
    public void The_game_awards_message_is_a_zero_then_the_ribbon_words()
    {
        MagMessageIds ids = MagClientVersion.Patch212.Messages;
        Assert.Equal((ushort)0x25d, ids.CharacterGameAwards);
        Assert.Equal((ushort)0x245, MagClientVersion.Retail.Messages.CharacterGameAwards);
        byte[] message = GameWriters.CharacterGameAwards(ids, [5, 33]);
        ZipperBitReader reader = new(message);
        Assert.Equal((ushort)0x25d, reader.ReadU16());
        Assert.Equal(0u, reader.ReadU32());
        Assert.Equal(1u << 5, reader.ReadU32());
        Assert.Equal(1u << 1, reader.ReadU32());
        Assert.Equal(0u, reader.ReadU32());
        Assert.Equal(0u, reader.ReadU32());
        Assert.Equal(2 + 5 * 4, message.Length);
    }
}
