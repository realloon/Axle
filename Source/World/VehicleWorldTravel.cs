using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Pathing;
using Axle.Vehicles;

namespace Axle.World;

public static class VehicleWorldTravel {
    public static void OrderToTile(VehicleWorldObject vehicle, PlanetTile tile,
        VehicleArrivalAction? arrivalAction = null) {
        if (!tile.Valid || vehicle.follower.StartPath(tile, arrivalAction)) return;

        Messages.Message("Axle_CannotDriveThere".Translate(), vehicle, MessageTypeDefOf.RejectInput, historical: false);
    }

    public static void Depart(Vehicle vehicle, PlanetTile destination, VehicleArrivalAction? arrivalAction = null) {
        var world = (VehicleWorldObject)WorldObjectMaker.MakeWorldObject(AxleWorldObjectDefOf.Axle_VehicleWorldObject);
        world.Tile = vehicle.Map.Tile;
        world.TakeVehicle(vehicle);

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
            Messages.Message("Axle_NoEntryCell".Translate(vehicle.LabelShort.Named("VEHICLE")),
                MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        var rot = InwardRot(map, cell);
        world.ReleaseVehicle();
        Find.WorldObjects.Remove(world);
        GenSpawn.Spawn(vehicle, cell, map, rot);

        // Only after spawning: SpawnSetup runs follower.Init(), which faces every new arrival north.
        vehicle.follower.SetHeading(rot.AsAngle);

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
        var band = Math.Max(vehicle.def.size.x, vehicle.def.size.z);
        var rect = vehicle.OccupiedRect();
        return rect.Min.x < band ||
               rect.Min.z < band ||
               rect.Max.x >= map.Size.x - band ||
               rect.Max.z >= map.Size.z - band;
    }

    private static bool TouchesMapEdge(CellRect rect, Map map) =>
        rect.Min.x <= 0 || rect.Min.z <= 0 ||
        rect.Max.x >= map.Size.x - 1 ||
        rect.Max.z >= map.Size.z - 1;

    /// <remarks>
    /// Entry rejects fogged cells, as vanilla does when it puts a party down; exit does not, or a vehicle
    /// already parked in fog could never drive out.
    /// </remarks>
    private static bool TryFindEdgeCell(Vehicle vehicle, Map map, bool mustTouchEdge, bool mustBeUnfogged,
        out IntVec3 cell) {
        var band = Math.Max(vehicle.def.size.x, vehicle.def.size.z);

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

        List<IntVec3> candidates = [];
        CollectEdgeCandidates(vehicle, map, band, mustTouchEdge, mustBeUnfogged, candidates);
        return candidates.TryRandomElement(out cell);
    }

    private static IntVec3 InwardStep(Map map, IntVec3 cell) {
        var inward = map.Center - cell;
        return Math.Abs(inward.x) > Math.Abs(inward.z)
            ? new IntVec3(inward.x > 0 ? 1 : -1, 0, 0)
            : new IntVec3(0, 0, inward.z > 0 ? 1 : -1);
    }

    /// <remarks>
    /// Facing out costs nothing: a footprint is centred on its position, so a half turn leaves the same rect.
    /// </remarks>
    public static int OutwardBucket(Map map, IntVec3 cell) =>
        VehicleNavigationGrid.HeadingToBucket(InwardRot(map, cell).AsAngle + 180f);

    private static Rot4 InwardRot(Map map, IntVec3 cell) {
        var step = InwardStep(map, cell);
        return step.x switch {
            > 0 => Rot4.East,
            < 0 => Rot4.West,
            _ => step.z > 0 ? Rot4.North : Rot4.South
        };
    }

    private static void CollectEdgeCandidates(Vehicle vehicle, Map map, int thickness, bool mustTouchEdge,
        bool mustBeUnfogged, List<IntVec3> candidates) {
        var sizeX = map.Size.x;
        var sizeZ = map.Size.z;
        var tZ = Math.Min(thickness, sizeZ);
        var topStart = Math.Max(tZ, sizeZ - thickness);
        var tX = Math.Min(thickness, sizeX);
        var rightStart = Math.Max(tX, sizeX - thickness);

        for (var z = 0; z < tZ; z++) {
            for (var x = 0; x < sizeX; x++) {
                var c = new IntVec3(x, 0, z);
                if (Fits(vehicle, map, c, mustTouchEdge, mustBeUnfogged)) candidates.Add(c);
            }
        }

        for (var z = topStart; z < sizeZ; z++) {
            for (var x = 0; x < sizeX; x++) {
                var c = new IntVec3(x, 0, z);
                if (Fits(vehicle, map, c, mustTouchEdge, mustBeUnfogged)) candidates.Add(c);
            }
        }

        for (var z = tZ; z < topStart; z++) {
            for (var x = 0; x < tX; x++) {
                var c = new IntVec3(x, 0, z);
                if (Fits(vehicle, map, c, mustTouchEdge, mustBeUnfogged)) candidates.Add(c);
            }

            for (var x = rightStart; x < sizeX; x++) {
                var c = new IntVec3(x, 0, z);
                if (Fits(vehicle, map, c, mustTouchEdge, mustBeUnfogged)) candidates.Add(c);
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

        if (mustTouchEdge) {
            if (!vehicle.CanParkAt(cell, OutwardBucket(map, cell))) {
                return false;
            }

            var manager = map.GetComponent<VehiclePathingManager>();
            if (manager != null && vehicle.Spawned && !manager.CanRegionReach(vehicle, vehicle.Position, cell)) {
                return false;
            }
        }

        return true;
    }
}