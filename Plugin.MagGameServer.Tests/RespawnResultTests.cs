using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>The deploy screen's answers: ConfirmRespawnResult and CancelRespawnResult, a type and one bool.</summary>
public sealed class RespawnResultTests
{
    [Fact]
    public void Both_builds_answer_the_deploy_screen_with_a_type_and_a_bool()
    {
        Assert.Equal((0x212, 0x214), (MagClientVersion.Retail.Messages.ConfirmRespawnResult, MagClientVersion.Retail.Messages.CancelRespawnResult));
        MagMessageIds ids = MagClientVersion.Patch212.Messages;
        Assert.Equal((0x224, 0x226), (ids.ConfirmRespawnResult, ids.CancelRespawnResult));
        Assert.Equal("022480", Convert.ToHexString(GameWriters.RespawnResult(ids.ConfirmRespawnResult, true)));
        Assert.Equal("022600", Convert.ToHexString(GameWriters.RespawnResult(ids.CancelRespawnResult, false)));
    }
}
