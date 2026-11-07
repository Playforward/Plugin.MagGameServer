using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>Forward spawns: points that open with their objective, such as Kennicott's attacker drop zones.</summary>
public sealed class ForwardSpawnTests
{
    private const string Kennicott = "mag_kennicott_final";

    [Fact]
    public void Kennicotts_forward_spawn_objectives_name_the_attackers_drop_zones()
    {
        ushort[] points = [.. ObjectiveTable.For(Kennicott).Where(o => o.ForwardSpawnPoint is not null).Select(o => o.ForwardSpawnPoint!.Value)];
        Assert.Equal([1, 4, 7, 10], points);
        Assert.All(points, p =>
        {
            SpawnPointInfo info = SpawnPoints.Info(Kennicott, p)!;
            Assert.True(info.IsParachuteDrop);
            Assert.Equal((0, false), (info.Team, info.Active));
        });
        Assert.False(SpawnPoints.Info(Kennicott, 0)!.IsParachuteDrop);
    }

    [Fact]
    public void A_drop_zone_is_picked_only_once_its_objective_opened_it()
    {
        Assert.Equal(0, SpawnPoints.ForTeam(Kennicott, 0, 1));                                       // still closed: the first insertion point
        Assert.Equal(1, SpawnPoints.ForTeam(Kennicott, 0, 1, active: new Dictionary<ushort, bool> { [1] = true }));
        Assert.Equal(12, SpawnPoints.ForTeam(Kennicott, 1, 1, active: new Dictionary<ushort, bool> { [1] = true }));   // not the defenders'
    }
}
