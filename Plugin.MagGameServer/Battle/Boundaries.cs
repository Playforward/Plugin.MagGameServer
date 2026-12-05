using System.Numerics;
using System.Reflection;
using System.Text.Json;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Each level's play areas: every side's boundary, from the level's .clv
/// (<c>Data/mag-boundaries.json</c>, <c>tools/re/boundaries.py</c>; x = MAG X,
/// y = MAG Z). In MAG a player out of their side's boundary is warned and
/// then killed; bots are kept inside theirs (2026-12-05: the owner saw his
/// team's bots in the mountains out of bounds on Subpen). Every side's spawn
/// points on all 18 levels lie inside its own boundary [checked 2026-12-05].
/// </summary>
public static class Boundaries
{
    private const string ResourceName = "Plugin.MagGameServer.Data.mag-boundaries.json";

    private static readonly Lazy<Dictionary<string, Dictionary<int, Vector2[]>>> Loaded = new(() =>
    {
        Dictionary<string, Dictionary<int, Vector2[]>> all = [];
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
        if (stream is null)
            return all;
        using JsonDocument doc = JsonDocument.Parse(stream);
        foreach (JsonProperty level in doc.RootElement.GetProperty("levels").EnumerateObject())
        {
            Dictionary<int, Vector2[]> teams = [];
            foreach (JsonProperty team in level.Value.EnumerateObject())
                teams[int.Parse(team.Name)] = [.. team.Value.EnumerateArray().Select(p => new Vector2(p[0].GetSingle(), p[1].GetSingle()))];
            all[level.Name] = teams;
        }
        return all;
    });

    /// <summary>A side's boundary on a level (x = MAG X, y = MAG Z), or null when it has none.</summary>
    public static Vector2[]? Of(string? level, int team) =>
        level is not null && Loaded.Value.TryGetValue(level, out Dictionary<int, Vector2[]>? teams) && teams.TryGetValue(team, out Vector2[]? poly) ? poly : null;

    /// <summary>Whether a point (x = MAG X, y = MAG Z) is inside the polygon (even-odd rule).</summary>
    public static bool Inside(Vector2[] poly, Vector2 p)
    {
        bool inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
            if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) && p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X)
                inside = !inside;
        return inside;
    }
}
