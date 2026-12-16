using System.Net;
using BotBrain.Core;
using BotBrain.Maps;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// A brain for a bot test, as the live server has its own <c>botbrain-host</c>
/// (2026-12-15, Rule 9: the game server no longer starts one): a
/// <see cref="BrainServer"/> on a loopback port, reading the test's map
/// folder, and the MAG settings pointed at it. Dispose after the test's bots
/// have left; the settings are put back.
/// </summary>
internal sealed class TestBrain : IDisposable
{
    private readonly MagBotSettings _bots;
    private readonly string _oldHost;
    private readonly int _oldPort;
    public BrainServer Server { get; }
    public int Port { get; }

    private TestBrain(MagBotSettings bots, string maps, string? record, string? roster)
    {
        _bots = bots;
        _oldHost = bots.BrainHost;
        _oldPort = bots.BrainPort;
        Server = new BrainServer(new DirectoryMapStore(maps), new BrainOptions
        {
            Seed = (ulong)Environment.TickCount64,
            RecordDirectory = string.IsNullOrEmpty(record) ? null : record,
            RosterPath = string.IsNullOrEmpty(roster) ? null : roster,
        });
        Port = Server.Start(IPAddress.Loopback, 0);
        bots.BrainHost = "127.0.0.1";
        bots.BrainPort = Port;
    }

    /// <summary>Starts a brain on <paramref name="maps"/> and points <paramref name="bots"/> at it.</summary>
    public static TestBrain Attach(MagBotSettings bots, string maps, string? record = null, string? roster = null) => new(bots, maps, record, roster);

    public void Dispose()
    {
        _bots.BrainHost = _oldHost;
        _bots.BrainPort = _oldPort;
        Server.Dispose();
    }
}
