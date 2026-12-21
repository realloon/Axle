using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>
/// Pawns close to a moving vehicle get out of its way.
/// </summary>
/// <remarks>
/// The reaction is vanilla's FleeUtility.FleeJob, but the trigger and distance are ours. Vanilla's hostility
/// response cannot do this: a vehicle is not in the attack-target cache, and ThingRequestGroup.AlwaysFlee is
/// asked with no distance check.
/// </remarks>
[UsedImplicitly]
public class CompVehicleScare : ThingComp {
    /// <summary>A vehicle covers little ground in half a second, so 30 ticks is often enough.</summary>
    private const int CheckInterval = 30;

    /// <summary>How much further from the vehicle a fleeing pawn runs. Vanilla's startle uses 28.</summary>
    private const int FleeDistance = 12;

    private CompProperties_VehicleScare Props => (CompProperties_VehicleScare)props;

    public override void CompTick() {
        if (parent is not { Spawned: true } || !parent.IsHashIntervalTick(CheckInterval)) return;

        var vehicle = (Vehicle)parent;
        if (!vehicle.follower.Moving) return;

        var radiusSquared = Props.frightenRadius * Props.frightenRadius;
        var pawns = vehicle.Map.mapPawns.AllPawnsSpawned;
        foreach (var pawn in pawns) {
            if (!Frightens(vehicle, pawn, radiusSquared)) continue;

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
        pawn.RaceProps.canLeaveMapFlying &&
        pawn.Faction != Faction.OfPlayer &&
        !pawn.Position.Roofed(pawn.Map) &&
        !pawn.IsQuestLodger() &&
        pawn.flight.CanEverFly &&
        Rand.Chance(pawn.RaceProps.leaveMapOnFleeChance);

    private static bool Frightens(Vehicle vehicle, Pawn pawn, float radiusSquared) {
        if (pawn.Dead || pawn.Downed || pawn.Drafted || !pawn.Awake() || pawn.InMentalState ||
            pawn.RaceProps.IsMechanoid) {
            return false;
        }

        if (pawn.CurJobDef == JobDefOf.Flee || pawn.CurJobDef == JobDefOf.FleeAndCower) {
            return false;
        }

        if (pawn.CurJobDef == AxleJobDefOf.Axle_BoardVehicle && pawn.CurJob?.targetA.Thing == vehicle) {
            return false;
        }

        return pawn.Position.DistanceToSquared(vehicle.Position) <= radiusSquared &&
               GenSight.LineOfSight(pawn.Position, vehicle.Position, vehicle.Map,
                   CellRect.SingleCell(pawn.Position), vehicle.OccupiedRect());
    }
}

// ReSharper disable once InconsistentNaming
public class CompProperties_VehicleScare : CompProperties {
    /// <summary>
    /// How close, in cells, a moving vehicle comes before pawns run. Eight is vanilla's own threshold for
    /// fleeing a hostile (FleeUtility.FleeWhenDistToHostileLessThan).
    /// </summary>
    [UsedImplicitly] public readonly float frightenRadius = 8f;

    public CompProperties_VehicleScare() {
        compClass = typeof(CompVehicleScare);
    }
}