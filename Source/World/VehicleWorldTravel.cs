using Axle.Vehicles;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Axle.World;

/// <summary>
/// Moving a vehicle between a local map and the world map. The crew and cargo never move on their own: they
/// stay inside the vehicle, which is the only thing that changes owner.
/// </summary>
public static class VehicleWorldTravel {
    /// <summary>Sends the vehicle to a tile the player clicked, or says why it cannot go.</summary>
    public static void OrderToTile(VehicleWorldObject vehicle, PlanetTile tile, VehicleArrivalAction? arrivalAction = null) {
        if (!tile.Valid) {
            return;
        }

        if (vehicle.follower.StartPath(tile, arrivalAction)) {
            return;
        }

        Messages.Message("Axle: the vehicle cannot drive there.", vehicle, MessageTypeDefOf.RejectInput,
            historical: false);
    }

    /// <summary>
    /// Sends a spawned vehicle onto the world map and straight after the tile the player picked, so
    /// departing is one order rather than two.
    /// </summary>
    public static void Depart(Vehicle vehicle, PlanetTile destination) {
        var world = (VehicleWorldObject)WorldObjectMaker.MakeWorldObject(AxleWorldObjectDefOf.Axle_VehicleWorldObject);
        world.Tile = vehicle.Map.Tile;
        world.TakeVehicle(vehicle);

        // Only now is the object complete enough to be seen by anything else in the world.
        Find.WorldObjects.Add(world);
        OrderToTile(world, destination);
    }

    /// <summary>
    /// Drives the vehicle back onto a map near its edge, facing the middle of the map.
    /// </summary>
    /// <remarks>
    /// Not CellFinder.TryFindRandomEdgeCellWith: it only ever offers cells on the outermost ring, which a
    /// three-by-five vehicle cannot use on the north and east sides at all (the footprint would run off the
    /// map) and which the rim itself often blocks. The candidates here are the band of cells within one
    /// vehicle length of the edge, so the vehicle still arrives from the edge but can use a spot its whole
    /// footprint fits in.
    /// </remarks>
    public static void Enter(VehicleWorldObject world, Map map) {
        var vehicle = world.Vehicle;

        if (!TryFindEdgeCell(vehicle, map, out var cell)) {
            Messages.Message("Axle: there is nowhere at the map edge for the vehicle to drive in.",
                MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        var rot = InwardRot(map, cell);
        world.ReleaseVehicle();
        Find.WorldObjects.Remove(world);
        GenSpawn.Spawn(vehicle, cell, map, rot);

        // Only after spawning: SpawnSetup runs follower.Init(), which faces every new arrival north.
        vehicle.follower.SetHeading(rot.AsAngle);

        // Bring the camera along, the way vanilla follows a caravan that has arrived somewhere: the player was
        // looking at the world map, so without this the vehicle drives in off screen.
        CameraJumper.TryJumpAndSelect(vehicle);
    }

    /// <summary>
    /// A cell near the map edge whose whole footprint fits, preferring one a road crosses the rim at. Used
    /// when the vehicle arrives on a map.
    /// </summary>
    public static bool TryFindEdgeCell(Vehicle vehicle, Map map, out IntVec3 cell) =>
        TryFindEdgeCell(vehicle, map, mustTouchEdge: false, out cell);

    /// <summary>
    /// A cell at the edge whose whole footprint fits and actually touches the boundary. Used when the vehicle
    /// drives out, because leaving is triggered by standing on the edge - a spot merely near it would leave
    /// the vehicle parked there forever.
    /// </summary>
    public static bool TryFindExitCell(Vehicle vehicle, Map map, out IntVec3 cell) =>
        TryFindEdgeCell(vehicle, map, mustTouchEdge: true, out cell);

    /// <summary>
    /// Whether the vehicle is standing out at the map edge. Deliberately a band rather than the single line
    /// the boundary is: this is the question "has it finished driving out", and answering it from the exact
    /// cells would make it depend on the vehicle's rotation, which is how a vehicle that arrived along the
    /// edge could sit there as a world object's departure that never happened.
    /// </summary>
    public static bool IsNearMapEdge(Vehicle vehicle) {
        var map = vehicle.Map;
        var band = Mathf.Max(vehicle.def.size.x, vehicle.def.size.z);
        var rect = GenAdj.OccupiedRect(vehicle);
        return rect.Min.x < band || rect.Min.z < band
               || rect.Max.x >= map.Size.x - band || rect.Max.z >= map.Size.z - band;
    }

    private static bool TouchesMapEdge(CellRect rect, Map map) =>
        rect.Min.x <= 0 || rect.Min.z <= 0 || rect.Max.x >= map.Size.x - 1 || rect.Max.z >= map.Size.z - 1;

    private static bool TryFindEdgeCell(Vehicle vehicle, Map map, bool mustTouchEdge, out IntVec3 cell) {
        var band = Mathf.Max(vehicle.def.size.x, vehicle.def.size.z);
        var candidates = new List<IntVec3>();
        foreach (var c in EdgeBand(map, band)) {
            if (Fits(vehicle, map, c, mustTouchEdge)) {
                candidates.Add(c);
            }
        }

        // Vanilla's edge-entry bias: usually arrive along a road. A road tile is a rim cell, and a footprint
        // can never be centred on the rim - half of it would be off the map - so the road picks the line to
        // come in on and the vehicle takes the first cell inward from it that fits.
        if (Rand.Chance(CellFinder.EdgeRoadChance_Neutral)) {
            foreach (var road in map.roadInfo.roadEdgeTiles.InRandomOrder()) {
                var step = InwardStep(map, road);
                for (var i = 1; i <= band; i++) {
                    var c = road + step * i;
                    if (Fits(vehicle, map, c, mustTouchEdge)) {
                        cell = c;
                        return true;
                    }
                }
            }
        }

        return candidates.TryRandomElement(out cell);
    }

    /// <summary>The unit step from a cell towards the middle of the map, along the dominant axis.</summary>
    private static IntVec3 InwardStep(Map map, IntVec3 cell) {
        var inward = map.Center - cell;
        if (Mathf.Abs(inward.x) > Mathf.Abs(inward.z)) {
            return new IntVec3(inward.x > 0 ? 1 : -1, 0, 0);
        }

        return new IntVec3(0, 0, inward.z > 0 ? 1 : -1);
    }

    /// <summary>
    /// The parking bucket that faces away from the map, i.e. towards the edge being left by. A vehicle driving
    /// out is ordered to park with this orientation, because that is the direction it is going.
    /// </summary>
    /// <remarks>
    /// Facing out rather than in costs nothing: the occupied rect only distinguishes horizontal from vertical
    /// (three-by-five against five-by-three), and a footprint is centred on its position, so a half turn leaves
    /// exactly the same rect as the one the edge cell was chosen for.
    /// </remarks>
    public static int OutwardBucket(Vehicle vehicle, Map map, IntVec3 cell) {
        var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
        var step = 360f / buckets;
        return Mathf.RoundToInt((InwardRot(map, cell).AsAngle + 180f) / step) % buckets;
    }

    /// <summary>The cardinal direction pointing from a cell towards the middle of the map.</summary>
    private static Rot4 InwardRot(Map map, IntVec3 cell) {
        var step = InwardStep(map, cell);
        if (step.x > 0) {
            return Rot4.East;
        }

        if (step.x < 0) {
            return Rot4.West;
        }

        return step.z > 0 ? Rot4.North : Rot4.South;
    }

    private static IEnumerable<IntVec3> EdgeBand(Map map, int thickness) {
        foreach (var c in CellRect.WholeMap(map)) {
            var toEdge = Mathf.Min(Mathf.Min(c.x, c.z), Mathf.Min(map.Size.x - 1 - c.x, map.Size.z - 1 - c.z));
            if (toEdge < thickness) {
                yield return c;
            }
        }
    }

    /// <summary>
    /// Whether the vehicle's whole footprint fits at a cell while posing as the inward rotation, optionally
    /// requiring it to reach the map boundary as well.
    /// </summary>
    /// <remarks>
    /// Deliberately not GenSpawn.CanSpawnAt, which re-tests only the rect's corner cell for walkability and
    /// things (a vanilla oversight - the loop iterates the rect but tests <c>c</c>) and which also drags in
    /// building rules about interaction cells. Standing is what rules out walls, water and buildings while
    /// still allowing grass and filth, so the vehicle can never arrive inside something solid.
    /// </remarks>
    private static bool Fits(Vehicle vehicle, Map map, IntVec3 cell, bool mustTouchEdge) {
        var rect = GenAdj.OccupiedRect(cell, InwardRot(map, cell), vehicle.def.size);
        if (!rect.InBounds(map)) {
            return false;
        }

        if (mustTouchEdge && !TouchesMapEdge(rect, map)) {
            return false;
        }

        foreach (var c in rect) {
            if (!c.Standable(map)) {
                return false;
            }
        }

        return true;
    }
}
