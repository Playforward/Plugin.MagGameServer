using System.Numerics;
using BotBrain.Maps;
using Plugin.MagGameServer.Battle;

namespace Plugin.MagGameServer.Tests;

/// <summary>Where bots spawn: forward spawns once play opens them, and drop zones by parachute.</summary>
public sealed class BotSpawnTests
{
    private const string SyrDarya = "mag_cosmodrome_final";

    /// <summary>
    /// Syr Darya's attackers (team 0): the drop zones (points 1, 4, 7, 10)
    /// start closed and no bot spawns there; once Sabotage opens them, most
    /// respawns take one of them, all four in turn, and the rest the usual
    /// points. The defenders are not touched.
    /// </summary>
    [Fact]
    public void Bots_take_the_forward_spawns_once_they_open()
    {
        ushort[] drops = [.. SpawnPoints.All(SyrDarya).Where(p => p.Info.Team == 0 && p.Info.IsParachuteDrop).Select(p => p.Index)];
        Assert.Equal([1, 4, 7, 10], drops);
        Random random = new(7);
        Dictionary<int, int> cursor = [];
        Dictionary<ushort, bool> closed = [];
        List<ushort> before = [.. Enumerable.Range(0, 200).Select(_ => BotGame.PickSpawnPoint(SyrDarya, 0, closed, random, cursor)!.Value)];
        Assert.DoesNotContain(before, drops.Contains);
        Assert.All(before, p => Assert.Equal(0, SpawnPoints.Info(SyrDarya, p)!.Team));

        Dictionary<ushort, bool> open = drops.ToDictionary(d => d, _ => true);
        List<ushort> after = [.. Enumerable.Range(0, 400).Select(_ => BotGame.PickSpawnPoint(SyrDarya, 0, open, random, cursor)!.Value)];
        int forward = after.Count(drops.Contains);
        Assert.InRange(forward, 400 * (BotGame.ForwardShare - 0.08), 400 * (BotGame.ForwardShare + 0.08));
        Assert.True(drops.All(after.Contains), "not every drop zone was used");
        Assert.All(after, p => Assert.Equal(0, SpawnPoints.Info(SyrDarya, p)!.Team));

        List<ushort> defenders = [.. Enumerable.Range(0, 50).Select(_ => BotGame.PickSpawnPoint(SyrDarya, 1, open, random, cursor)!.Value)];
        Assert.All(defenders, p => Assert.Equal(1, SpawnPoints.Info(SyrDarya, p)!.Team));
    }

    /// <summary>
    /// [guess] Party-aware respawn (BotBrain phase 4a): with a living party
    /// centroid given, the pick is the nearest point of the kind the usual
    /// rule already chose — the forward share and every per-team gate are
    /// untouched — and a tie goes to the first point in the list, the
    /// cursor's own first turn. Without one, today's round-robin stands
    /// (the test above). The rule's live effect — party mates spawning
    /// together — is only the owner's to verify by playing.
    /// </summary>
    [Fact]
    public void A_respawning_bot_takes_the_allowed_point_nearest_its_party_and_never_one_the_rules_close()
    {
        Random random = new(7);
        Dictionary<int, int> cursor = [];
        Dictionary<ushort, bool> closed = [];    // the drop zones start closed: no kind roll, all picks are the usual points
        List<ushort> usual = [.. SpawnPoints.All(SyrDarya).Where(p => p.Info.Team == 0 && p.Info.Category != BotGame.ForwardCategory).Select(p => p.Index)];
        Assert.NotEmpty(usual);
        Vector2 BrainAt(ushort point)
        {
            Vector3 at = BotMath.ToBrain(SpawnPoints.Info(SyrDarya, point)!.Position.ToVector());
            return new(at.X, at.Y);
        }

        // From a party standing at one of the points: that point, every time.
        foreach (ushort point in usual.Take(3))
            for (int n = 0; n < 10; n++)
                Assert.Equal(point, BotGame.PickSpawnPoint(SyrDarya, 0, closed, random, cursor, BrainAt(point))!.Value);

        // And from a party standing at a drop zone: never a drop zone — the
        // gating is the existing rule's, not the hint's to break.
        ushort drop = SpawnPoints.All(SyrDarya).First(p => p.Info.Team == 0 && p.Info.IsParachuteDrop).Index;
        Vector2 overDrop = BrainAt(drop);
        for (int n = 0; n < 20; n++)
        {
            ushort picked = BotGame.PickSpawnPoint(SyrDarya, 0, closed, random, cursor, overDrop)!.Value;
            Assert.Equal(0, SpawnPoints.Info(SyrDarya, picked)!.Team);
            Assert.NotEqual(drop, picked);
        }
    }

    /// <summary>Under the canopy a bot comes straight down, a few metres a second, and is on its feet at the floor.</summary>
    [Fact]
    public void A_bot_from_a_drop_zone_comes_down_by_parachute_and_lands()
    {
        Bot bot = new(new MagReservation("bot-chute", 1, "Chute", 1, 0, DateTime.MaxValue, 0) { Game = null! }, 0) // descending never looks at the game
        {
            Position = new Vector2(10, 20),
            Height = 160,
            Parachuting = true,
            LandHeight = 117,
            LandPolygon = 42,
        };
        int ticks = 0;
        while (bot.Parachuting && ticks < 60 * BotGame.TickHz)
        {
            BotGame.Descend(bot);
            ticks++;
        }
        Assert.False(bot.Parachuting);
        Assert.Equal(117, bot.Height);
        Assert.Equal(42, bot.Polygon);
        Assert.Equal(new Vector2(10, 20), bot.Position);
        float seconds = ticks / (float)BotGame.TickHz;
        Assert.InRange(seconds, 43f / 8f, 43f / 3f); // 43 m at 3 to 8 m/s
    }

    /// <summary>
    /// On the real Sabotage levels' navigation meshes, every attacker drop
    /// zone is over a floor bots can walk on: they land, not hang in the air.
    /// Needs the built packages (RE-Work/mag/v212/maps/v3, or MAG_BOT_MAPS).
    /// </summary>
    [Theory]
    [InlineData("mag_cosmodrome_final")]
    [InlineData("mag_kennicott_final")]
    [InlineData("mag_remote_comms_final")]
    public void Every_drop_zone_has_a_walkable_landing(string level)
    {
        string dir = Environment.GetEnvironmentVariable("MAG_BOT_MAPS")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents/projects/RE-Work/mag/v212/maps/v3");
        string? file = Directory.Exists(dir) ? Directory.GetFiles(dir, level + "-*.bbmap").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        if (file is null)
            Assert.Skip($"no map package for {level} in {dir} (set MAG_BOT_MAPS)");
        GridMap map = GridMap.Deserialize(File.ReadAllBytes(file));
        Assert.NotNull(map.Nav);
        List<string> report = [];
        foreach (var (index, info) in SpawnPoints.All(level).Where(p => p.Info.IsParachuteDrop))
        {
            Vector3 at = BotMath.ToBrain(info.Position.ToVector());
            bool landed = BotGame.LandingUnder(map, at, out float height, out long polygon);
            report.Add($"point {index}: at {at}, lands {(landed ? $"at {height:F1} ({at.Z - height:F0} m down), polygon {polygon}" : "nowhere")}");
            Assert.True(landed && polygon != 0 && at.Z - height > 2f, string.Join("\n", report));
        }
        Assert.NotEmpty(report);
    }
}
