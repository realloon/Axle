using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>
/// Pawns close to a vehicle that is actually moving get out of its way.
/// </summary>
/// <remarks>
/// The trigger is ours - proximity to something bearing down on them - but the reaction is vanilla's own:
/// <see cref="FleeUtility.FleeJob"/> works out where to run to and the job interrupts whatever the pawn was
/// doing, which is the primitive vanilla itself uses to get out of a danger's way.
/// Vanilla's own startle reaction (Pawn_MindState.StartFleeingBecauseOfPawnAction) runs the pawn 28 cells
/// further from the threat than it already is, which reads as a rout rather than a flinch, so this covers the
/// same ground with a shorter distance of its own - minus that method's herd behaviour, which is not wanted
/// here; its flying animals do leave the map, as they do there.
/// This cannot be left to vanilla's hostility response, which is where the "Flee" setting lives: that response
/// finds threats through the attack-target cache and through ThingRequestGroup.AlwaysFlee. A vehicle is
/// neither a faction member nor an IAttackTarget, and the AlwaysFlee group is asked about with no distance
/// check at all - it exists for fires, and would send the whole map running from a parked truck.
/// </remarks>
[UsedImplicitly]
public class CompVehicleScare : ThingComp {
    /// <summary>How often to look. A vehicle at speed covers little ground in half a second.</summary>
    private const int CheckInterval = 30;

    /// <summary>
    /// How much further from the vehicle a frightened pawn runs than it already is. Vanilla's own startle
    /// reaction uses 28; this is a flinch, not a rout.
    /// </summary>
    private const int FleeDistance = 12;

    private CompProperties_VehicleScare Props => (CompProperties_VehicleScare)props;

    public override void CompTick() {
        if (parent is not { Spawned: true } || !parent.IsHashIntervalTick(CheckInterval)) {
            return;
        }

        var vehicle = (Vehicle)parent;
        if (!vehicle.follower.Moving) {
            return;
        }

        var radiusSquared = Props.frightenRadius * Props.frightenRadius;
        var pawns = vehicle.Map.mapPawns.AllPawnsSpawned;
        for (var i = 0; i < pawns.Count; i++) {
            var pawn = pawns[i];
            if (!Frightens(vehicle, pawn, radiusSquared)) {
                continue;
            }

            // A wild animal that can leave the map that way takes flight instead of running, which is the
            // first thing vanilla's own reaction does. Not for the player's own animals: they do not abandon
            // the colony over a truck.
            if (FleesByAir(pawn)) {
                pawn.jobs.StartJob(JobMaker.MakeJob(JobDefOf.ExitMapFlying), JobCondition.InterruptForced);
                continue;
            }

            var job = FleeUtility.FleeJob(pawn, vehicle,
                Mathf.RoundToInt(pawn.Position.DistanceTo(vehicle.Position)) + FleeDistance);
            if (job != null) {
                pawn.jobs.StartJob(job, JobCondition.InterruptOptional);
            }
        }
    }

    private static bool FleesByAir(Pawn pawn) =>
        pawn.RaceProps.canLeaveMapFlying && pawn.Faction != Faction.OfPlayer
                                              && !pawn.Position.Roofed(pawn.Map) && !pawn.IsQuestLodger()
                                              && pawn.flight.CanEverFly
                                              && Rand.Chance(pawn.RaceProps.leaveMapOnFleeChance);

    private static bool Frightens(Vehicle vehicle, Pawn pawn, float radiusSquared) {
        if (pawn.Dead || pawn.Downed || pawn.Drafted || !pawn.Awake()) {
            return false;
        }

        // Already running from it: leave the job alone rather than restarting the flee every half second.
        if (pawn.CurJobDef == JobDefOf.Flee || pawn.CurJobDef == JobDefOf.FleeAndCower) {
            return false;
        }

        // A truck on the far side of a wall is not coming for you.
        return pawn.Position.DistanceToSquared(vehicle.Position) <= radiusSquared
               && GenSight.LineOfSight(pawn.Position, vehicle.Position, vehicle.Map);
    }
}

[UsedImplicitly]
public class CompProperties_VehicleScare : CompProperties {
    /// <summary>
    /// How close, in cells, a moving vehicle has to come before pawns run. Eight is vanilla's own threshold
    /// for fleeing a hostile (FleeUtility.FleeWhenDistToHostileLessThan).
    /// </summary>
    [UsedImplicitly]
    public readonly float frightenRadius = 8f;

    public CompProperties_VehicleScare() {
        compClass = typeof(CompVehicleScare);
    }
}
