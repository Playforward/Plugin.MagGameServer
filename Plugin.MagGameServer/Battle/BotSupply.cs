using System.Numerics;
using System.Reflection;
using System.Text.Json;
using BotBrain.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Two things the bot body offers the brain for its players' ammunition and
/// spawns (BotBrain's resupply and spawn_point CHOICE, agreed 2026-12-10):
///
/// <para><b>Resupply points.</b> Each level's supply points
/// (<c>Data/mag-supply-points.json</c>, from the level objects) go to the
/// brain as <c>pickup</c> entities of item <see cref="BotGear.SupplyPoint"/>
/// (effect <c>resupply</c>). A bot standing inside one's box takes its
/// percent of a full reserve every tick_s seconds [data: 10% a second], as a
/// person's console does for itself. A bot gone to its sidearm because the
/// primary ran dry gets the primary back. Anyone may use them, and a point is
/// a small ring of crates that resupplies from any side (the owner,
/// 2026-12-10), so its reach is a circle, not the level object's box.</para>
///
/// <para><b>Spawn choice.</b> When a bot dies, the body draws its next spawn
/// point as it always did and offers the brain that one (current) and the
/// side's other open points, with their positions; the brain's pick is used
/// when the bot respawns, if the point is still open.</para>
/// </summary>
internal sealed partial class BotGame
{
    private const string SupplyResource = "Plugin.MagGameServer.Data.mag-supply-points.json";
    private const uint SupplyEntityBase = 0x61000000;
    /// <summary>At most this many spawn points are offered (the drawn one first), nearest the drawn one [guess: a deploy screen shows a handful].</summary>
    private const int SpawnOptionsMax = 8;

    internal readonly record struct SupplyPoint(Vector3 MagAt, Vector3 Scale, float Percent, float TickS);

    private static readonly Lazy<Dictionary<string, List<SupplyPoint>>> Supplies = new(() =>
    {
        Dictionary<string, List<SupplyPoint>> all = [];
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(SupplyResource);
        if (stream is null)
            return all;
        using JsonDocument doc = JsonDocument.Parse(stream);
        foreach (JsonProperty level in doc.RootElement.GetProperty("levels").EnumerateObject())
        {
            List<SupplyPoint> list = [];
            foreach (JsonElement p in level.Value.EnumerateArray())
            {
                JsonElement pos = p.GetProperty("position"), scale = p.GetProperty("scale");
                list.Add(new SupplyPoint(
                    new Vector3(pos[0].GetSingle(), pos[1].GetSingle(), pos[2].GetSingle()),
                    new Vector3(scale[0].GetSingle(), scale[1].GetSingle(), scale[2].GetSingle()),
                    p.GetProperty("percent").GetSingle(), MathF.Max(0.1f, p.GetProperty("tick_s").GetSingle())));
            }
            all[level.Name] = list;
        }
        return all;
    });

    /// <summary>The supply points of a level (none when the data has none).</summary>
    internal static IReadOnlyList<SupplyPoint> SupplyPointsOf(string? level) =>
        level is not null && Supplies.Value.TryGetValue(level, out List<SupplyPoint>? list) ? list : [];

    /// <summary>
    /// Whether a point in MAG's frame is within a supply point's reach: a
    /// circle round its middle, the box's narrower half-width across (a ring
    /// of crates, usable from any side; the owner, 2026-12-10), so rotation
    /// does not matter; and within the box's half-height (at least 2 m) of it.
    /// </summary>
    internal static bool InsideSupply(in SupplyPoint s, Vector3 magAt)
    {
        float radius = MathF.Min(s.Scale.X, s.Scale.Z) / 2, dx = magAt.X - s.MagAt.X, dz = magAt.Z - s.MagAt.Z;
        return dx * dx + dz * dz <= radius * radius && MathF.Abs(magAt.Y - s.MagAt.Y) <= MathF.Max(2f, s.Scale.Y / 2);
    }

    /// <summary>The supply points in the observation, as pickups anyone may use.</summary>
    private void FillSupplies(ObserveFrame frame)
    {
        IReadOnlyList<SupplyPoint> points = SupplyPointsOf(_game.Level);
        for (int i = 0; i < points.Count; i++)
        {
            Vector3 at = BotMath.ToBrain(points[i].MagAt);
            if (frame.EntityCount == frame.Entities.Length)
                Array.Resize(ref frame.Entities, frame.EntityCount * 2);
            frame.Entities[frame.EntityCount++] = new EntityRecord
            {
                Id = SupplyEntityBase + (uint)i, Kind = EntityKind.Pickup, Team = 255, Flags = EntityFlags.Alive,
                X = at.X, Y = at.Y, Z = at.Z, HeldItem = BotGear.SupplyPoint, Health = 255, Seat = 255,
            };
        }
    }

    /// <summary>A bot on foot inside a supply point takes its share every tick_s seconds (Step).</summary>
    private void Resupply(Bot bot, uint now)
    {
        if (unchecked((int)(now - bot.NextSupplyAt)) < 0)
            return;
        bot.NextSupplyAt = now + 500;
        IReadOnlyList<SupplyPoint> points = SupplyPointsOf(_game.Level);
        if (points.Count == 0)
            return;
        Vector3 magAt = BotMath.ToMag(bot.Position, bot.Height);
        foreach (SupplyPoint s in points)
        {
            if (!InsideSupply(s, magAt))
                continue;
            bot.NextSupplyAt = now + (uint)(s.TickS * 1000);
            GameData? data = _data ?? _host.Data;
            if (bot.ActiveWeaponSlot != BotGear.PrimarySlot)
            {
                bot.SlotAmmo.Remove(BotGear.PrimarySlot);
                SwitchWeapon(bot, BotGear.PrimarySlot); // the primary back, refilled
                bot.Refills++;
                return;
            }
            if (data is null)
                return;
            int full = BotGear.WeaponAmmo(bot.Seat.Carried, bot.ActiveWeaponSlot, data.Items).Reserve;
            if (bot.AmmoReserve >= full)
                return;
            bot.AmmoReserve = Math.Min(full, bot.AmmoReserve + Math.Max(1, (int)MathF.Ceiling(full * s.Percent / 100f)));
            bot.Refills++;
            return;
        }
    }

    // ---- spawn choice ----

    internal ChoiceMessage? OfferSpawnsForTest(Bot bot) => OfferSpawns(bot);

    /// <summary>
    /// After a death: draws the next spawn as before (the offer's current),
    /// and offers it with the side's other open points nearest it.
    /// </summary>
    private ChoiceMessage? OfferSpawns(Bot bot)
    {
        ChooseSpawnPoint(bot);
        ushort drawn = bot.Seat.SpawnPoint;
        int team = bot.Seat.Team;
        IReadOnlySet<ushort> trapped = _trapped.IsCompletedSuccessfully ? _trapped.Result : EmptyPoints;
        IReadOnlyDictionary<ushort, bool> active = _game.SpawnPointsActive;
        if (SpawnPoints.Info(_game.Level, drawn) is not { } drawnInfo)
            return null;
        Vector3 from = drawnInfo.Position.ToVector();
        List<(ushort Index, SpawnPointInfo Info, Vector3 At)> open = [(drawn, drawnInfo, from)];
        foreach ((ushort index, SpawnPointInfo info) in SpawnPoints.All(_game.Level)
            .Where(p => p.Index != drawn && p.Info.Team == team && (active.TryGetValue(p.Index, out bool now) ? now : p.Info.Active != false) && !trapped.Contains(p.Index))
            .OrderBy(p => Vector3.DistanceSquared(p.Info.Position.ToVector(), from))
            .Take(SpawnOptionsMax - 1))
            open.Add((index, info, info.Position.ToVector()));
        if (open.Count < 2)
            return null;
        bot.OfferedSpawns = [.. open.Select(o => (int)o.Index)];
        bot.SpawnPick = -1;
        float delayS = MathF.Max(0f, unchecked((int)(_game.NextWave(team) - _host.Now)) / 1000f);
        return new ChoiceMessage
        {
            Slot = bot.Slot,
            Kind = "spawn_point",
            Current = 0,
            Options = [.. open.Select(o =>
            {
                Vector3 at = BotMath.ToBrain(o.At);
                string kind = SpawnKind(o.Index, o.Info);
                bool contested = _game.Seats.Any(s => s.Alive && !s.Incapacitated && s.Team != team
                    && s.Position is { } sp && Vector3.DistanceSquared(sp, o.At) < 35f * 35f); // [guess]
                return new ChoiceOption
                {
                    Position = [at.X, at.Y, at.Z],
                    X = at.X,
                    Y = at.Y,
                    Z = at.Z,
                    Kind = kind,
                    Contested = contested,
                    DelayS = delayS,
                    Label = $"spawn {o.Index}",
                };
            })],
        };
    }

    private string SpawnKind(ushort index, SpawnPointInfo info)
    {
        if (info.Type == 5 || info.TypeName == "SpawnPointLALODropZone")
            return "parachute";
        if (info.Type is 3 or 4 or 9
            || info.TypeName is "SpawnPointAPC" or "SpawnPointHelo" or "SpawnPointEscortVehicle"
            || _vehicleSnapshots.Any(v => v.IsSpawningVehicle && !v.Destroyed && v.SpawnPoint == index))
            return "vehicle";
        if (info.Category == ForwardCategory)
            return "forward";
        return "base";
    }

    /// <summary>At the respawn: the brain's pick, if it answered and the point is still open to the side.</summary>
    private bool UseChosenSpawn(Bot bot)
    {
        int pick = bot.SpawnPick;
        bot.SpawnPick = -1;
        if (pick < 0 || pick >= bot.OfferedSpawns.Length)
            return false;
        ushort point = (ushort)bot.OfferedSpawns[pick];
        bot.OfferedSpawns = [];
        if (SpawnPoints.Info(_game.Level, point) is not { } info || info.Team != bot.Seat.Team
            || (_game.SpawnPointsActive.TryGetValue(point, out bool now) ? !now : info.Active == false))
            return false;
        bot.Seat.SpawnPoint = point;
        return true;
    }
}
