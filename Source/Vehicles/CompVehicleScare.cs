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
/// The trigger is ours; the reaction is vanilla's FleeUtility.FleeJob. Vanilla's own startle would run the pawn
/// 28 cells further off than it already is, which reads as a rout rather than a flinch, so the distance is ours.
/// Vanilla's hostility response cannot do this: it finds threats in the attack-target cache, which a vehicle is
/// not in, and in ThingRequestGroup.AlwaysFlee, which is asked about with no distance check at all.
/// </remarks>
[UsedImplicitly]
public class CompVehicleScare : ThingComp {
    /// <summary>How often to look. A vehicle at speed covers little ground in half a second.</summary>
    private const int CheckInterval = 30;

    /// <summary>
    /// How much further from the vehicle a frightened pawn runs than it already is. Vanilla's startle uses 28.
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

            // Wild flyers leave the map instead, as they do for vanilla's own startle.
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

        if (pawn.CurJobDef == JobDefOf.Flee || pawn.CurJobDef == JobDefOf.FleeAndCower) {
            return false;
        }

        return pawn.Position.DistanceToSquared(vehicle.Position) <= radiusSquared
               && GenSight.LineOfSight(pawn.Position, vehicle.Position, vehicle.Map);
    }
}

[UsedImplicitly]
public class CompProperties_VehicleScare : CompProperties {
    /// <summary>
    /// How close, in cells, a moving vehicle comes before pawns run. Eight is vanilla's own threshold for
    /// fleeing a hostile (FleeUtility.FleeWhenDistToHostileLessThan).
    /// </summary>
    [UsedImplicitly]
    public readonly float frightenRadius = 8f;

    public CompProperties_VehicleScare() {
        compClass = typeof(CompVehicleScare);
    }
}
