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
    /// <summary>The MAG title's settings, battle server and game component, once the lobby has created the game server.</summary>
    public MagSettings? Settings { get; private set; }
    public Battle.MagBattleServer? Server { get; private set; }
    /// <summary>The MAG component, for what only it holds (the in-process bot brain's party roster).</summary>
    public Battle.MagGameComponent? Component { get; private set; }

    protected override void BeforeStart() => MagGameServerHost.Register(context =>
    {
        var created = MagGameServerPlugin.Create(context);
        Settings = context.Settings;
        Server = (Battle.MagBattleServer)created.Server;
        Component = created.Components.OfType<Battle.MagGameComponent>().Single();
        return created;
    });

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
