using JetBrains.Annotations;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Verse;

namespace Axle.Pathing;

/// <summary>
/// Per-map pathing service. Owns the baked per-type navigation grids and the reusable A*
/// scratch buffers. Instantiated automatically for every map because it derives from
/// <see cref="MapComponent"/>.
/// </summary>
[UsedImplicitly]
public sealed class VehiclePathingManager(Map map) : MapComponent(map) {
    private const int MaxLookahead = 32;

    private readonly Dictionary<ThingDef, VehicleNavigationGrid> grids = new();

    private readonly List<IntVec3> rawPath = [];

    private NativeArray<int2> dirs;
    private NativeArray<int> gScore;
    private NativeArray<int> cameFrom;
    private NativeArray<byte> closed;
    private NativeArray<long> heap;
    private NativeArray<int> outPath;
    private NativeArray<int> outLength;
    private int heapCapacity;
    private bool scratchReady;
    private bool gridsDirty;
    private bool subscribed;
    private int numCells;

    public override void FinalizeInit() {
        if (subscribed || map.events == null) return;

        map.events.PathCostRecalculate += OnPathCostRecalculate;
        subscribed = true;
    }

    private void OnPathCostRecalculate(IntVec3 cell) {
        gridsDirty = true;
    }

    public void Precache(ThingDef def, VehicleProperties props) {
        GetGrid(def, props);
    }

    public bool FindPath(ThingDef def, VehicleProperties props, IntVec3 start, IntVec3 goal, List<IntVec3> result) {
        result.Clear();
        if (!start.InBounds(map) || !goal.InBounds(map)) {
            return false;
        }

        var grid = GetGrid(def, props);
        EnsureScratch();

        var startCell = map.cellIndices.CellToIndex(start);

        for (var i = 0; i < numCells; i++) {
            gScore[i] = int.MaxValue;
            cameFrom[i] = -1;
            closed[i] = 0;
        }

        outLength[0] = 0;

        var job = new FindPathJob {
            blocked = grid.blocked,
            terrainCost = map.pathing.Normal.pathGrid.Grid_Unsafe,
            dirs = dirs,
            sizeX = map.Size.x,
            sizeZ = map.Size.z,
            buckets = grid.buckets,
            startCell = startCell,
            goalMinX = goal.x,
            goalMaxX = goal.x,
            goalMinZ = goal.z,
            goalMaxZ = goal.z,
            baseMoveCost = props.baseMoveCost,
            g = gScore,
            cameFrom = cameFrom,
            closed = closed,
            heap = heap,
            heapCapacity = heapCapacity,
            outPath = outPath,
            outLength = outLength,
        };

        job.Schedule().Complete();

        var length = outLength[0];
        if (length <= 0) {
            LogFailure(start, goal, startCell, grid);
            return false;
        }

        rawPath.Clear();
        for (var i = 0; i < length; i++) {
            rawPath.Add(map.cellIndices.IndexToCell(outPath[i]));
        }

        SmoothPath(rawPath, def.size, result);
        return result.Count > 0;
    }

    /// <summary>
    /// Greedy string-pulling. Replaces the 8-way staircase with a few straight segments at
    /// arbitrary angles, using an oriented-body line-of-sight test so the shortened path is
    /// still collision-valid for the heading it will be driven at.
    /// </summary>
    private void SmoothPath(List<IntVec3> raw, IntVec2 size, List<IntVec3> result) {
        result.Clear();
        if (raw.Count == 0) return;

        result.Add(raw[0]);
        if (raw.Count == 1) return;

        var i = 0;
        while (i < raw.Count - 1) {
            var best = i + 1;
            var limit = Mathf.Min(raw.Count - 1, i + MaxLookahead);
            for (var j = i + 2; j <= limit; j++) {
                if (HasLineOfSight(size, raw[i].ToVector3Shifted(), raw[j].ToVector3Shifted())) {
                    best = j;
                }
            }

            result.Add(raw[best]);
            i = best;
        }
    }

    private bool HasLineOfSight(IntVec2 size, Vector3 a, Vector3 b) {
        var dx = b.x - a.x;
        var dz = b.z - a.z;
        var len = Mathf.Sqrt(dx * dx + dz * dz);
        if (len < 0.0001f) {
            return true;
        }

        var heading = Mathf.Atan2(dx, dz);
        var cos = Mathf.Cos(heading);
        var sin = Mathf.Sin(heading);

        var halfW = size.x / 2f;
        var halfH = size.z / 2f;
        var r = Mathf.CeilToInt(Mathf.Sqrt(halfW * halfW + halfH * halfH)) + 1;

        var steps = Mathf.Max(1, Mathf.CeilToInt(len / 0.5f));
        var sizeX = map.Size.x;
        var sizeZ = map.Size.z;
        var pathGrid = map.pathing.Normal.pathGrid.Grid_Unsafe;
        var fenceGrid = map.pathing.FenceBlocked.pathGrid.Grid_Unsafe;

        for (var k = 0; k <= steps; k++) {
            var t = k / (float)steps;
            var px = a.x + dx * t;
            var pz = a.z + dz * t;
            var baseX = Mathf.FloorToInt(px);
            var baseZ = Mathf.FloorToInt(pz);

            for (var ox = -r; ox <= r; ox++) {
                for (var oz = -r; oz <= r; oz++) {
                    var cx = baseX + ox;
                    var cz = baseZ + oz;
                    if (cx < 0 || cx >= sizeX || cz < 0 || cz >= sizeZ) {
                        return false;
                    }

                    var rx = cx + 0.5f - px;
                    var rz = cz + 0.5f - pz;
                    var u = rx * cos - rz * sin;
                    var v = rx * sin + rz * cos;
                    if (!(Mathf.Abs(u) <= halfW) || !(Mathf.Abs(v) <= halfH)) continue;

                    var idx = cz * sizeX + cx;
                    if (pathGrid[idx] >= 10000 || fenceGrid[idx] >= 10000) {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private VehicleNavigationGrid GetGrid(ThingDef def, VehicleProperties props) {
        if (gridsDirty) {
            foreach (var existing in grids.Values) {
                existing.Rebuild(map);
            }

            gridsDirty = false;
        }

        if (grids.TryGetValue(def, out var grid)) {
            return grid;
        }

        grid = new VehicleNavigationGrid(def, props.orientationBuckets);
        grid.Build(map);
        grids[def] = grid;

        return grid;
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

    private void LogFailure(IntVec3 start, IntVec3 goal, int startCell, VehicleNavigationGrid grid) {
        var startBuckets = string.Empty;
        for (var k = 0; k < grid.buckets; k++) {
            startBuckets += grid.blocked[startCell * grid.buckets + k];
        }

        Log.Message($"[Axle] No path {start} -> {goal}. startBucketBlocked={startBuckets} " +
                    $"goalWalkable={map.pathing.Normal.pathGrid.Walkable(goal)} " +
                    $"startWalkable={map.pathing.Normal.pathGrid.Walkable(start)}");
    }

    private void EnsureScratch() {
        if (scratchReady) {
            return;
        }

        numCells = map.cellIndices.NumGridCells;

        dirs = new NativeArray<int2>(8, Allocator.Persistent);
        dirs[0] = new int2(0, 1);
        dirs[1] = new int2(1, 1);
        dirs[2] = new int2(1, 0);
        dirs[3] = new int2(1, -1);
        dirs[4] = new int2(0, -1);
        dirs[5] = new int2(-1, -1);
        dirs[6] = new int2(-1, 0);
        dirs[7] = new int2(-1, 1);

        gScore = new NativeArray<int>(numCells, Allocator.Persistent);
        cameFrom = new NativeArray<int>(numCells, Allocator.Persistent);
        closed = new NativeArray<byte>(numCells, Allocator.Persistent);

        heapCapacity = numCells * 2 + 64;
        heap = new NativeArray<long>(heapCapacity, Allocator.Persistent);
        outPath = new NativeArray<int>(numCells, Allocator.Persistent);
        outLength = new NativeArray<int>(1, Allocator.Persistent);
        scratchReady = true;
    }

    public override void MapRemoved() {
        if (subscribed) {
            map.events.PathCostRecalculate -= OnPathCostRecalculate;
            subscribed = false;
        }

        foreach (var kv in grids) {
            kv.Value.Dispose();
        }

        grids.Clear();

        if (!scratchReady) return;

        dirs.Dispose();
        gScore.Dispose();
        cameFrom.Dispose();
        closed.Dispose();
        heap.Dispose();
        outPath.Dispose();
        outLength.Dispose();
        scratchReady = false;
    }
}