using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>
/// Sends haulers after whatever a vehicle's load plan still owes. Vanilla's own shape for this job: a
/// scanner over an existing thing request that hands out JobDefOf.HaulToContainer, exactly like
/// WorkGiver_HaulToGrowthVat or WorkGiver_ConstructDeliverResources - no lord machinery needed.
/// </summary>
[UsedImplicitly]
public class WorkGiver_LoadVehicleCargo : WorkGiver_Scanner {
    /// <summary>
    /// Vehicles qualify for this group purely because their def carries an IThingHolder comp, so no
    /// registry or def list is needed and any future vehicle def is covered automatically.
    /// </summary>
    public override ThingRequest PotentialWorkThingRequest => ThingRequest.ForGroup(ThingRequestGroup.ThingHolder);

    public override PathEndMode PathEndMode => PathEndMode.Touch;

    public override bool HasJobOnThing(Pawn pawn, Thing t, bool forced = false) {
        var cargo = t.TryGetComp<CompVehicleCargo>();
        if (cargo == null || !cargo.AnythingLeftToLoad) {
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
    /// The first thing in the plan this pawn could actually go and fetch.
    /// </summary>
    /// <remarks>
    /// The capacity test uses the very query HaulToContainerJob uses to size the job. That is the point:
    /// a job whose count comes out 0 dies on its first toil, and the work giver would offer it again on the
    /// next think forever - so work must never be offered for a load the hold cannot take. Deciding it here
    /// also keeps HasJobOnThing and JobOnThing answering the same thing.
    /// </remarks>
    private static Thing? FindLoadable(Pawn pawn, CompVehicleCargo cargo) {
        foreach (var transferable in cargo.toLoad) {
            if (transferable.CountToTransfer <= 0) {
                continue;
            }

            foreach (var thing in transferable.things) {
                if (thing is not { Spawned: true, Destroyed: false }) {
                    continue;
                }

                if (cargo.hold.GetCountCanAccept(thing) <= 0) {
                    continue;
                }

                if (pawn.CanReserveAndReach(thing, PathEndMode.ClosestTouch, Danger.Deadly, 1, 1)) {
                    return thing;
                }
            }
        }

        return null;
    }
}
