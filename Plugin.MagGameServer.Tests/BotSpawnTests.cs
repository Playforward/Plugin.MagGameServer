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

    /// <summary>
    /// Under the canopy a bot comes down a few metres a second and flies on the way it faces, as the owner
    /// did (live Baku 2026-12-15: 45-55 m forward from 80 m up), and is on its feet at the floor.
    /// </summary>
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
        float seconds = ticks / (float)BotGame.TickHz;
        Assert.InRange(seconds, 43f / 8f, 43f / 3f); // 43 m at 3 to 8 m/s
        // Yaw 0 and no stick: on along +x, most of the glide's speed over the whole way down.
        Assert.InRange(bot.Position.X - 10, 0.75f * BotGame.ParachuteGlide * seconds, BotGame.ParachuteGlide * seconds);
        Assert.InRange(bot.Position.Y, 19.9f, 20.1f);
        Assert.True(bot.Velocity.Length() <= BotGame.RunSpeed + 0.01f, "lands at a run, not the glide");
    }

    /// <summary>
    /// Over a map: bots dropped at one spot facing different ways, or steered by the stick, land far apart
    /// on the floor under where they came down; one flying at a wall stops at it and comes down there.
    /// </summary>
    [Fact]
    public void Parachutists_steer_and_spread_and_stop_at_walls()
    {
        TriangleMesh flat = new(
            [new(-200, -200, 10), new(200, -200, 10), new(200, 200, 10), new(-200, 200, 10),
             new(30, -50, 0), new(30, 50, 0), new(30, 50, 200), new(30, -50, 200)],
            [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7]); // a floor at 10 m and a wall across x = 30
        GridMap map = MeshMapBuilder.Build("chute", flat, [new MapSeed(new(0, 0, 10.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
        Bot Drop(float yaw, float moveX = 0, float moveY = 0)
        {
            Bot b = new(new MagReservation("bot-chute", 1, "Chute", 1, 0, DateTime.MaxValue, 0) { Game = null! }, 0)
            {
                Position = new Vector2(0, 0), Height = 60, Yaw = yaw, MoveX = moveX, MoveY = moveY,
                Parachuting = true, LandHeight = 10,
            };
            for (int t = 0; b.Parachuting && t < 60 * BotGame.TickHz; t++)
                BotGame.Descend(b, map);
            Assert.False(b.Parachuting);
            Assert.InRange(b.Height, 9.5f, 10.5f);
            return b;
        }
        Bot north = Drop(MathF.PI / 2), south = Drop(-MathF.PI / 2), right = Drop(MathF.PI / 2, moveX: 1f);
        Assert.True(Vector2.Distance(north.Position, south.Position) > 80f, $"landed at {north.Position} and {south.Position}");
        Assert.True(right.Position.X > 15f && right.Position.X < 30f, $"steered right (+x) and stopped at the wall: {right.Position}");
        Bot atWall = Drop(0f);
        Assert.InRange(atWall.Position.X, 20f, 30f); // flew at the wall, came down in front of it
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

    /// <summary>
    /// Squad lanes (2026-12-04): a bot spawns at its own squad's points (its
    /// bunker, its corner) while any is open, and never at a point the map
    /// shows there is no way off, while there is another.
    /// </summary>
    [Fact]
    public void A_bot_spawns_at_its_squads_own_points_and_never_where_it_cannot_leave()
    {
        const string Canal = "mag_canal_final";
        Protocol.NetObjectTypes types = GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).ObjectTypes;
        HashSet<ushort> own = [.. SquadSpawns.Of(Canal, 3, types).Select(p => p.Index)];
        Assert.NotEmpty(own);
        Random random = new(3);
        Dictionary<int, int> cursor = [];
        Dictionary<ushort, bool> active = [];
        List<ushort> picks = [.. Enumerable.Range(0, 100).Select(_ => BotGame.PickSpawnPoint(Canal, 0, active, random, cursor, own: own)!.Value)];
        Assert.All(picks, p => Assert.Contains(p, own));
        List<ushort> all = [.. Enumerable.Range(0, 100).Select(_ => BotGame.PickSpawnPoint(Canal, 0, active, random, cursor)!.Value)];
        Assert.Contains(all, p => !own.Contains(p));

        HashSet<ushort> trapped = [20, 23];
        List<ushort> anyPoint = [.. Enumerable.Range(0, 300).Select(_ => BotGame.PickSpawnPoint(Canal, 0, active, random, cursor, trapped: trapped)!.Value)];
        Assert.DoesNotContain(anyPoint, trapped.Contains);
        Assert.NotEqual((ushort?)20, BotGame.NearestOpenPoint(Canal, 0, active, new Vector3(208.65f, 115.71f, 685.46f), trapped));
    }

    /// <summary>
    /// On Voz's package the defenders' points 32, 35, 39 and 42 stand on a
    /// raised deck the mesh has no way off (2026-12-04): found as trapped.
    /// Needs the built package (RE-Work/mag/v212/maps/v3, or MAG_BOT_MAPS).
    /// </summary>
    [Fact]
    public async Task Spawn_points_with_no_way_off_are_found_on_the_map()
    {
        const string level = "mag_voz_final";
        string dir = Environment.GetEnvironmentVariable("MAG_BOT_MAPS")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents/projects/RE-Work/mag/v212/maps/v3");
        string? file = Directory.Exists(dir) ? Directory.GetFiles(dir, level + "-*.bbmap").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        if (file is null)
            Assert.Skip($"no map package for {level} in {dir} (set MAG_BOT_MAPS)");
        GridMap map = GridMap.Deserialize(File.ReadAllBytes(file));
        IReadOnlySet<ushort> trapped = await BotGame.TrappedPoints(level, map);
        Assert.Equal(new ushort[] { 32, 35, 39, 42 }, trapped.Order().ToArray());
    }

    /// <summary>
    /// A bunker's spawn point is inside the bunker, solid on the map since the
    /// objective structures went on it (2026-12-05): it is judged by where one
    /// gets out (its dismount point), so bots still spawn in bunkers. Here a
    /// trapped origin with an open exit is not trapped.
    /// </summary>
    [Fact]
    public async Task A_bunker_spawn_is_judged_by_its_exit()
    {
        const string level = "mag_voz_final";
        string dir = Environment.GetEnvironmentVariable("MAG_BOT_MAPS")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents/projects/RE-Work/mag/v212/maps/v3");
        string? file = Directory.Exists(dir) ? Directory.GetFiles(dir, level + "-*.bbmap").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        if (file is null)
            Assert.Skip($"no map package for {level} in {dir} (set MAG_BOT_MAPS)");
        GridMap map = GridMap.Deserialize(File.ReadAllBytes(file));
        // Point 32 stands on Voz's raised deck (no way off); its "exit" here is open ground by spawn point 0.
        Vector3 open = SpawnPoints.Info(level, 0)!.Position.ToVector();
        IReadOnlySet<ushort> trapped = await BotGame.TrappedPoints(level, map, new Dictionary<ushort, Vector3> { [32] = open });
        Assert.DoesNotContain((ushort)32, trapped);
        Assert.Contains((ushort)35, trapped);
    }

    /// <summary>
    /// The levels' boundaries as the body reads them (Boundaries): on every
    /// level each side's spawn points are inside its own boundary, and Subpen's
    /// mountains past both sides' are out (the owner saw bots there, 2026-12-05).
    /// </summary>
    [Fact]
    public void Every_sides_spawns_are_inside_its_own_boundary()
    {
        string[] levels = ["mag_alaska_subpen_final", "mag_voz_final", "mag_canal_final", "mag_baku_final", "mag_unalaska_final", "mag_panama_military_base_final",
            "mag_kennicott_final", "mag_cosmodrome_final", "mag_remote_comms_final", "mag_3fsabotage_raven_final", "mag_3f_sabotage_sver_final",
            "mag_3fsabotage_valor_final", "mag_interdiction_raven_final", "mag_interdiction_sver_final", "mag_interdiction_valor_final",
            "mag_raven_sup_final", "mag_sver_sup_final", "mag_valour_sup_final"];
        foreach (string level in levels)
            foreach ((ushort index, SpawnPointInfo info) in SpawnPoints.All(level))
            {
                Vector2[]? own = Boundaries.Of(level, info.Team ?? -1);
                Assert.True(own is not null, $"{level}: no boundary for team {info.Team}");
                Assert.True(Boundaries.Inside(own!, new Vector2(info.Position.X, info.Position.Z)), $"{level}: point {index} outside its side's boundary");
            }
        Vector2[] attackers = Boundaries.Of("mag_alaska_subpen_final", 0)!, defenders = Boundaries.Of("mag_alaska_subpen_final", 1)!;
        Assert.False(Boundaries.Inside(attackers, new Vector2(20, 20)) || Boundaries.Inside(defenders, new Vector2(20, 20)));
        Assert.Null(Boundaries.Of("mag_alaska_subpen_final", 2));
        Assert.NotNull(Boundaries.Of("mag_3fsabotage_raven_final", 2));
    }

    /// <summary>A respawn rushed to an armed structure still takes one of the squad's own points (2026-12-05).</summary>
    [Fact]
    public void A_rushed_respawn_stays_with_the_squads_points()
    {
        const string level = "mag_alaska_subpen_final";
        Protocol.NetObjectTypes types = GameData.For(Plugin.Medius.Extensions.Mag.MagClientVersion.Patch212).ObjectTypes;
        HashSet<ushort> own = [.. SquadSpawns.Of(level, 16, types).Select(p => p.Index)];
        Assert.Equal(new ushort[] { 40, 41, 42 }, own.Order().ToArray());
        // Next to squad 21's points, far from squad 16's: still one of squad 16's.
        SpawnPointInfo far = SpawnPoints.Info(level, 55)!;
        ushort? pick = BotGame.NearestOpenPoint(level, 1, new Dictionary<ushort, bool>(), far.Position.ToVector(), own: own);
        Assert.Contains(pick!.Value, own);
    }
}
