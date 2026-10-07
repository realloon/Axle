using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <summary>
/// Moving a vehicle between a local map and the world map. Crew and cargo stay inside it; only the vehicle
/// changes owner.
/// </summary>
public static class VehicleWorldTravel {
    public static void OrderToTile(VehicleWorldObject vehicle, PlanetTile tile,
        VehicleArrivalAction? arrivalAction = null) {
        if (!tile.Valid) return;
        if (vehicle.follower.StartPath(tile, arrivalAction)) return;

        Messages.Message("Axle_CannotDriveThere".Translate(), vehicle, MessageTypeDefOf.RejectInput,
            historical: false);
    }

    /// <summary>Sends a spawned vehicle to the world map, then straight on to the picked tile, as one order.</summary>
    public static void Depart(Vehicle vehicle, PlanetTile destination, VehicleArrivalAction? arrivalAction = null) {
        var world = (VehicleWorldObject)WorldObjectMaker.MakeWorldObject(AxleWorldObjectDefOf.Axle_VehicleWorldObject);
        world.Tile = vehicle.Map.Tile;
        world.TakeVehicle(vehicle);

        // Only now is the object complete enough to be seen by anything else in the world.
        Find.WorldObjects.Add(world);
        OrderToTile(world, destination, arrivalAction);
    }

    /// <remarks>
    /// Not CellFinder.TryFindRandomEdgeCellWith: it only offers the outermost ring, which a three-by-five
    /// footprint cannot fit on the north and east sides.
    /// </remarks>
    public static void Enter(VehicleWorldObject world, Map map) {
        var vehicle = world.Vehicle;

        if (!TryFindEdgeCell(vehicle, map, out var cell)) {
            Messages.Message("Axle_NoEntryCell".Translate(vehicle.LabelShort),
                MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        var rot = InwardRot(map, cell);
        world.ReleaseVehicle();
        Find.WorldObjects.Remove(world);
        GenSpawn.Spawn(vehicle, cell, map, rot);

        // Only after spawning: SpawnSetup runs follower.Init(), which faces every new arrival north.
        vehicle.follower.SetHeading(rot.AsAngle);

        // Follow with the camera the way vanilla follows an arriving caravan: the player was on the world map.
        CameraJumper.TryJumpAndSelect(vehicle);
    }

    private static bool TryFindEdgeCell(Vehicle vehicle, Map map, out IntVec3 cell) =>
        TryFindEdgeCell(vehicle, map, mustTouchEdge: false, mustBeUnfogged: true, out cell);

    /// <summary>Exit cell: must touch the boundary, because leaving is triggered by standing on the edge.</summary>
    public static bool TryFindExitCell(Vehicle vehicle, Map map, out IntVec3 cell) =>
        TryFindEdgeCell(vehicle, map, mustTouchEdge: true, mustBeUnfogged: false, out cell);

    /// <summary>
    /// Whether the vehicle has finished driving out. Deliberately a band, not the exact boundary line, so the
    /// answer does not depend on the vehicle's rotation.
    /// </summary>
    public static bool IsNearMapEdge(Vehicle vehicle) {
        var map = vehicle.Map;
        var band = Mathf.Max(vehicle.def.size.x, vehicle.def.size.z);
        var rect = vehicle.OccupiedRect();
        return rect.Min.x < band || rect.Min.z < band
                                 || rect.Max.x >= map.Size.x - band || rect.Max.z >= map.Size.z - band;
    }

    private static bool TouchesMapEdge(CellRect rect, Map map) =>
        rect.Min.x <= 0 || rect.Min.z <= 0 || rect.Max.x >= map.Size.x - 1 || rect.Max.z >= map.Size.z - 1;

    /// <remarks>
    /// Entry rejects fogged cells, as vanilla does when it puts a party down; exit does not, or a vehicle
    /// already parked in fog could never drive out.
    /// </remarks>
    private static bool TryFindEdgeCell(Vehicle vehicle, Map map, bool mustTouchEdge, bool mustBeUnfogged,
        out IntVec3 cell) {
        var band = Mathf.Max(vehicle.def.size.x, vehicle.def.size.z);
        var candidates = EdgeBand(map, band)
            .Where(c => Fits(vehicle, map, c, mustTouchEdge, mustBeUnfogged)).ToList();

        // Vanilla's edge-entry bias: usually arrive along a road. A road tile is a rim cell and a footprint
        // cannot be centred on the rim, so step inward until it fits.
        if (Rand.Chance(CellFinder.EdgeRoadChance_Neutral)) {
            foreach (var road in map.roadInfo.roadEdgeTiles.InRandomOrder()) {
                var step = InwardStep(map, road);
                for (var i = 1; i <= band; i++) {
                    var c = road + step * i;
                    if (!Fits(vehicle, map, c, mustTouchEdge, mustBeUnfogged)) continue;

                    cell = c;
                    return true;
                }
            }
        }

        return candidates.TryRandomElement(out cell);
    }

    private static IntVec3 InwardStep(Map map, IntVec3 cell) {
        var inward = map.Center - cell;
        return Mathf.Abs(inward.x) > Mathf.Abs(inward.z)
            ? new IntVec3(inward.x > 0 ? 1 : -1, 0, 0)
            : new IntVec3(0, 0, inward.z > 0 ? 1 : -1);
    }

    /// <summary>
    /// The parking bucket that faces away from the map, i.e. the direction the vehicle is driving out in.
    /// </summary>
    /// <remarks>
    /// Facing out costs nothing: a footprint is centred on its position, so a half turn leaves the same rect.
    /// </remarks>
    public static int OutwardBucket(Vehicle vehicle, Map map, IntVec3 cell) {
        var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
        var step = 360f / buckets;
        return Mathf.RoundToInt((InwardRot(map, cell).AsAngle + 180f) / step) % buckets;
    }

    private static Rot4 InwardRot(Map map, IntVec3 cell) {
        var step = InwardStep(map, cell);
        return step.x switch {
            > 0 => Rot4.East,
            < 0 => Rot4.West,
            _ => step.z > 0 ? Rot4.North : Rot4.South
        };
    }

    private static IEnumerable<IntVec3> EdgeBand(Map map, int thickness) {
        foreach (var c in CellRect.WholeMap(map)) {
            var toEdge = Mathf.Min(Mathf.Min(c.x, c.z), Mathf.Min(map.Size.x - 1 - c.x, map.Size.z - 1 - c.z));
            if (toEdge < thickness) {
                yield return c;
            }
        }
    }

    /// <remarks>
    /// Not GenSpawn.CanSpawnAt: it re-tests only the rect's corner cell for walkability and things (a vanilla
    /// bug) and drags in building interaction-cell rules. Standing rules out walls, water and buildings while
    /// still allowing grass and filth.
    /// </remarks>
    private static bool Fits(Vehicle vehicle, Map map, IntVec3 cell, bool mustTouchEdge, bool mustBeUnfogged) {
        var rect = GenAdj.OccupiedRect(cell, InwardRot(map, cell), vehicle.def.size);
        if (!rect.InBounds(map)) {
            return false;
        }

        if (mustTouchEdge && !TouchesMapEdge(rect, map)) {
            return false;
        }

        foreach (var c in rect) {
            if (!c.Standable(map) || (mustBeUnfogged && c.Fogged(map))) {
                return false;
            }
        }

        return true;
    }
}