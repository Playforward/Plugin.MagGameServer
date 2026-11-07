using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>The character's spawn point field, which the deploy screen's preview follows.</summary>
public sealed class SpawnPreviewTests
{
    public static TheoryData<string> Builds => ["1.00", "2.12"];

    [Theory]
    [MemberData(nameof(Builds))]
    public void The_spawn_point_field_is_the_characters_7_bit_ranged_int(string build)
    {
        CharacterFields fields = GameData.For(MagClientVersion.All.Single(v => v.Name == build)).NetFields.Character;
        Assert.Equal(14, fields.SpawnPointId);
        Assert.Equal(7, fields.RangedBits(fields.SpawnPointId));
        Assert.Equal(10, fields.RangedBits(fields.Yaw));
    }
}
