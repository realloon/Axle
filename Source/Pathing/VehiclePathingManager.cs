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

    private readonly List<Vehicle> vehicles = new();
    private readonly List<int> occupiedCells = new();
    private readonly List<int> syncOccupiedCells = new();
    private readonly Dictionary<Vehicle, ParkClaim> claims = new();
    private NativeArray<byte> occupied;
    private NativeArray<byte> syncOccupied;

    public long TerrainRevision { get; private set; }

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

    public void Register(Vehicle vehicle) {
        if (!vehicles.Contains(vehicle)) {
            vehicles.Add(vehicle);
        }
    }

    public void Unregister(Vehicle vehicle) {
        vehicles.Remove(vehicle);
    }

    /// <summary>
    /// Whether <paramref name="other"/> is a static obstacle for a route. Only vehicles that have
    /// stopped count; a moving vehicle is handled at the follower level (stop and wait), never by
    /// planning a route around its current position.
    /// </summary>
    /// <summary>
    /// Whether <paramref name="vehicle"/> may take the spot at <paramref name="cell"/> oriented
    /// <paramref name="rot"/>: it must fit the static world (terrain + stopped vehicles), not
    /// overlap a moving vehicle, and not collide with a spot another vehicle already claimed.
    /// </summary>
    public bool CanPark(Vehicle vehicle, IntVec3 cell, Rot4 rot) {
        if (!CanFit(vehicle, cell, rot)) return false;

        var body = GenAdj.OccupiedRect(cell, rot, vehicle.def.size);

        foreach (var v in vehicles) {
            if (v == vehicle || !v.Spawned || !v.follower.Moving) continue;
            if (body.Overlaps(v.OccupiedRect())) return false;
        }

        foreach (var kv in claims) {
            if (kv.Key == vehicle || !kv.Key.Spawned) continue;
            if (GenAdj.OccupiedRect(cell, rot, vehicle.def.size)
                .Overlaps(GenAdj.OccupiedRect(kv.Value.cell, kv.Value.rot, kv.Key.def.size))) {
                return false;
            }
        }

        return true;
    }

    public void ClaimPark(Vehicle vehicle, IntVec3 cell, Rot4 rot) {
        claims[vehicle] = new ParkClaim { cell = cell, rot = rot };
    }

    public void ReleasePark(Vehicle vehicle) {
        claims.Remove(vehicle);
    }

    private bool Blocks(Vehicle mover, Vehicle other) {
        if (other == mover || !other.Spawned || other.Map != map) return false;
        return !other.follower.Moving;
    }

    /// <summary>
    /// Plans vehicle-vs-vehicle encounters up front: for the freshly committed route of
    /// <paramref name="vehicle"/>, every crossing with an already-committed route is resolved
    /// geometrically (the later arrival yields) by giving the yielder a wait point. After smoothing
    /// both routes are straight segments, so a crossing is a plain segment intersection.
    /// </summary>
    public void ScheduleRoute(Vehicle vehicle) {
        var mine = Route(vehicle);
        if (mine.Count < 2) return;

        foreach (var other in vehicles) {
            if (other == vehicle || !other.Spawned) continue;
            var theirs = Route(other);
            if (theirs.Count < 2) continue;

            if (!FirstCrossing(mine, vehicle.follower.PathIndex, theirs, other.follower.PathIndex,
                    out _, out _, out var point)) continue;

            var crossing = new Vector3(point.x, 0f, point.y);
            var myEta = Horizontal(vehicle.follower.DrawPosition, crossing) / vehicle.props.moveSpeed;
            var theirEta = Horizontal(other.follower.DrawPosition, crossing) / other.props.moveSpeed;

            if (myEta <= theirEta) {
                other.follower.AddHold(new VehiclePathFollower.Hold(vehicle, crossing));
            } else {
                vehicle.follower.AddHold(new VehiclePathFollower.Hold(other, crossing));
            }
        }
    }

    private static float Horizontal(Vector3 a, Vector3 b) {
        var dx = a.x - b.x;
        var dz = a.z - b.z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Current position plus the remaining waypoints, so the first segment is included too.</summary>
    private static List<IntVec3> Route(Vehicle vehicle) {
        var cells = new List<IntVec3> { vehicle.Position };
        cells.AddRange(vehicle.follower.Path);
        return cells;
    }

    private static bool FirstCrossing(IReadOnlyList<IntVec3> mine, int myFrom, IReadOnlyList<IntVec3> theirs,
        int theirFrom, out int mySeg, out int theirSeg, out Vector2 point) {
        mySeg = -1;
        theirSeg = -1;
        point = default;
        for (var i = myFrom; i < mine.Count - 1; i++) {
            for (var j = theirFrom; j < theirs.Count - 1; j++) {
                if (!SegmentsCross(mine[i], mine[i + 1], theirs[j], theirs[j + 1], out point)) continue;
                mySeg = i;
                theirSeg = j;
                return true;
            }
        }

        return false;
    }

    private static bool SegmentsCross(IntVec3 a0, IntVec3 a1, IntVec3 b0, IntVec3 b1, out Vector2 point) {
        point = default;
        var rx = (float)(a1.x - a0.x);
        var rz = (float)(a1.z - a0.z);
        var sx = (float)(b1.x - b0.x);
        var sz = (float)(b1.z - b0.z);
        var qx = (float)(b0.x - a0.x);
        var qz = (float)(b0.z - a0.z);
        var denom = rx * sz - rz * sx;

        if (Mathf.Abs(denom) < 1e-6f) {
            // Parallel: a conflict only when collinear, facing opposite ways (head-on), and overlapping.
            if (Mathf.Abs(qx * rz - qz * rx) > 1e-3f) return false;
            if (rx * sx + rz * sz >= 0f) return false;

            var rr = rx * rx + rz * rz;
            if (rr < 1e-6f) return false;
            var t0 = (qx * rx + qz * rz) / rr;
            var t1 = ((b1.x - a0.x) * rx + (b1.z - a0.z) * rz) / rr;
            var lo = Mathf.Min(t0, t1);
            var hi = Mathf.Max(t0, t1);
            if (lo > 1f || hi < 0f) return false;

            var mid = Mathf.Clamp01((lo + hi) * 0.5f);
            point = new Vector2(a0.x + rx * mid, a0.z + rz * mid);
            return true;
        }

        var t = (qx * sz - qz * sx) / denom;
        var u = (qx * rz - qz * rx) / denom;
        if (t < 0f || t > 1f || u < 0f || u > 1f) return false;

        point = new Vector2(a0.x + rx * t, a0.z + rz * t);
        return true;
    }

    /// <summary>
    /// Rasterizes other vehicles' current footprints into <paramref name="target"/>, never including
    /// the requester, so a route can treat them as obstacles.
    /// </summary>
    private void BuildOccupied(Vehicle exclude, NativeArray<byte> target, List<int> touched) {
        foreach (var idx in touched) {
            target[idx] = 0;
        }

        touched.Clear();

        foreach (var v in vehicles) {
            if (!Blocks(exclude, v)) continue;
            foreach (var c in v.OccupiedRect()) {
                if (!c.InBounds(map)) continue;
                var idx = map.cellIndices.CellToIndex(c);
                if (target[idx] != 0) continue;
                target[idx] = 1;
                touched.Add(idx);
            }
        }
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
        TerrainRevision += 1;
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
        BuildOccupied(vehicle, occupied, occupiedCells);
        var generation = asyncScratch.NextGeneration();
        var job = BuildJob(grid, vehicle.def.size.x, vehicle.def.size.z, vehicle.props.baseMoveCost, vehicle.Position,
            request.goal, asyncScratch, generation, occupied, occupiedCells.Count > 0);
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
        if (length > 0 && activeRequest.vehicle is { Spawned: true }) {
            ScheduleRoute(activeRequest.vehicle);
        }

        activeRequest = default;
    }

    public bool FindPath(Vehicle vehicle, IntVec3 start, IntVec3 goal, List<IntVec3> result) {
        result.Clear();
        if (!start.InBounds(map) || !goal.InBounds(map)) return false;

        var props = vehicle.props;
        var grid = EnsureGrid(vehicle.def, props);
        BuildOccupied(vehicle, syncOccupied, syncOccupiedCells);
        var generation = syncScratch.NextGeneration();
        var job = BuildJob(grid, vehicle.def.size.x, vehicle.def.size.z, props.baseMoveCost, start, goal, syncScratch,
            generation, syncOccupied, syncOccupiedCells.Count > 0);
        job.Schedule().Complete();

        var length = syncScratch.outLength[0];
        if (length <= 0) return false;

        for (var i = 0; i < length; i++) {
            result.Add(map.cellIndices.IndexToCell(syncScratch.outPath[i]));
        }

        return result.Count > 0;
    }

    private FindPathJob BuildJob(VehicleNavigationGrid grid, int bodyX, int bodyZ, int baseMoveCost, IntVec3 start,
        IntVec3 goal, PathScratch scratch, uint generation, NativeArray<byte> occupied, bool anyOccupied) {
        return new FindPathJob {
            blocked = grid.blocked,
            cost = costSnapshot,
            walkable = walkableSnapshot,
            occupied = occupied,
            anyOccupied = (byte)(anyOccupied ? 1 : 0),
            offsets = grid.offsets,
            bucketStart = grid.bucketStart,
            bucketCount = grid.bucketCount,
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
        occupied = new NativeArray<byte>(numCells, Allocator.Persistent);
        syncOccupied = new NativeArray<byte>(numCells, Allocator.Persistent);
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

    /// <summary>
    /// True if the body at <paramref name="cell"/> oriented <paramref name="rot"/> fits the static
    /// world: impassable terrain plus vehicles that have stopped (which act as walls).
    /// </summary>
    public bool CanFit(Vehicle vehicle, IntVec3 cell, Rot4 rot) {
        if (!cell.InBounds(map)) return false;

        if (grids.TryGetValue(vehicle.def, out var grid)) {
            var n = grid.buckets;
            var bucket = rot.AsInt * (n / 4) % n;
            if (grid.blocked[map.cellIndices.CellToIndex(cell) * n + bucket] != 0) return false;
        }

        var body = GenAdj.OccupiedRect(cell, rot, vehicle.def.size);
        foreach (var v in vehicles) {
            if (v == vehicle || !v.Spawned || v.follower.Moving) continue;
            if (body.Overlaps(v.OccupiedRect())) return false;
        }

        return true;
    }

    /// <summary>
    /// True if the body fits at <paramref name="cell"/> for every orientation bucket swept
    /// between the two headings. Used to decide whether an in-place pivot is safe; if it is
    /// not (e.g. a tight garage), the follower backs out instead of turning through the walls.
    /// Uses the already-baked grid and never triggers a rebuild.
    /// </summary>
    /// <summary>
    /// True if the body fits at <paramref name="cell"/> for every orientation bucket swept between
    /// the two headings, against impassable terrain and stopped vehicles (which act as walls). Used
    /// to decide whether an in-place pivot is safe; if it is not, the follower backs out instead of
    /// turning through the wall.
    /// </summary>
    public bool CanRotateInPlace(Vehicle vehicle, IntVec3 cell, float fromHeading, float toHeading) {
        if (!grids.TryGetValue(vehicle.def, out var grid)) {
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

            if (BodyHitsStopped(vehicle, cell, b, grid)) {
                return false;
            }

            if (b == to) {
                return true;
            }

            b = ((b + step) % n + n) % n;
        }

        return true;
    }

    /// <summary>Whether the body at <paramref name="cell"/> oriented <paramref name="bucket"/> overlaps a stopped vehicle.</summary>
    private bool BodyHitsStopped(Vehicle vehicle, IntVec3 cell, int bucket, VehicleNavigationGrid grid) {
        var start = grid.bucketStart[bucket];
        var count = grid.bucketCount[bucket];
        for (var i = 0; i < count; i++) {
            var o = grid.offsets[start + i];
            var c = cell + new IntVec3(o.x, 0, o.y);
            if (!c.InBounds(map)) continue;
            foreach (var v in vehicles) {
                if (v == vehicle || !v.Spawned || v.follower.Moving) continue;
                if (v.OccupiedRect().Contains(c)) return true;
            }
        }

        return false;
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
        vehicles.Clear();
        occupiedCells.Clear();
        syncOccupiedCells.Clear();
        claims.Clear();

        asyncScratch.Dispose();
        syncScratch.Dispose();

        if (!arraysReady) return;

        dirs.Dispose();
        costSnapshot.Dispose();
        walkableSnapshot.Dispose();
        occupied.Dispose();
        syncOccupied.Dispose();
        arraysReady = false;
    }
}

public struct PathRequest {
    public VehiclePathFollower follower;
    public Vehicle vehicle;
    public IntVec3 goal;
}

public struct ParkClaim {
    public IntVec3 cell;
    public Rot4 rot;
}