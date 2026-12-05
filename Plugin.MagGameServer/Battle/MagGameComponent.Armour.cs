using System.Numerics;
using Plugin.MagGameServer.Protocol;
using Plugin.Medius.Transport;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Vehicles and structures fought over (2026-12-01, the owner: bots go after
/// the other side's APCs and mortar batteries and repair their own):
/// <list type="bullet">
/// <item>A repair kit on a damaged vehicle of one's own side mends it, for
/// people (NetMessageRepair naming a vehicle, which was only logged before)
/// and bots alike.</item>
/// <item>A leader's strike destroys the other side's demolition structures
/// (Interdiction's mortar batteries) where it lands [guess: a commentator
/// says a strike can; how is not known].</item>
/// <item>While a side's mortar battery is down its leaders' strikes are off
/// (tactical_asset_control_128_int.lua [data]).</item>
/// </list>
/// </summary>
public sealed partial class MagGameComponent
{
    /// <summary>One repairer brings a vehicle's whole health back in this many seconds [guess: the wiki's "short" repairs, about 20 s, vehicles among them].</summary>
    internal const float VehicleRepairS = 20f;
    /// <summary>A strike destroys a structure whose position is within this of where it lands, metres (or the strike's own radius if smaller) [guess: the battery's own blast radius, 15 m].</summary>
    internal const float StrikeStructureM = 15f;

    /// <summary>A bot's repair kit on a vehicle: the person's path.</summary>
    internal void BotRepairVehicle(MagReservation seat, VehicleRun vehicle) => RepairVehicle(null, seat, vehicle);

    /// <summary>
    /// A repair kit's use on a vehicle (the kit goes on every 0.5 s while held
    /// [data]): its own side's, standing and damaged. Each use gives back the
    /// share of its health one repairer restores in that time
    /// (<see cref="VehicleRepairS"/> for all of it), more with Improved
    /// Repairing (kCharModRepairAmount), as for structures. Repairers stack.
    /// The points restored are the repairer's RepairUnits, a point of the
    /// vehicle's 100 as a structure's [guess: the scale].
    /// </summary>
    private void RepairVehicle(ScertConnection? connection, MagReservation seat, VehicleRun vehicle)
    {
        float max = vehicle.Model.Data.MaxHitpoints ?? 0;
        float kitEvery = MathF.Max(0.1f, data.Items.FindByName("repairkit")?.Details?.CooldownTime ?? 0.5f);
        float health, restored;
        lock (vehicle)
        {
            string? refusal = !seat.Alive || seat.Incapacitated ? "not alive"
                : vehicle.Destroyed ? "it is destroyed"
                : vehicle.Team != seat.Team ? $"team {vehicle.Team} owns it"
                : max <= 0 || vehicle.Health >= max ? "it is whole"
                : null;
            if (refusal is not null)
            {
                Log.Debug("{Tag} {Connection}: {Account} can't repair {Type} #{Vehicle}: {Reason}", Tag, connection, seat.AccountName, vehicle.Model.TypeName, vehicle.Index, refusal);
                return;
            }
            restored = MathF.Min(VehicleRepairPerUse(max, kitEvery, seat.Modifier("kCharModRepairAmount")), max - vehicle.Health);
            vehicle.Health += restored;
            health = vehicle.Health;
        }
        seat.RepairUnits += restored * 100f / max;
        seat.BattleExperience += restored * 100f / max * data.BattleRules.Award("ExperiencePerRepairUnit");
        Log.Information("{Tag}: {Account} repairs {Type} #{Vehicle}: +{Restored:0.#}, {Health:0.#} of {Max:0}", Tag, seat.AccountName,
            vehicle.Model.TypeName, vehicle.Index, restored, health, max);
        VehicleFields layout = data.NetFields.Vehicle(vehicle.NetClass)!;
        ToEveryoneVehicle(seat.Game, vehicle, fields => VehicleObject.WriteDamage(fields, layout, health, null), "repaired");
    }

    /// <summary>The health one kit use gives back: the share one repairer restores between uses, more with Improved Repairing.</summary>
    internal static float VehicleRepairPerUse(float max, float kitEvery, float repairModifier) => max * kitEvery / VehicleRepairS * (1 + repairModifier);

    /// <summary>Whether a strike by <paramref name="byTeam"/> landing at <paramref name="at"/> (MAG space) destroys this objective: another side's repairable demolition structure within its reach.</summary>
    internal static bool StrikeReaches(ObjectiveInfo info, int ownerTeam, int byTeam, Vector3 at, float radius) =>
        info is { Class: "ObjectiveDemolitionStructural", CanRepair: true, Position.Length: >= 3 } && ownerTeam != byTeam && ownerTeam != ObjectiveRun.NoTeam
        && Vector2.Distance(new Vector2(info.Position[0], info.Position[2]), new Vector2(at.X, at.Z)) <= MathF.Min(radius, StrikeStructureM);

    /// <summary>A demolition structure that switches its side's strikes off while it is down: Interdiction's mortar batteries [data].</summary>
    private static bool SwitchesStrikesOff(ObjectiveRun run) =>
        run.Info is { Category: "SecondaryTactical", SubType: "Mortar", Class: "ObjectiveDemolitionStructural" };

    /// <summary>Whether a side's leaders' strikes are off: its mortar battery is down (destroyed, or being repaired).</summary>
    internal bool StrikesOff(MagGame game, int team)
    {
        foreach (ObjectiveRun run in game.ObjectivesWith(objectiveStates))
        {
            if (!SwitchesStrikesOff(run) || run.Team != team)
                continue;
            lock (run)
                if (objectiveStates.IsDown(run.State))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// A strike landed: the other side's demolition structures that can be
    /// repaired (bunkers, batteries and the like) within its reach are
    /// destroyed, as a charge going off would leave them [guess].
    /// </summary>
    internal void StrikeOnStructures(MagGame game, MagReservation by, float radius, Vector3 at)
    {
        foreach (ObjectiveRun run in game.ObjectivesWith(objectiveStates))
        {
            if (!StrikeReaches(run.Info, run.Team, by.Team, at, radius))
                continue;
            ObjectiveInfo info = run.Info;
            bool destroyed;
            lock (run)
                destroyed = !objectiveStates.IsDown(run.State) && run.ForceState(objectiveStates.Completed, server.Now, objectiveStates);
            if (destroyed)
            {
                Log.Information("{Tag} game {Game}: a strike by {Caller} destroyed {Objective}", Tag, game.Id, by.AccountName, info);
                Changed(game, run, $"{by.AccountName}'s strike");
            }
        }
    }
}
