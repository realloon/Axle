using JetBrains.Annotations;
using RimWorld;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>
/// Sends haulers after whatever a vehicle's load plan still owes, in vanilla's scanner shape: it hands out
/// JobDefOf.HaulToContainer with no lord machinery, as WorkGiver_ConstructDeliverResources does.
/// </summary>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class WorkGiver_LoadVehicleCargo : WorkGiver_Scanner {
    /// <summary>
    /// Vehicles qualify for this group because their def carries an IThingHolder comp, so no registry or def
    /// list is needed and any future vehicle def is covered.
    /// </summary>
    public override ThingRequest PotentialWorkThingRequest => ThingRequest.ForGroup(ThingRequestGroup.ThingHolder);

    public override PathEndMode PathEndMode => PathEndMode.Touch;

    public override bool HasJobOnThing(Pawn pawn, Thing t, bool forced = false) {
        var cargo = t.TryGetComp<CompVehicleCargo>();
        if (cargo is not { AnythingLeftToLoad: true }) {
            return false;
        }

        if (!pawn.CanReserve(t, 1, -1, null, forced)) {
            return false;
        }

        return FindLoadable(pawn, cargo) != null;
    }

    public override Job? JobOnThing(Pawn pawn, Thing t, bool forced = false) {
        var cargo = t.TryGetComp<CompVehicleCargo>();
        var thing = cargo == null ? null : FindLoadable(pawn, cargo);
        return thing == null ? null : HaulAIUtility.HaulToContainerJob(pawn, thing, t);
    }

    /// <summary>
    /// The first thing in the plan this pawn could go and fetch. The capacity test is the same query
    /// HaulToContainerJob sizes the job with: a job whose count comes out 0 dies on its first toil and would
    /// be offered again forever.
    /// </summary>
    private static Thing? FindLoadable(Pawn pawn, CompVehicleCargo cargo) => cargo.WantedThings
        .Where(thing => cargo.hold.GetCountCanAccept(thing) > 0)
        .FirstOrDefault(thing => pawn.CanReserveAndReach(thing, PathEndMode.ClosestTouch, Danger.Deadly, 1, 1));
}