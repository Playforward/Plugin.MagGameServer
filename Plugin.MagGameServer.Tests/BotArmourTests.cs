using System.Numerics;
using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;
using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>
/// Vehicles and structures fought over (2026-12-01): what the brain is told
/// about a mortar battery with a charge on it and about guns that hurt
/// vehicles, and the server's repair and strike rules
/// (<see cref="MagGameComponent"/>, MagGameComponent.Armour.cs).
/// </summary>
public sealed class BotArmourTests
{
    private static GameData Data212 => GameData.For(MagClientVersion.Patch212);

    private static (BotObjectives Objectives, List<ObjectiveRun> Runs, ObjectiveStates States) Interdiction(string level = "mag_interdiction_sver_final")
    {
        ObjectiveStates states = Data212.ObjectiveStates;
        List<ObjectiveRun> runs = [.. ObjectiveTable.For(level).Select(o => new ObjectiveRun(o, states.IdOf(o.InitialState ?? "Deactivated")))];
        return (new BotObjectives(MagGameTypes.Interdiction, runs, states), runs, states);
    }

    /// <summary>
    /// Sver's two mortar batteries reach the brain as structures (tool
    /// "repair"), each its own side's. A charge set by the other side (the
    /// hold running) makes it theirs, whole; its own side pulling the charge
    /// keeps it theirs until the pull is done; gone off, it is its own side's
    /// again with integrity 0.
    /// </summary>
    [Fact]
    public void A_mortar_battery_with_a_charge_on_it_is_the_chargers_until_it_goes_up_or_is_pulled()
    {
        (BotObjectives objectives, List<ObjectiveRun> runs, ObjectiveStates states) = Interdiction();
        ObjectivesMessage message = objectives.Message();
        List<BotBrain.Protocol.ObjectiveInfo> batteries = [.. message.Objectives.Where(o => o.Tool == "repair")];
        Assert.Equal(2, batteries.Count);
        Assert.Equal([0, 1], batteries.Select(b => b.OwnerTeam).Order());
        Assert.All(batteries, b => Assert.Equal(1f, b.Progress));

        BotObjectives.Entry entry = objectives.Repairs.Single(e => e.Run.Info.OwnerTeam == 0);
        ObjectiveRun run = entry.Run;
        List<EventRecord> events = [];
        Assert.True(run.Start(true, states, actor: 40, now: 1000));       // a team-1 bot setting the charge: still team 0's
        objectives.Poll(2000, events);
        Assert.Empty(events);
        Assert.True(run.Advance(states, 4500));                            // set: the fuse runs, the battery is team 1's, whole
        objectives.Poll(4500, events);
        Assert.Equal((EventKind.Objective, (uint)entry.Index, 1u, 1f), (events[^1].Kind, events[^1].A, events[^1].B, events[^1].Value));

        Assert.True(run.Start(false, states, actor: 7, now: 6000));        // team 0 pulling it: still team 1's
        objectives.Poll(6000, events);
        Assert.Equal(1u, events[^1].B);
        Assert.True(run.Advance(states, 8500));                            // pulled: team 0's again
        objectives.Poll(8500, events);
        Assert.Equal((0u, 1f), (events[^1].B, events[^1].Value));

        Assert.True(run.ForceState(states.Completed, 9000, states));       // gone up (a strike): team 0's, integrity 0
        objectives.Poll(9000, events);
        Assert.Equal((0u, 0f), (events[^1].B, events[^1].Value));
    }

    /// <summary>
    /// The APC's main gun (vehicle damage 108–120 [data]) is meant for
    /// vehicles too: its manifest item lists "vehicle", so the brain lays it
    /// on enemy APCs. Without the game data nothing is claimed.
    /// </summary>
    [Fact]
    public void The_apc_main_gun_is_declared_a_gun_for_vehicles()
    {
        int[] factions = [0, 1];
        IReadOnlyList<VehicleRun> vehicles = Vehicles.ForLevel("mag_interdiction_sver_final", Data212.Vehicles, t => factions[t],
            v => v.NetClass is { } c && Data212.NetFields.Vehicle(c) is { Position: not null, Rotation: not null });
        WeaponSpreadTable spreads = WeaponSpreadTable.For(MagClientVersion.Patch212);
        BotTurret.Catalog catalog = BotTurret.Catalog.For(vehicles, spreads.Find, Data212);
        Assert.NotEmpty(catalog.Items);
        Assert.All(catalog.Items, i => Assert.Equal(["person", "vehicle"], i.Targets!));
        Assert.All(BotTurret.Catalog.For(vehicles, spreads.Find).Items, i => Assert.Null(i.Targets));
    }

    /// <summary>
    /// A repair kit use (every 0.5 s [data]) gives back 1/40 of an APC's 200
    /// [guess: 20 s for a whole one alone, the wiki's "short" repair], more
    /// with Improved Repairing. A strike destroys only the other side's
    /// demolition structures within 15 m of where it lands (or its own radius
    /// if smaller) [guess].
    /// </summary>
    [Fact]
    public void A_kit_mends_an_apc_in_twenty_seconds_and_a_strike_reaches_only_the_other_sides_battery()
    {
        Assert.Equal(5f, MagGameComponent.VehicleRepairPerUse(200, 0.5f, 0), 3);
        Assert.Equal(7.5f, MagGameComponent.VehicleRepairPerUse(200, 0.5f, 0.5f), 3);

        (_, List<ObjectiveRun> runs, _) = Interdiction();
        ObjectiveRun battery = runs.Single(r => r.Info.SubType == "Mortar" && r.Info.OwnerTeam == 0);
        Vector3 at = new(battery.Info.Position![0], battery.Info.Position[1], battery.Info.Position[2]);
        Assert.True(MagGameComponent.StrikeReaches(battery.Info, 0, byTeam: 1, at + new Vector3(10, 0, 0), radius: 30));
        Assert.False(MagGameComponent.StrikeReaches(battery.Info, 0, byTeam: 1, at + new Vector3(20, 0, 0), radius: 30));
        Assert.False(MagGameComponent.StrikeReaches(battery.Info, 0, byTeam: 1, at + new Vector3(10, 0, 0), radius: 8));
        Assert.False(MagGameComponent.StrikeReaches(battery.Info, 0, byTeam: 0, at, radius: 30));
        ObjectiveRun post = runs.First(r => r.Info.Class == "ObjectiveSecureAndHold");
        Assert.False(MagGameComponent.StrikeReaches(post.Info, 0, byTeam: 1, new Vector3(post.Info.Position![0], 0, post.Info.Position[2]), radius: 30));
    }
}
