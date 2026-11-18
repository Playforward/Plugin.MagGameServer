using Plugin.MagGameServer.Battle;
using Plugin.Medius.Components;
using Plugin.Medius.Extensions.Mag;
using ServerShared.Plugins;

namespace Plugin.MagGameServer;

/// <summary>
/// MAG's game (battle) server as a ServerApp plugin. It runs inside the
/// Medius plugin's SCE-RT stack: on start it registers with the MAG lobby
/// (<see cref="MagGameServerHost"/>), which then creates its
/// <see cref="MagGameComponent"/> on the "MAGGAME" Medius listener and sends
/// joining players to it. Priority 0 so it registers before the Medius
/// plugin (priority 1) starts.
/// </summary>
public sealed class MagGameServerPlugin : ServerPlugin
{
    public override uint Priority => 0;
    public override string Name => "MagGameServer";

    public override void Start() => MagGameServerHost.Register(Create);

    public override void Stop() => MagGameServerHost.Unregister();

    internal static (IMagGameServer Server, IEnumerable<MediusComponent> Components) Create(MagGameServerContext context)
    {
        // A queued player can only be answered while their lobby session is up.
        MagBattleServer server = new(gameTypes: GameData.For(context.Settings.Version).GameTypes, matchmaking: context.Settings.Matchmaking,
            stillWaiting: request => request.Lobby.Client is { IsLoggedIn: true, Connection: not null },
            // With bots on, one person can start any mode: bots are the other PMC.
            botsFill: () => context.Settings.Bots.Enabled);
        return (server, [new MagGameComponent(context.Medius, context.Settings, server, context.AwardExperience, context.RecordGame,
            context.BonusRates, context.RecordWin)]);
    }
}
