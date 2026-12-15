using System.Numerics;
using BotBrain.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// The body's half of leadership (MagGameComponent.Leaders.cs has the game's):
/// each team's leader abilities in the manifest, each bot's standing from
/// its seat, the chain of command as unit events, everyone's orders as order
/// events, and the brain's ability commands carried out through the same
/// setters a person's client reaches.
/// </summary>
internal sealed partial class BotGame
{
    private readonly List<(Bot Bot, CommandRecord Command)> _leadUses = [];
    private readonly Dictionary<MagReservation, (ushort Squad, int Platoon, int Rank)> _unitsSent = new(ReferenceEqualityComparer.Instance);

    /// <summary>Every team's leader abilities, each marked with its team.</summary>
    private List<AbilitySpec> LeaderAbilities()
    {
        List<AbilitySpec> all = [];
        for (int team = 0; team < _game.TeamCount; team++)
            all.AddRange(MagGameComponent.AbilitiesFor(_game.GameType, team).Select(a => a.Spec(team)));
        return all;
    }

    /// <summary>A seat the brain took: its leadership standing goes to the game's appointments.</summary>
    private void NoteStanding(MagReservation seat, SeatTake take)
    {
        MagGameComponent.GameLeaders leaders = _host.LeadersOf(_game);
        lock (leaders)
            leaders.Standing[seat] = take.Leadership ?? 0.4f;
    }

    /// <summary>
    /// Once a second: leaders appointed where missing (people come and go),
    /// strikes due land, and a unit event for every player whose place in the
    /// chain changed.
    /// </summary>
    private void LeadTick()
    {
        _host.AppointLeaders(_game);
        List<EventRecord> units = [];
        foreach (MagReservation seat in _game.Seats)
        {
            if (!seat.CharacterCreated)
                continue;
            (ushort Squad, int Platoon, int Rank) unit = _host.UnitOf(_game, seat);
            if (_unitsSent.TryGetValue(seat, out var sent) && sent == unit)
                continue;
            _unitsSent[seat] = unit;
            units.Add(new EventRecord { Kind = EventKind.Unit, A = EntityId(seat), B = unit.Squad, C = (uint)unit.Rank, Value = unit.Platoon });
        }
        if (units.Count > 0)
            lock (_gate)
                _events.AddRange(units);
    }

    /// <summary>The brain's leader commands, carried out outside the lock: orders and marks as a person's client sends them, strikes called.</summary>
    private void DoLeads()
    {
        (Bot Bot, CommandRecord Command)[] uses;
        lock (_gate)
        {
            uses = [.. _leadUses];
            _leadUses.Clear();
        }
        _host.LandStrikes(_game);
        foreach ((Bot bot, CommandRecord c) in uses)
        {
            MagGameComponent.LeaderAbility? ability = MagGameComponent.AbilitiesFor(_game.GameType, bot.Seat.Team).FirstOrDefault(a => a.Id == c.Id);
            if (ability is null)
                continue;
            switch (ability.Effect)
            {
                case "order":
                {
                    // Not at a destroyed vehicle (2026-12-05, Baku: a marked APC showed as a name only [guess: a wreck
                    // or one waiting to come back]); the squad's FRAGO is then left as it was.
                    if (DeadVehicle(c.TargetEntity))
                        break;
                    uint handle = MagHandle(c.TargetEntity);
                    if (float.IsFinite(c.X))
                        _host.SetPlatoonFrago(_game, bot.Seat, (ushort)c.X, handle);
                    else
                        _host.SetSquadTag(_game, bot.Seat, handle);
                    LogVehicleMark(bot, c.TargetEntity, "order");
                    break;
                }
                case "reveal" when ability.Target == "entity":
                    // A vehicle mark (the owner: it worked in Interdiction, 2026-12-05); never on a destroyed one.
                    if (DeadVehicle(c.TargetEntity))
                        break;
                    _host.SetSquadTag(_game, bot.Seat, MagHandle(c.TargetEntity));
                    LogVehicleMark(bot, c.TargetEntity, "mark");
                    break;
                case "reveal" when float.IsFinite(c.X) && float.IsFinite(c.Y):
                    // The sensor, recon UAV, or OIC satellite sweep over a point.
                    _host.UseAbility(_game, bot.Seat, ability, BotMath.ToMag(new Vector2(c.X, c.Y), float.IsFinite(c.Z) ? c.Z : bot.Height));
                    break;
                case "jam":
                case "refresh":
                case "respawn_slow":
                case "respawn_fast":
                    _host.UseAbility(_game, bot.Seat, ability, float.IsFinite(c.X) && float.IsFinite(c.Y)
                        ? BotMath.ToMag(new Vector2(c.X, c.Y), float.IsFinite(c.Z) ? c.Z : bot.Height)
                        : default);
                    break;
                case "strike" when float.IsFinite(c.X) && float.IsFinite(c.Y):
                {
                    float z = float.IsFinite(c.Z) ? c.Z : bot.Height;
                    if (_host.CallStrike(_game, bot.Seat, ability.Id, BotMath.ToMag(new Vector2(c.X, c.Y), z)))
                        lock (_gate)
                            _events.Add(new EventRecord { Kind = EventKind.Strike, A = EntityId(bot.Seat), C = (uint)ability.Id, X = c.X, Y = c.Y, Z = z, Value = ability.RadiusM });
                    break;
                }
            }
        }
    }

    private static bool IsVehicle(uint target) => (target & OrderKinds.ObjectiveFlag) == 0 && target >= BotTurret.VehicleIdBase;

    /// <summary>A brain target that is a vehicle now destroyed (or gone): not to be marked.</summary>
    private bool DeadVehicle(uint target)
    {
        if (!IsVehicle(target))
            return false;
        IReadOnlyList<VehicleRun> vehicles = _host.BotVehicles(_game);
        int place = (int)(target - BotTurret.VehicleIdBase);
        if ((uint)place >= (uint)vehicles.Count)
            return true;
        lock (vehicles[place])
            return vehicles[place].Destroyed;
    }

    /// <summary>A bot leader's order or mark on a vehicle, for the log (what the clients were told to show).</summary>
    private void LogVehicleMark(Bot bot, uint target, string what)
    {
        if (!IsVehicle(target) || _host.BotVehicles(_game) is not { } vehicles || (int)(target - BotTurret.VehicleIdBase) is var place && (uint)place >= (uint)vehicles.Count)
            return;
        VehicleRun v = vehicles[place];
        Serilog.Log.Information("[mag/bots] game {Game}: {Leader} ({Squad}) {What} {Type} #{Index} of team {Team} for its squad", _game.Id, bot.Seat.AccountName,
            bot.Seat.SquadIndex, what, v.Model.TypeName, v.Index, v.Team);
    }

    /// <summary>A brain target as a MAG object handle: an objective (flagged id), a vehicle (its brain id), or 0xFFFFFFFF for none.</summary>
    private uint MagHandle(uint target)
    {
        if (target == 0)
            return uint.MaxValue;
        if ((target & OrderKinds.ObjectiveFlag) != 0)
            return _host.ObjectiveHandle((int)(target & ~OrderKinds.ObjectiveFlag));
        if (target >= BotTurret.VehicleIdBase && _host.VehicleHandle(_game, (int)(target - BotTurret.VehicleIdBase)) is { } vehicle)
            return vehicle;
        return uint.MaxValue;
    }

    /// <summary>Someone's order or mark for a squad (a person's from their client, or a bot's carried out): the brain hears it.</summary>
    public void OnSquadOrder(MagReservation issuer, ushort squad, uint handle)
    {
        EventRecord e = new() { Kind = EventKind.Order, A = EntityId(issuer), B = squad, X = float.NaN, Y = float.NaN, Z = float.NaN };
        switch (_host.Named(_game, handle))
        {
            case { Objective: true } named:
                e.C = OrderKinds.ObjectiveFlag | (uint)named.Index;
                e.Value = OrderKinds.Objective;
                break;
            case { Objective: false } named:
                e.C = BotTurret.VehicleIdBase + (uint)named.Index;
                e.Value = OrderKinds.Entity;
                break;
            default:
                e.Value = OrderKinds.Cancel;
                break;
        }
        lock (_gate)
            _events.Add(e);
    }

    /// <summary>A strike landed: the brain hears the blast (its damage reaches it as damage events, as any other).</summary>
    public void OnStrikeLanded(MagReservation by, MagGameComponent.LeaderAbility ability, Vector3 magAt)
    {
        Vector2 at = new(magAt.X, magAt.Z);
        lock (_gate)
            _events.Add(new EventRecord { Kind = EventKind.Explosion, A = EntityId(by), C = (uint)ability.Id, X = at.X, Y = at.Y, Z = magAt.Y, Value = ability.RadiusM });
    }
}
