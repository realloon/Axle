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
    private readonly List<byte> deliveredActions = new();

    private const int SearchBuckets = 8;

    private NativeArray<int2> dirs;
    private NativeArray<int> costSnapshot;
    private bool arraysReady;

    private readonly int numCells = map.cellIndices.NumGridCells;
    private readonly PathScratch asyncScratch = new(map.cellIndices.NumGridCells, SearchBuckets);
    private JobHandle activeHandle;
    private PathRequest activeRequest;
    private bool hasActive;

    private readonly List<IntVec3> dirtyCells = new();
    private readonly HashSet<IntVec3> dirtyCellSet = new();
    private const int FullRebuildThreshold = 1024;
    private bool subscribed;

    private readonly List<Vehicle> vehicles = new();
    private readonly List<int> occupiedCells = new();
    private readonly Dictionary<Vehicle, ParkClaim> claims = new();
    private readonly Dictionary<Vehicle, ParkedFootprint> parked = new();
    private NativeArray<byte> occupied;
    private NativeArray<byte> parkedCount;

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

        if (parked.TryGetValue(vehicle, out var footprint)) {
            Unmark(footprint);
            parked.Remove(vehicle);
        }
    }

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
    /// Copies the parked layer into <paramref name="target"/> for a path job, never including the
    /// requester, so a route can treat stopped vehicles as obstacles.
    /// </summary>
    private void BuildOccupied(Vehicle exclude, NativeArray<byte> target, List<int> touched) {
        foreach (var idx in touched) {
            target[idx] = 0;
        }

        touched.Clear();

        foreach (var kv in parked) {
            if (kv.Key == exclude) continue;

            var footprint = kv.Value;
            foreach (var offset in footprint.cells) {
                var c = footprint.cell + offset;
                if (!c.InBounds(map)) continue;
                var idx = map.cellIndices.CellToIndex(c);
                if (target[idx] != 0) continue;
                target[idx] = 1;
                touched.Add(idx);
            }
        }
    }

    public void RequestPath(VehiclePathFollower follower, Vehicle vehicle, IntVec3 goal, int goalHeading = -1) {
        pending.Enqueue(new PathRequest {
            follower = follower,
            vehicle = vehicle,
            goal = goal,
            goalHeading = goalHeading,
        });
    }

    public override void MapComponentTick() {
        SyncParked();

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
        foreach (var cell in dirtyCells) {
            var idx = map.cellIndices.CellToIndex(cell);
            costSnapshot[idx] = pathGrid[idx];
        }
    }

    private void StartNext() {
        var request = pending.Dequeue();
        var vehicle = request.vehicle;
        if (vehicle == null || !vehicle.Spawned || vehicle.Map != map) return;

        var grid = EnsureGrid(vehicle.def, vehicle.props);
        BuildOccupied(vehicle, occupied, occupiedCells);
        var generation = asyncScratch.NextGeneration();
        var startHeading = HeadingToBucket(request.follower.Heading, grid.buckets);
        var job = BuildPlanJob(grid, vehicle.props.baseMoveCost, vehicle.Position, startHeading, request.goal,
            request.goalHeading, asyncScratch, generation, occupied, occupiedCells.Count > 0);
        activeHandle = job.Schedule();
        activeRequest = request;
        hasActive = true;
    }

    private void DeliverActive() {
        var length = asyncScratch.outLength[0];
        deliveredPath.Clear();
        deliveredActions.Clear();
        for (var i = 0; i < length; i++) {
            deliveredPath.Add(map.cellIndices.IndexToCell(asyncScratch.outPath[i]));
            deliveredActions.Add(asyncScratch.outActions[i]);
        }

        activeRequest.follower.OnPlanFound(activeRequest.goal, deliveredActions, deliveredPath, length > 0);
        if (length > 0 && activeRequest.vehicle is { Spawned: true }) {
            ScheduleRoute(activeRequest.vehicle);
        }

        activeRequest = default;
    }

    private FindPlanJob BuildPlanJob(VehicleNavigationGrid grid, int baseMoveCost, IntVec3 start, int startHeading,
        IntVec3 goal, int goalHeading, PathScratch scratch, uint generation, NativeArray<byte> occupied,
        bool anyOccupied) {
        return new FindPlanJob {
            blocked = grid.blocked,
            driveBlocked = grid.driveBlocked,
            occupied = occupied,
            anyOccupied = (byte)(anyOccupied ? 1 : 0),
            offsets = grid.offsets,
            bucketStart = grid.bucketStart,
            bucketCount = grid.bucketCount,
            driveOffsets = grid.driveOffsets,
            driveStart = grid.driveStart,
            driveCount = grid.driveCount,
            dirs = dirs,
            cost = costSnapshot,
            sizeX = map.Size.x,
            sizeZ = map.Size.z,
            buckets = grid.buckets,
            moves = grid.moves,
            startState = map.cellIndices.CellToIndex(start) * grid.buckets + startHeading,
            goalCell = map.cellIndices.CellToIndex(goal),
            goalHeading = goalHeading,
            baseMoveCost = baseMoveCost,
            turnCost = baseMoveCost,
            reverseCost = baseMoveCost * 4,
            generation = generation,
            visitStamp = scratch.visitStamp,
            closedStamp = scratch.closedStamp,
            gScore = scratch.gScore,
            cameFrom = scratch.cameFrom,
            heap = scratch.heap,
            heapCapacity = scratch.heapCapacity,
            rawPath = scratch.rawPath,
            outPath = scratch.outPath,
            outActions = scratch.outActions,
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
        occupied = new NativeArray<byte>(numCells, Allocator.Persistent);
        parkedCount = new NativeArray<byte>(numCells, Allocator.Persistent);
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
            cost = costSnapshot,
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

        // Parked vehicles are walls: the requested footprint must not cover a parked cell.
        foreach (var c in GenAdj.OccupiedRect(cell, rot, vehicle.def.size)) {
            if (ParkedAt(vehicle, c)) return false;
        }

        return true;
    }

    /// <summary>
    /// True if the body can move one cell along its heading from <paramref name="cell"/> (forward or
    /// backward): the whole swept strip is clear of terrain and of parked vehicles.
    /// </summary>
    public bool CanDrive(Vehicle vehicle, IntVec3 cell, int bucket, bool forward) {
        if (!grids.TryGetValue(vehicle.def, out var grid)) return true;
        if (!cell.InBounds(map)) return false;

        var move = bucket * 2 + (forward ? 0 : 1);
        if (grid.driveBlocked[map.cellIndices.CellToIndex(cell) * grid.moves + move] != 0) return false;

        var start = grid.driveStart[move];
        var count = grid.driveCount[move];
        for (var i = 0; i < count; i++) {
            var o = grid.driveOffsets[start + i];
            if (ParkedAt(vehicle, cell + new IntVec3(o.x, 0, o.y))) return false;
        }

        return true;
    }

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

            if (BodyHitsParked(vehicle, cell, b, grid)) {
                return false;
            }

            if (b == to) {
                return true;
            }

            b = ((b + step) % n + n) % n;
        }

        return true;
    }

    /// <summary>Whether the body at <paramref name="cell"/> oriented <paramref name="bucket"/> overlaps a parked vehicle.</summary>
    private bool BodyHitsParked(Vehicle vehicle, IntVec3 cell, int bucket, VehicleNavigationGrid grid) {
        var start = grid.bucketStart[bucket];
        var count = grid.bucketCount[bucket];
        for (var i = 0; i < count; i++) {
            var o = grid.offsets[start + i];
            if (ParkedAt(vehicle, cell + new IntVec3(o.x, 0, o.y))) return true;
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="cell"/> is covered by a parked vehicle other than <paramref name="exclude"/>.
    /// Parked vehicles never overlap each other, so skipping the requester's own footprint is safe.
    /// </summary>
    private bool ParkedAt(Vehicle exclude, IntVec3 cell) {
        if (!cell.InBounds(map)) return false;
        if (parkedCount[map.cellIndices.CellToIndex(cell)] == 0) return false;

        return exclude == null || !parked.TryGetValue(exclude, out var own) || !Owns(own, cell);
    }

    private static bool Owns(ParkedFootprint footprint, IntVec3 cell) {
        foreach (var offset in footprint.cells) {
            if (footprint.cell + offset == cell) return true;
        }

        return false;
    }

    /// <summary>
    /// Rebuilds the parked layer from which vehicles have actually stopped: a parked vehicle is a
    /// wall, so its footprint (at its real heading) is rasterized into <see cref="parkedCount"/>.
    /// A moving vehicle (including one on Hold) is not in the layer.
    /// </summary>
    private void SyncParked() {
        for (var i = 0; i < vehicles.Count; i++) {
            var v = vehicles[i];
            var isParked = v is { Spawned: true } && !v.follower.Moving;
            parked.TryGetValue(v, out var footprint);

            if (!isParked) {
                if (footprint != null) {
                    Unmark(footprint);
                    parked.Remove(v);
                }

                continue;
            }

            if (footprint != null && footprint.cell == v.Position && footprint.heading == v.follower.Heading) {
                continue;
            }

            if (footprint == null) {
                footprint = new ParkedFootprint();
                parked[v] = footprint;
            } else {
                Unmark(footprint);
            }

            footprint.cell = v.Position;
            footprint.heading = v.follower.Heading;
            Mark(footprint, v.def.size);
        }
    }

    private void Mark(ParkedFootprint footprint, IntVec2 size) {
        footprint.cells.Clear();
        OrientedFootprint(size, footprint.heading, footprint.cells);
        foreach (var offset in footprint.cells) {
            var c = footprint.cell + offset;
            if (!c.InBounds(map)) continue;
            var idx = map.cellIndices.CellToIndex(c);
            parkedCount[idx] = (byte)(parkedCount[idx] + 1);
        }
    }

    private void Unmark(ParkedFootprint footprint) {
        foreach (var offset in footprint.cells) {
            var c = footprint.cell + offset;
            if (!c.InBounds(map)) continue;
            var idx = map.cellIndices.CellToIndex(c);
            parkedCount[idx] = (byte)(parkedCount[idx] - 1);
        }
    }

    /// <summary>
    /// Fills the cell offsets a body of <paramref name="size"/> covers when centered on a cell at
    /// <paramref name="heading"/> (a cell counts when its center falls inside the body).
    /// </summary>
    private static void OrientedFootprint(IntVec2 size, float heading, List<IntVec3> into) {
        var halfW = size.x / 2f;
        var halfH = size.z / 2f;
        var r = Mathf.CeilToInt(Mathf.Sqrt(halfW * halfW + halfH * halfH)) + 1;
        var a = heading * Mathf.Deg2Rad;
        var c = Mathf.Cos(a);
        var s = Mathf.Sin(a);

        for (var dx = -r; dx <= r; dx++) {
            for (var dz = -r; dz <= r; dz++) {
                var u = dx * c - dz * s;
                var v = dx * s + dz * c;
                if (Mathf.Abs(u) <= halfW && Mathf.Abs(v) <= halfH) {
                    into.Add(new IntVec3(dx, 0, dz));
                }
            }
        }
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
        claims.Clear();
        parked.Clear();

        asyncScratch.Dispose();

        if (!arraysReady) return;

        dirs.Dispose();
        costSnapshot.Dispose();
        occupied.Dispose();
        parkedCount.Dispose();
        arraysReady = false;
    }
}

public struct PathRequest {
    public VehiclePathFollower follower;
    public Vehicle vehicle;
    public IntVec3 goal;
    public int goalHeading;
}

public struct ParkClaim {
    public IntVec3 cell;
    public Rot4 rot;
}

/// <summary>Cells a parked vehicle covered, so the parked layer can be updated when it moves off.</summary>
public sealed class ParkedFootprint {
    public IntVec3 cell;
    public float heading;
    public readonly List<IntVec3> cells = new();
}