using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <remarks>
/// Marks are flecks (pure decoration, never in the thing list), laid by distance travelled rather than every
/// tick so a vehicle crossing a map stays cheap.
/// </remarks>
[UsedImplicitly]
public class CompVehicleTracks : ThingComp {
    private Vector3 lastMarkPos;

    private CompProperties_VehicleTracks Props => (CompProperties_VehicleTracks)props;

    private Vehicle Vehicle => (Vehicle)parent;

    public override void CompTick() {
        if (parent is not { Spawned: true }) {
            return;
        }

        var here = parent.DrawPos;
        if ((here - lastMarkPos).MagnitudeHorizontalSquared() < Props.interval * Props.interval) {
            return;
        }

        lastMarkPos = here;
        LayRuts(here, Vehicle.follower.Heading);
    }

    private void LayRuts(Vector3 pos, float heading) {
        var map = parent.Map;

        foreach (var side in Props.sides) {
            var offset = Quaternion.Euler(0f, heading, 0f) * new Vector3(side * Props.halfWidth, 0f, 0f);
            var cell = (pos + offset).ToIntVec3();

            if (!cell.InBounds(map) || !cell.GetTerrain(map).takeFootprints) {
                continue;
            }

            // Pass the true heading: a fleck turns freely, unlike the four-way cardinal rotation.
            FleckMaker.PlaceFootprint(pos + offset, map, heading);
        }
    }
}

// ReSharper disable once InconsistentNaming
public class CompProperties_VehicleTracks : CompProperties {
    /// <summary>How far the vehicle travels between marks, in cells.</summary>
    [UsedImplicitly]
    public float interval = 0.6f;

    /// <summary>How far the ruts sit either side of the hull's centre line, in cells.</summary>
    [UsedImplicitly]
    public float halfWidth = 1f;

    /// <summary>Which sides lay a rut: -1 left, 1 right.</summary>
    [UsedImplicitly]
    public float[] sides = [-1f, 1f];

    public CompProperties_VehicleTracks() {
        compClass = typeof(CompVehicleTracks);
    }
}