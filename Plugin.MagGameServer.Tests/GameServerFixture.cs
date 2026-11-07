using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Tests;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// Plugin.Medius's lobby set-up (real ServerShared listeners, MAPS, the MLS
/// and a "MAGGAME" listener) with this game server registered before the
/// Medius plugin starts, the way ServerApp loads the two plugins.
/// </summary>
public sealed class GameServerFixture : LobbyFlowFixture
{
    protected override void BeforeStart() => MagGameServerHost.Register(MagGameServerPlugin.Create);

    public override void Dispose()
    {
        MagGameServerHost.Unregister();
        base.Dispose();
    }
}

[CollectionDefinition(Name)]
public sealed class GameServerCollection : ICollectionFixture<GameServerFixture>
{
    public const string Name = "mag game server";
}
