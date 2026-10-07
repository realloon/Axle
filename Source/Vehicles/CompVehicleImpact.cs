using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// What happens to whoever is standing where a vehicle is driving: shoved clear at a crawl, run into at speed.
/// </summary>
/// <remarks>
/// The body's cells are checked every tick, and the pawns on them are collected before any of them is moved,
/// because moving a pawn edits the thing list of the cell it was standing on - the same trap the parked
/// blockers ran into. A pawn counts as run into only when it is ahead of the vehicle's centre along its
/// heading, which is what the player's own command means by the front of a vehicle; to the sides and behind,
/// it is simply shoved clear. Whoever is run into is shoved clear as well, so that being hit is a moment and
/// not a state: the impact is recorded on the way in, and nobody is ground down over several ticks.
/// The damage is blunt trauma aimed at the legs, which is what a bumper meets: vanilla's Blunt damage kind,
/// so the skin takes bruises and the inside takes crush wounds, and its stun is what puts someone down. The
/// amount is borrowed from vanilla's thin roof collapse - the one thing in the game that runs a pawn over
/// from above - and the damage kind is ours only so that a death reads as being run over rather than beaten.
/// </remarks>
[UsedImplicitly]
public class CompVehicleImpact : ThingComp {
    /// <summary>
    /// How often the body is checked, in ticks. The check only has to be frequent enough that the body
    /// cannot pass over a cell between two of them: at 60 ticks a second and a driving speed of about four
    /// cells a second, five ticks is a third of a cell, and even a ten-cell-a-second vehicle covers less than
    /// one. IsHashIntervalTick staggers it per vehicle as well, so a convoy does not all check on one tick.
    /// </summary>
    private const int CheckInterval = 5;

    /// <summary>Who was inside the body at the previous check, so an impact happens once per person.</summary>
    private readonly HashSet<Pawn> insideLastTick = [];

    private readonly List<Pawn> insideNow = [];

    /// <summary>How far a shoved pawn may be moved to get it off the body. Nearest first, so it is a step.</summary>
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

    /// <summary>The direction the vehicle is pointing, which is what "the front" means to the player.</summary>
    private static Vector3 Forward(Vehicle vehicle) {
        var radians = vehicle.follower.Heading * Mathf.Deg2Rad;
        return new Vector3(Mathf.Sin(radians), 0f, Mathf.Cos(radians));
    }

    private static void Crush(Pawn pawn, Vehicle vehicle) {
        // No SourceCategory.Collapse: that category means nobody is to blame, and vanilla's own collapse
        // handling skips it precisely so hives, lords and faction relations treat it as an accident. A
        // vehicle running someone over is neither, which is also how vanilla's gravship crash deals damage.
        var damage = new DamageInfo(AxleDamageDefOf.Axle_VehicleImpact, vehicle.props.impactDamage.RandomInRange,
            0f, -1f, vehicle);
        damage.SetBodyRegion(BodyPartHeight.Bottom, BodyPartDepth.Outside);
        pawn.TakeDamage(damage);
    }

    /// <summary>
    /// Puts a pawn down outside the body.
    /// </summary>
    /// <remarks>
    /// Walking outwards with GenRadial rather than picking a random cell nearby: GenRadial is ordered by
    /// distance, so the pawn steps off the body instead of being thrown clear of it, which is what a shove
    /// should look like. Deliberately not CellFinder.TryFindBestPawnStandCell either, because while the
    /// vehicle is driving its own cells are perfectly standable - it only blocks them once parked - so the
    /// best stand cell would happily be one underneath it.
    /// </remarks>
    private static void ShoveClear(Pawn pawn, Vehicle vehicle, CellRect rect) {
        // Whoever the impact just killed is a corpse now, and a corpse is no longer a spawned pawn:
        // Notify_Teleported reaches for the rendering tweener, which only a spawned pawn has.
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

/// <summary>Marker only: how hard a vehicle hits is part of its own properties.</summary>
[UsedImplicitly]
public class CompProperties_VehicleImpact : CompProperties {
    public CompProperties_VehicleImpact() {
        compClass = typeof(CompVehicleImpact);
    }
}
