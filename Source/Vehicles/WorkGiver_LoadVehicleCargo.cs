using JetBrains.Annotations;
using RimWorld;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>
/// Hands out JobDefOf.HaulToContainer with no lord machinery, as WorkGiver_ConstructDeliverResources does.
/// </summary>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class WorkGiver_LoadVehicleCargo : WorkGiver_Scanner {
    /// <summary>
    /// Vehicles qualify because their def carries an IThingHolder comp, so no registry or def list is needed.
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
        if (thing == null) return null;

        var job = HaulAIUtility.HaulToContainerJob(pawn, thing, t);
        var wanted = cargo!.WantedCount(thing);
        if (wanted > 0 && job.count > wanted) {
            job.count = wanted;
        }

        return job;
    }

    /// <summary>
    /// The capacity test matches the query HaulToContainerJob sizes the job with: a job whose count comes out
    /// 0 dies on its first toil and would be offered again forever.
    /// </summary>
    private static Thing? FindLoadable(Pawn pawn, CompVehicleCargo cargo) => cargo.WantedThings
        .Where(thing => cargo.WantedCount(thing) > 0 && cargo.hold.GetCountCanAccept(thing) > 0)
        .FirstOrDefault(thing => pawn.CanReserveAndReach(thing, PathEndMode.ClosestTouch, Danger.Deadly, 1, 1));
}