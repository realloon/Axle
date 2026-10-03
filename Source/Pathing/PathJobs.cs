using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Axle.Pathing;

/// <summary>
/// Bakes, for every (cell, orientation bucket), whether a vehicle body centered on that
/// cell and rotated to that bucket overlaps any non-walkable cell. Runs parallel across
/// all (cell, bucket) pairs.
/// </summary>
[BurstCompile]
public struct BuildBlockedGridJob : IJobParallelFor {
    [ReadOnly]
    public NativeArray<int> pathGrid;

    [ReadOnly]
    public NativeArray<int> fenceGrid;

    [ReadOnly]
    public NativeArray<int2> offsets;

    [ReadOnly]
    public NativeArray<int> bucketStart;

    [ReadOnly]
    public NativeArray<int> bucketCount;

    public int sizeX;
    public int sizeZ;
    public int buckets;

    [WriteOnly]
    public NativeArray<byte> blocked;

    public void Execute(int index) {
        var cell = index / buckets;
        var bucket = index - cell * buckets;
        var cx = cell % sizeX;
        var cz = cell / sizeX;

        var start = bucketStart[bucket];
        var count = bucketCount[bucket];

        byte value = 0;
        for (var i = 0; i < count; i++) {
            var o = offsets[start + i];
            var x = cx + o.x;
            var z = cz + o.y;
            if (x < 0 || x >= sizeX || z < 0 || z >= sizeZ) {
                value = 1;
                break;
            }

            var idx = x + z * sizeX;
            if (pathGrid[idx] < 10000 && fenceGrid[idx] < 10000) continue;

            value = 1;
            break;
        }

        blocked[index] = value;
    }
}

/// <summary>
/// Direction-aware A* over cells. Moving in direction <c>k</c> requires the vehicle body to
/// fit both at the current cell oriented toward <c>k</c> and at the destination cell oriented
/// toward <c>k</c>, so turn-in-place feasibility is validated implicitly at each cell.
///
/// All outputs are NativeContainers (a scheduled job runs on a copy, so plain fields do not
/// propagate back). The path is written into <see cref="outPath"/> and its length into
/// <see cref="outLength"/>.
/// </summary>
[BurstCompile]
public struct FindPathJob : IJob {
    [ReadOnly]
    public NativeArray<byte> blocked;

    [ReadOnly]
    public NativeArray<int> terrainCost;

    [ReadOnly]
    public NativeArray<int2> dirs;

    public int sizeX;
    public int sizeZ;
    public int buckets;

    public int startCell;
    public int goalMinX;
    public int goalMaxX;
    public int goalMinZ;
    public int goalMaxZ;

    public int baseMoveCost;

    public NativeArray<int> g;
    public NativeArray<int> cameFrom;
    public NativeArray<byte> closed;

    public NativeArray<long> heap;
    public int heapCapacity;

    public NativeArray<int> outPath;
    public NativeArray<int> outLength;

    public void Execute() {
        outLength[0] = 0;

        var heapCount = 0;
        g[startCell] = 0;
        cameFrom[startCell] = -1;
        if (!HeapPush(ref heapCount, Key(Heuristic(startCell), startCell))) return;

        var iterations = 0;
        var maxIterations = sizeX * sizeZ * 8;

        while (heapCount > 0) {
            if (iterations++ > maxIterations) break;

            var key = HeapPop(ref heapCount);
            var cell = (int)(key & 0xFFFFFFFFL);
            if (closed[cell] != 0) continue;

            closed[cell] = 1;

            var cx = cell % sizeX;
            var cz = cell / sizeX;

            if (cx >= goalMinX && cx <= goalMaxX && cz >= goalMinZ && cz <= goalMaxZ) {
                outLength[0] = Reconstruct(cell);
                return;
            }

            for (var k = 0; k < 8; k++) {
                if (blocked[cell * buckets + k] != 0) continue;

                var d = dirs[k];
                var nx = cx + d.x;
                var nz = cz + d.y;
                if (nx < 0 || nx >= sizeX || nz < 0 || nz >= sizeZ) continue;

                var ncell = nx + nz * sizeX;
                if (blocked[ncell * buckets + k] != 0) continue;

                var step = (k & 1) == 0 ? baseMoveCost : baseMoveCost * 1414 / 1000;
                var ncost = g[cell] + step + terrainCost[ncell];
                if (ncost >= g[ncell]) continue;

                g[ncell] = ncost;
                cameFrom[ncell] = cell;
                // Drop the relaxation if the heap is full; capacity is generous.
                HeapPush(ref heapCount, Key(ncost + Heuristic(ncell), ncell));
            }
        }
    }

    private static long Key(int f, int cell) => ((long)f << 32) | (uint)cell;

    private int Heuristic(int cell) {
        var cx = cell % sizeX;
        var cz = cell / sizeX;
        var gx = (goalMinX + goalMaxX) / 2;
        var gz = (goalMinZ + goalMaxZ) / 2;
        var dx = cx > gx ? cx - gx : gx - cx;
        var dz = cz > gz ? cz - gz : gz - cz;
        var mn = dx < dz ? dx : dz;
        var mx = dx > dz ? dx : dz;
        // Octile distance, scaled down so it stays admissible against terrain costs.
        return baseMoveCost * (mx + mn * 414 / 1000);
    }

    private bool HeapPush(ref int count, long key) {
        if (count >= heapCapacity) {
            return false;
        }

        heap[count] = key;
        var i = count++;
        while (i > 0) {
            var p = (i - 1) >> 1;
            if (heap[p] <= heap[i]) break;

            (heap[p], heap[i]) = (heap[i], heap[p]);
            i = p;
        }

        return true;
    }

    private long HeapPop(ref int count) {
        var top = heap[0];
        count--;
        heap[0] = heap[count];

        var i = 0;
        while (true) {
            var l = 2 * i + 1;
            var r = 2 * i + 2;
            var s = i;
            if (l < count && heap[l] < heap[s]) {
                s = l;
            }

            if (r < count && heap[r] < heap[s]) {
                s = r;
            }

            if (s == i) break;

            (heap[s], heap[i]) = (heap[i], heap[s]);
            i = s;
        }

        return top;
    }

    private int Reconstruct(int goalCell) {
        var n = 0;
        var cur = goalCell;
        var guard = 0;
        var cap = outPath.Length;
        while (cur != -1 && n < cap && guard++ <= sizeX * sizeZ) {
            outPath[n++] = cur;
            if (cur == startCell) break;

            cur = cameFrom[cur];
        }

        for (var i = 0; i < n / 2; i++) {
            var a = outPath[i];
            var b = outPath[n - 1 - i];
            outPath[i] = b;
            outPath[n - 1 - i] = a;
        }

        return n;
    }
}