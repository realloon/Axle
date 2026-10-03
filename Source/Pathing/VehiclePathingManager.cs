using JetBrains.Annotations;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Verse;
using Axle.Vehicles;

namespace Axle.Pathing;

/// <summary>
/// Per-map pathing service. Owns the baked per-type navigation grids, a stable snapshot of the
/// live path grids, and a small set of reusable A* jobs. Moves are enqueued and scheduled one at
/// a time so worker threads do the work instead of the main thread waiting on it.
/// </summary>
[UsedImplicitly]
public sealed class VehiclePathingManager(Map map) : MapComponent(map) {
    private readonly Dictionary<ThingDef, VehicleNavigationGrid> grids = new();
    private readonly Queue<PathRequest> pending = new();
    private readonly List<IntVec3> deliveredPath = new();

    private NativeArray<int2> dirs;
    private NativeArray<int> costSnapshot;
    private NativeArray<byte> walkableSnapshot;
    private bool arraysReady;

    private readonly int numCells = map.cellIndices.NumGridCells;
    private readonly PathScratch asyncScratch = new(map.cellIndices.NumGridCells);
    private readonly PathScratch syncScratch = new(map.cellIndices.NumGridCells);
    private JobHandle activeHandle;
    private PathRequest activeRequest;
    private bool hasActive;

    private readonly List<IntVec3> dirtyCells = new();
    private readonly HashSet<IntVec3> dirtyCellSet = new();
    private const int FullRebuildThreshold = 1024;
    private bool subscribed;

    public override void FinalizeInit() {
        InitializeArrays();

        // Loaded things spawn before Map.FinalizeInit recalculates path costs, so a grid baked
        // during load may predate the live path grid. Rebuild it now that costs are populated.
        foreach (var grid in grids.Values) {
            grid.Rebuild(map);
        }

        if (subscribed || map.events == null) return;

        map.events.PathCostRecalculate += OnCellChanged;
        map.events.BuildingSpawned += OnBuildingChanged;
        map.events.BuildingDespawned += OnBuildingChanged;
        subscribed = true;
    }

    private void OnCellChanged(IntVec3 cell) {
        MarkDirty(cell);
    }

    private void OnBuildingChanged(Building building) {
        MarkDirty(building.OccupiedRect());
    }

    private void MarkDirty(IntVec3 cell) {
        if (!cell.InBounds(map)) return;

        if (dirtyCellSet.Add(cell)) {
            dirtyCells.Add(cell);
        }
    }

    private void MarkDirty(CellRect rect) {
        foreach (var cell in rect) {
            MarkDirty(cell);
        }
    }

    public void Precache(ThingDef def, VehicleProperties props) {
        EnsureGrid(def, props);
    }

    public void RequestPath(VehiclePathFollower follower, Vehicle vehicle, IntVec3 goal) {
        pending.Enqueue(new PathRequest { follower = follower, vehicle = vehicle, goal = goal });
    }

    public override void MapComponentTick() {
        if (hasActive && activeHandle.IsCompleted) {
            activeHandle.Complete();
            DeliverActive();
            hasActive = false;
        }

        if (dirtyCells.Count > 0 && !hasActive) {
            FlushDirty();
        }

        while (!hasActive && pending.Count > 0) {
            StartNext();
        }
    }

    private void FlushDirty() {
        if (dirtyCells.Count > FullRebuildThreshold) {
            RebuildAll();
        } else {
            UpdateSnapshotCells();
            foreach (var grid in grids.Values) {
                grid.RecalculateCells(map, dirtyCells);
            }
        }

        dirtyCells.Clear();
        dirtyCellSet.Clear();
    }

    private void UpdateSnapshotCells() {
        var pathGrid = map.pathing.Normal.pathGrid.Grid_Unsafe;
        var fenceGrid = map.pathing.FenceBlocked.pathGrid.Grid_Unsafe;
        foreach (var cell in dirtyCells) {
            var idx = map.cellIndices.CellToIndex(cell);
            var c = pathGrid[idx];
            costSnapshot[idx] = c;
            walkableSnapshot[idx] = (byte)(c < 10000 && fenceGrid[idx] < 10000 ? 1 : 0);
        }
    }

    private void StartNext() {
        var request = pending.Dequeue();
        var vehicle = request.vehicle;
        if (vehicle == null || !vehicle.Spawned || vehicle.Map != map) return;

        var grid = EnsureGrid(vehicle.def, vehicle.props);
        var generation = asyncScratch.NextGeneration();
        var job = BuildJob(grid, vehicle.def.size.x, vehicle.def.size.z, vehicle.props.baseMoveCost, vehicle.Position,
            request.goal, asyncScratch, generation);
        activeHandle = job.Schedule();
        activeRequest = request;
        hasActive = true;
    }

    private void DeliverActive() {
        var length = asyncScratch.outLength[0];
        deliveredPath.Clear();
        for (var i = 0; i < length; i++) {
            deliveredPath.Add(map.cellIndices.IndexToCell(asyncScratch.outPath[i]));
        }

        activeRequest.follower.OnPathFound(activeRequest.goal, deliveredPath, length > 0);
        activeRequest = default;
    }

    public bool FindPath(ThingDef def, VehicleProperties props, IntVec3 start, IntVec3 goal, List<IntVec3> result) {
        result.Clear();
        if (!start.InBounds(map) || !goal.InBounds(map)) return false;

        var grid = EnsureGrid(def, props);
        var generation = syncScratch.NextGeneration();
        var job = BuildJob(grid, def.size.x, def.size.z, props.baseMoveCost, start, goal, syncScratch, generation);
        job.Schedule().Complete();

        var length = syncScratch.outLength[0];
        if (length <= 0) return false;

        for (var i = 0; i < length; i++) {
            result.Add(map.cellIndices.IndexToCell(syncScratch.outPath[i]));
        }

        return result.Count > 0;
    }

    private FindPathJob BuildJob(VehicleNavigationGrid grid, int bodyX, int bodyZ, int baseMoveCost, IntVec3 start,
        IntVec3 goal, PathScratch scratch, uint generation) {
        return new FindPathJob {
            blocked = grid.blocked,
            cost = costSnapshot,
            walkable = walkableSnapshot,
            dirs = dirs,
            sizeX = map.Size.x,
            sizeZ = map.Size.z,
            buckets = grid.buckets,
            bodyX = bodyX,
            bodyZ = bodyZ,
            startCell = map.cellIndices.CellToIndex(start),
            goalMinX = goal.x,
            goalMaxX = goal.x,
            goalMinZ = goal.z,
            goalMaxZ = goal.z,
            baseMoveCost = baseMoveCost,
            generation = generation,
            visitStamp = scratch.visitStamp,
            closedStamp = scratch.closedStamp,
            gScore = scratch.gScore,
            cameFrom = scratch.cameFrom,
            heap = scratch.heap,
            heapCapacity = scratch.heapCapacity,
            rawPath = scratch.rawPath,
            outPath = scratch.outPath,
            outLength = scratch.outLength,
        };
    }

    private VehicleNavigationGrid EnsureGrid(ThingDef def, VehicleProperties props) {
        if (grids.TryGetValue(def, out var grid)) return grid;

        grid = new VehicleNavigationGrid(def, props.orientationBuckets);
        grid.Build(map);
        grids[def] = grid;

        return grid;
    }

    private void InitializeArrays() {
        if (arraysReady) return;

        dirs = new NativeArray<int2>(8, Allocator.Persistent);
        dirs[0] = new int2(0, 1);
        dirs[1] = new int2(1, 1);
        dirs[2] = new int2(1, 0);
        dirs[3] = new int2(1, -1);
        dirs[4] = new int2(0, -1);
        dirs[5] = new int2(-1, -1);
        dirs[6] = new int2(-1, 0);
        dirs[7] = new int2(-1, 1);

        costSnapshot = new NativeArray<int>(numCells, Allocator.Persistent);
        walkableSnapshot = new NativeArray<byte>(numCells, Allocator.Persistent);
        arraysReady = true;
        RebuildSnapshots();
    }

    private void RebuildAll() {
        foreach (var grid in grids.Values) {
            grid.Rebuild(map);
        }

        RebuildSnapshots();
    }

    private void RebuildSnapshots() {
        var job = new SnapshotJob {
            pathGrid = map.pathing.Normal.pathGrid.Grid_Unsafe,
            fenceGrid = map.pathing.FenceBlocked.pathGrid.Grid_Unsafe,
            cost = costSnapshot,
            walkable = walkableSnapshot,
        };
        job.Schedule(numCells, 256).Complete();
    }

    public bool CanFit(ThingDef def, IntVec3 cell, Rot4 rot) {
        if (!grids.TryGetValue(def, out var grid)) {
            return cell.InBounds(map);
        }

        if (!cell.InBounds(map)) {
            return false;
        }

        var n = grid.buckets;
        var bucket = rot.AsInt * (n / 4) % n;
        return grid.blocked[map.cellIndices.CellToIndex(cell) * n + bucket] == 0;
    }

    /// <summary>
    /// True if the body fits at <paramref name="cell"/> for every orientation bucket swept
    /// between the two headings. Used to decide whether an in-place pivot is safe; if it is
    /// not (e.g. a tight garage), the follower backs out instead of turning through the walls.
    /// Uses the already-baked grid and never triggers a rebuild.
    /// </summary>
    public bool CanRotateInPlace(ThingDef def, IntVec3 cell, float fromHeading, float toHeading) {
        if (!grids.TryGetValue(def, out var grid)) {
            return true;
        }

        if (!cell.InBounds(map)) {
            return false;
        }

        var n = grid.buckets;
        var cellIndex = map.cellIndices.CellToIndex(cell);
        var from = HeadingToBucket(fromHeading, n);
        var to = HeadingToBucket(toHeading, n);
        var diff = ((to - from) % n + n) % n;
        var step = diff <= n / 2 ? 1 : -1;
        var b = from;
        for (var guard = 0; guard <= n; guard++) {
            if (grid.blocked[cellIndex * n + b] != 0) {
                return false;
            }

            if (b == to) {
                return true;
            }

            b = ((b + step) % n + n) % n;
        }

        return true;
    }

    private static int HeadingToBucket(float heading, int buckets) {
        var b = Mathf.RoundToInt(heading / (360f / buckets));
        return (b % buckets + buckets) % buckets;
    }

    public override void MapRemoved() {
        if (hasActive) {
            activeHandle.Complete();
            hasActive = false;
        }

        if (subscribed) {
            map.events.PathCostRecalculate -= OnCellChanged;
            map.events.BuildingSpawned -= OnBuildingChanged;
            map.events.BuildingDespawned -= OnBuildingChanged;
            subscribed = false;
        }

        foreach (var kv in grids) {
            kv.Value.Dispose();
        }

        grids.Clear();
        pending.Clear();
        dirtyCells.Clear();
        dirtyCellSet.Clear();

        asyncScratch.Dispose();
        syncScratch.Dispose();

        if (!arraysReady) return;

        dirs.Dispose();
        costSnapshot.Dispose();
        walkableSnapshot.Dispose();
        arraysReady = false;
    }
}

public struct PathRequest {
    public VehiclePathFollower follower;
    public Vehicle vehicle;
    public IntVec3 goal;
}