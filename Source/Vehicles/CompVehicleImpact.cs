using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// Shoves whoever is in the way of a moving vehicle clear, and runs them over at speed.
/// </summary>
/// <remarks>
/// Only pawns ahead of the vehicle along its heading are hit; to the sides and behind, they are just moved aside.
/// Being hit is a moment, not a state: insideLastTick records the way in, and the pawn is shoved clear at once.
/// </remarks>
[UsedImplicitly]
public class CompVehicleImpact : ThingComp {
    /// <summary>
    /// Five ticks is a third of a cell at driving speed, so a pawn cannot be passed over between checks, and
    /// IsHashIntervalTick staggers a convoy instead of checking every vehicle on the same tick.
    /// </summary>
    private const int CheckInterval = 5;

    /// <summary>Who was inside the body at the previous check, so an impact happens once per person.</summary>
    private readonly HashSet<Pawn> insideLastTick = [];

    private readonly List<Pawn> insideNow = [];

    private const float ShoveRadius = 4f;

    public override void CompTick() {
        if (parent is not { Spawned: true }) {
            return;
        }

        var vehicle = (Vehicle)parent;
        if (!parent.IsHashIntervalTick(CheckInterval) || !vehicle.follower.Moving) {
            insideLastTick.Clear();
            return;
        }

        // Collected before anything is moved: shoving a pawn edits the thing list of the cell it stood on.
        var rect = vehicle.OccupiedRect();
        insideNow.Clear();
        foreach (var cell in rect) {
            foreach (var thing in cell.GetThingList(vehicle.Map)) {
                // One creature can cover several cells of the body.
                if (thing is Pawn pawn && !insideNow.Contains(pawn)) {
                    insideNow.Add(pawn);
                }
            }
        }

        if (insideNow.Count > 0) {
            var forward = Forward(vehicle);
            var centre = rect.CenterVector3;
            var fast = vehicle.follower.Speed >= vehicle.props.impactSpeed;

            foreach (var pawn in insideNow) {
                var ahead = Vector3.Dot(pawn.Position.ToVector3Shifted() - centre, forward) > 0f;
                if (fast && ahead && !insideLastTick.Contains(pawn)) {
                    Crush(pawn, vehicle);
                }

                ShoveClear(pawn, vehicle, rect);
            }
        }

        insideLastTick.Clear();
        foreach (var pawn in insideNow) {
            insideLastTick.Add(pawn);
        }
    }

    private static Vector3 Forward(Vehicle vehicle) {
        var radians = vehicle.follower.Heading * Mathf.Deg2Rad;
        return new Vector3(Mathf.Sin(radians), 0f, Mathf.Cos(radians));
    }

    private static void Crush(Pawn pawn, Vehicle vehicle) {
        // No SourceCategory.Collapse: that means nobody is to blame, and vanilla skips it so hives, lords and
        // faction relations treat the death as an accident. Running someone over is not an accident.
        var damage = new DamageInfo(AxleDamageDefOf.Axle_VehicleImpact, vehicle.props.impactDamage.RandomInRange,
            0f, -1f, vehicle);
        damage.SetBodyRegion(BodyPartHeight.Bottom, BodyPartDepth.Outside);
        pawn.TakeDamage(damage);
    }

    /// <summary>
    /// Steps a pawn off the body, nearest cell first.
    /// </summary>
    /// <remarks>
    /// Not CellFinder.TryFindBestPawnStandCell: a driving vehicle's own cells are standable, so the best stand
    /// cell could be one underneath it.
    /// </remarks>
    private static void ShoveClear(Pawn pawn, Vehicle vehicle, CellRect rect) {
        // Whoever the impact just killed is a corpse, and Notify_Teleported needs a spawned pawn.
        if (!pawn.Spawned || pawn.Dead) {
            return;
        }

        foreach (var cell in GenRadial.RadialCellsAround(pawn.Position, ShoveRadius, useCenter: false)) {
            if (!cell.InBounds(vehicle.Map) || !cell.Standable(vehicle.Map) || rect.Contains(cell)) {
                continue;
            }

            pawn.Position = cell;
            pawn.Notify_Teleported(endCurrentJob: true, resetTweenedPos: false);
            return;
        }
    }
}

[UsedImplicitly]
public class CompProperties_VehicleImpact : CompProperties {
    public CompProperties_VehicleImpact() {
        compClass = typeof(CompVehicleImpact);
    }
}
