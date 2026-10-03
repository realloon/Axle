using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Verse;

namespace Axle;

/// <summary>
/// Per-map pathing service. Owns the baked per-type navigation grids and the reusable A*
/// scratch buffers. Instantiated automatically for every map because it derives from
/// <see cref="MapComponent"/>.
/// </summary>
public sealed class VehiclePathingManager : MapComponent
{
    private const int MaxLookahead = 32;

    private readonly Dictionary<ThingDef, VehicleNavigationGrid> grids = new Dictionary<ThingDef, VehicleNavigationGrid>();
    private readonly List<IntVec3> rawPath = new List<IntVec3>();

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

    public VehiclePathingManager(Map map) : base(map)
    {
    }

    public override void FinalizeInit()
    {
        if (!subscribed && map.events != null)
        {
            map.events.PathCostRecalculate += OnPathCostRecalculate;
            subscribed = true;
        }
    }

    private void OnPathCostRecalculate(IntVec3 cell)
    {
        // Anything that changed walkability invalidates every baked navigation grid.
        gridsDirty = true;
    }

    public void Precache(ThingDef def, VehicleProperties props)
    {
        GetGrid(def, props);
    }

    public bool FindPath(ThingDef def, VehicleProperties props, IntVec3 start, IntVec3 goal, List<IntVec3> result)
    {
        result.Clear();
        if (props == null || !start.InBounds(map) || !goal.InBounds(map))
        {
            return false;
        }

        VehicleNavigationGrid grid = GetGrid(def, props);
        EnsureScratch();

        int startCell = map.cellIndices.CellToIndex(start);
        int goalCell = map.cellIndices.CellToIndex(goal);

        for (int i = 0; i < numCells; i++)
        {
            gScore[i] = int.MaxValue;
            cameFrom[i] = -1;
            closed[i] = 0;
        }
        outLength[0] = 0;

        var job = new FindPathJob
        {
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

        int length = outLength[0];
        if (length <= 0)
        {
            LogFailure(start, goal, startCell, grid);
            return false;
        }

        rawPath.Clear();
        for (int i = 0; i < length; i++)
        {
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
    private void SmoothPath(List<IntVec3> raw, IntVec2 size, List<IntVec3> result)
    {
        result.Clear();
        if (raw.Count == 0)
        {
            return;
        }

        result.Add(raw[0]);
        if (raw.Count == 1)
        {
            return;
        }

        int i = 0;
        while (i < raw.Count - 1)
        {
            int best = i + 1;
            int limit = Mathf.Min(raw.Count - 1, i + MaxLookahead);
            for (int j = i + 2; j <= limit; j++)
            {
                if (HasLineOfSight(size, raw[i].ToVector3Shifted(), raw[j].ToVector3Shifted()))
                {
                    best = j;
                }
            }
            result.Add(raw[best]);
            i = best;
        }
    }

    private bool HasLineOfSight(IntVec2 size, Vector3 a, Vector3 b)
    {
        float dx = b.x - a.x;
        float dz = b.z - a.z;
        float len = Mathf.Sqrt(dx * dx + dz * dz);
        if (len < 0.0001f)
        {
            return true;
        }

        float heading = Mathf.Atan2(dx, dz);
        float cos = Mathf.Cos(heading);
        float sin = Mathf.Sin(heading);

        float halfW = size.x / 2f;
        float halfH = size.z / 2f;
        int r = Mathf.CeilToInt(Mathf.Sqrt(halfW * halfW + halfH * halfH)) + 1;

        int steps = Mathf.Max(1, Mathf.CeilToInt(len / 0.5f));
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;
        NativeArray<int> pathGrid = map.pathing.Normal.pathGrid.Grid_Unsafe;
        NativeArray<int> fenceGrid = map.pathing.FenceBlocked.pathGrid.Grid_Unsafe;

        for (int k = 0; k <= steps; k++)
        {
            float t = k / (float)steps;
            float px = a.x + dx * t;
            float pz = a.z + dz * t;
            int baseX = Mathf.FloorToInt(px);
            int baseZ = Mathf.FloorToInt(pz);

            for (int ox = -r; ox <= r; ox++)
            {
                for (int oz = -r; oz <= r; oz++)
                {
                    int cx = baseX + ox;
                    int cz = baseZ + oz;
                    if (cx < 0 || cx >= sizeX || cz < 0 || cz >= sizeZ)
                    {
                        return false;
                    }

                    float rx = (cx + 0.5f) - px;
                    float rz = (cz + 0.5f) - pz;
                    float u = rx * cos - rz * sin;
                    float v = rx * sin + rz * cos;
                    if (Mathf.Abs(u) <= halfW && Mathf.Abs(v) <= halfH)
                    {
                        int idx = cz * sizeX + cx;
                        if (pathGrid[idx] >= 10000 || fenceGrid[idx] >= 10000)
                        {
                            return false;
                        }
                    }
                }
            }
        }
        return true;
    }

    private VehicleNavigationGrid GetGrid(ThingDef def, VehicleProperties props)
    {
        if (gridsDirty)
        {
            foreach (VehicleNavigationGrid existing in grids.Values)
            {
                existing.Rebuild(map);
            }
            gridsDirty = false;
        }

        if (!grids.TryGetValue(def, out VehicleNavigationGrid grid))
        {
            grid = new VehicleNavigationGrid(def, props?.orientationBuckets ?? 8);
            grid.Build(map);
            grids[def] = grid;
        }
        return grid;
    }

    /// <summary>
    /// True if the vehicle body fits at <paramref name="cell"/> when oriented to
    /// <paramref name="rot"/>. Used by the park designator preview and validation.
    /// </summary>
    public bool CanFit(ThingDef def, IntVec3 cell, Rot4 rot)
    {
        if (!grids.TryGetValue(def, out VehicleNavigationGrid grid))
        {
            return cell.InBounds(map);
        }
        if (!cell.InBounds(map))
        {
            return false;
        }

        int n = grid.buckets;
        int bucket = (rot.AsInt * (n / 4)) % n;
        return grid.blocked[map.cellIndices.CellToIndex(cell) * n + bucket] == 0;
    }

    /// <summary>
    /// True if the body fits at <paramref name="cell"/> for every orientation bucket swept
    /// between the two headings. Used to decide whether an in-place pivot is safe; if it is
    /// not (e.g. a tight garage), the follower backs out instead of turning through the walls.
    /// Uses the already-baked grid and never triggers a rebuild.
    /// </summary>
    public bool CanRotateInPlace(ThingDef def, IntVec3 cell, float fromHeading, float toHeading)
    {
        if (!grids.TryGetValue(def, out VehicleNavigationGrid grid))
        {
            return true;
        }
        if (!cell.InBounds(map))
        {
            return false;
        }

        int n = grid.buckets;
        int cellIndex = map.cellIndices.CellToIndex(cell);
        int from = HeadingToBucket(fromHeading, n);
        int to = HeadingToBucket(toHeading, n);
        int diff = ((to - from) % n + n) % n;
        int step = diff <= n / 2 ? 1 : -1;
        int b = from;
        for (int guard = 0; guard <= n; guard++)
        {
            if (grid.blocked[cellIndex * n + b] != 0)
            {
                return false;
            }
            if (b == to)
            {
                return true;
            }
            b = ((b + step) % n + n) % n;
        }
        return true;
    }

    private static int HeadingToBucket(float heading, int buckets)
    {
        int b = Mathf.RoundToInt(heading / (360f / buckets));
        return ((b % buckets) + buckets) % buckets;
    }

    private void LogFailure(IntVec3 start, IntVec3 goal, int startCell, VehicleNavigationGrid grid)
    {
        string startBuckets = string.Empty;
        for (int k = 0; k < grid.buckets; k++)
        {
            startBuckets += grid.blocked[startCell * grid.buckets + k];
        }

        Log.Message($"[Axle] No path {start} -> {goal}. startBucketBlocked={startBuckets} " +
                    $"goalWalkable={map.pathing.Normal.pathGrid.Walkable(goal)} " +
                    $"startWalkable={map.pathing.Normal.pathGrid.Walkable(start)}");
    }

    private void EnsureScratch()
    {
        if (scratchReady)
        {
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

    public override void MapRemoved()
    {
        if (subscribed)
        {
            map.events.PathCostRecalculate -= OnPathCostRecalculate;
            subscribed = false;
        }

        foreach (KeyValuePair<ThingDef, VehicleNavigationGrid> kv in grids)
        {
            kv.Value.Dispose();
        }
        grids.Clear();

        if (scratchReady)
        {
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
}
