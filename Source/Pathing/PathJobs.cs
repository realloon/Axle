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
/// Snapshots the live path grids into stable per-map arrays so scheduled jobs never race the
/// game mutating its grids on the main thread. <c>cost</c> feeds A* move cost, <c>walkable</c>
/// feeds the string-pulling line-of-sight test.
/// </summary>
[BurstCompile]
public struct SnapshotJob : IJobParallelFor {
    [ReadOnly]
    public NativeArray<int> pathGrid;

    [ReadOnly]
    public NativeArray<int> fenceGrid;

    [WriteOnly]
    public NativeArray<int> cost;

    [WriteOnly]
    public NativeArray<byte> walkable;

    public void Execute(int index) {
        var c = pathGrid[index];
        cost[index] = c;
        walkable[index] = (byte)(c < 10000 && fenceGrid[index] < 10000 ? 1 : 0);
    }
}

/// <summary>
/// Direction-aware A* over cells, followed by oriented-body string-pulling, both in one job so
/// the whole path is computed off the main thread. Moving in direction <c>k</c> requires the
/// body to fit at the current cell oriented toward <c>k</c> and at the destination cell oriented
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
    public NativeArray<int> cost;

    [ReadOnly]
    public NativeArray<byte> walkable;

    [ReadOnly]
    public NativeArray<byte> occupied;

    public byte anyOccupied;

    [ReadOnly]
    public NativeArray<int2> offsets;

    [ReadOnly]
    public NativeArray<int> bucketStart;

    [ReadOnly]
    public NativeArray<int> bucketCount;

    [ReadOnly]
    public NativeArray<int2> dirs;

    public int sizeX;
    public int sizeZ;
    public int buckets;
    public int bodyX;
    public int bodyZ;

    public int startCell;
    public int goalMinX;
    public int goalMaxX;
    public int goalMinZ;
    public int goalMaxZ;

    public int baseMoveCost;
    public uint generation;

    public NativeArray<uint> visitStamp;
    public NativeArray<uint> closedStamp;
    public NativeArray<int> gScore;
    public NativeArray<int> cameFrom;
    public NativeArray<long> heap;
    public int heapCapacity;
    public NativeArray<int> rawPath;
    public NativeArray<int> outPath;
    public NativeArray<int> outLength;

    private const int MaxLookahead = 32;

    public void Execute() {
        outLength[0] = 0;

        // The vehicle is already on startCell; clipping can leave the body fitting nowhere there,
        // so allow it to step out to a valid neighbor rather than being permanently stuck.
        var startWedged = true;
        for (var k = 0; k < 8; k++) {
            if (blocked[startCell * buckets + k] != 0) continue;

            startWedged = false;
            break;
        }

        var heapCount = 0;
        visitStamp[startCell] = generation;
        gScore[startCell] = 0;
        cameFrom[startCell] = -1;
        Push(ref heapCount, Key(Heuristic(startCell), startCell));

        var rawLength = 0;
        var iterations = 0;
        var maxIterations = sizeX * sizeZ * 8;

        while (heapCount > 0 && iterations++ <= maxIterations) {
            var key = Pop(ref heapCount);
            var cell = (int)(key & 0xFFFFFFFFL);
            if (closedStamp[cell] == generation) continue;
            closedStamp[cell] = generation;

            var cx = cell % sizeX;
            var cz = cell / sizeX;
            if (cx >= goalMinX && cx <= goalMaxX && cz >= goalMinZ && cz <= goalMaxZ) {
                rawLength = Reconstruct(cell);
                break;
            }

            for (var k = 0; k < 8; k++) {
                if (blocked[cell * buckets + k] != 0 && !(cell == startCell && startWedged)) continue;
                if (BodyHitsOccupied(cx, cz, k)) continue;

                var d = dirs[k];
                var nx = cx + d.x;
                var nz = cz + d.y;
                if (nx < 0 || nx >= sizeX || nz < 0 || nz >= sizeZ) continue;

                var ncell = nx + nz * sizeX;
                if (blocked[ncell * buckets + k] != 0) continue;
                if (BodyHitsOccupied(nx, nz, k)) continue;

                if (visitStamp[ncell] != generation) {
                    visitStamp[ncell] = generation;
                    gScore[ncell] = int.MaxValue;
                    cameFrom[ncell] = -1;
                }

                var step = (k & 1) == 0 ? baseMoveCost : baseMoveCost * 1414 / 1000;
                var ncost = gScore[cell] + step + cost[ncell];
                if (ncost >= gScore[ncell]) continue;

                gScore[ncell] = ncost;
                cameFrom[ncell] = cell;
                Push(ref heapCount, Key(ncost + Heuristic(ncell), ncell));
            }
        }

        if (rawLength == 0) return;
        Smooth(rawLength);
    }

    private static long Key(int f, int cell) {
        return ((long)f << 32) | (uint)cell;
    }

    private int Heuristic(int cell) {
        var cx = cell % sizeX;
        var cz = cell / sizeX;
        var gx = (goalMinX + goalMaxX) / 2;
        var gz = (goalMinZ + goalMaxZ) / 2;
        var dx = cx > gx ? cx - gx : gx - cx;
        var dz = cz > gz ? cz - gz : gz - cz;
        var mn = dx < dz ? dx : dz;
        var mx = dx > dz ? dx : dz;
        // Octile distance using the same integer step costs as the search, so it stays consistent
        // (a separately floored diagonal term can exceed a diagonal step and cycle cameFrom).
        var diagonal = baseMoveCost * 1414 / 1000;
        return baseMoveCost * (mx - mn) + diagonal * mn;
    }

    private bool BodyHitsOccupied(int cx, int cz, int k) {
        if (anyOccupied == 0) return false;

        var start = bucketStart[k];
        var count = bucketCount[k];
        for (var i = 0; i < count; i++) {
            var o = offsets[start + i];
            var x = cx + o.x;
            var z = cz + o.y;
            if (x < 0 || x >= sizeX || z < 0 || z >= sizeZ) continue;
            if (occupied[x + z * sizeX] != 0) return true;
        }

        return false;
    }

    private void Push(ref int count, long key) {
        if (count >= heapCapacity) return;

        var i = count;
        heap[i] = key;
        count += 1;
        while (i > 0) {
            var p = (i - 1) >> 1;
            if (heap[p] <= heap[i]) break;
            (heap[p], heap[i]) = (heap[i], heap[p]);
            i = p;
        }
    }

    private long Pop(ref int count) {
        var top = heap[0];
        count--;
        heap[0] = heap[count];

        var i = 0;
        while (true) {
            var l = 2 * i + 1;
            var r = 2 * i + 2;
            var s = i;
            if (l < count && heap[l] < heap[s]) s = l;
            if (r < count && heap[r] < heap[s]) s = r;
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
        while (cur != -1 && n < rawPath.Length && guard++ <= sizeX * sizeZ) {
            rawPath[n++] = cur;
            if (cur == startCell) break;
            cur = cameFrom[cur];
        }

        for (var i = 0; i < n / 2; i++) {
            (rawPath[i], rawPath[n - 1 - i]) = (rawPath[n - 1 - i], rawPath[i]);
        }

        return n;
    }

    private void Smooth(int rawLength) {
        if (rawLength <= 1) {
            for (var i = 0; i < rawLength; i++) {
                outPath[i] = rawPath[i];
            }

            outLength[0] = rawLength;
            return;
        }

        var write = 0;
        outPath[write++] = rawPath[0];
        var at = 0;
        while (at < rawLength - 1) {
            var best = at + 1;
            var limit = math.min(rawLength - 1, at + MaxLookahead);
            for (var j = at + 2; j <= limit; j++) {
                if (LineOfSight(rawPath[at], rawPath[j])) best = j;
            }

            outPath[write++] = rawPath[best];
            at = best;
        }

        outLength[0] = write;
    }

    private bool LineOfSight(int a, int b) {
        var aCellX = a % sizeX;
        var aCellZ = a / sizeX;
        var bCellX = b % sizeX;
        var bCellZ = b / sizeX;
        var ax = aCellX + 0.5f;
        var az = aCellZ + 0.5f;
        var bx = bCellX + 0.5f;
        var bz = bCellZ + 0.5f;
        var dx = bx - ax;
        var dz = bz - az;
        var len = math.sqrt(dx * dx + dz * dz);
        if (len < 0.0001f) return true;

        var heading = math.atan2(dx, dz);
        var cos = math.cos(heading);
        var sin = math.sin(heading);

        var halfW = bodyX / 2f;
        var halfH = bodyZ / 2f;
        var r = (int)math.ceil(math.sqrt(halfW * halfW + halfH * halfH)) + 1;
        var steps = math.max(1, (int)math.ceil(len / 0.5f));

        for (var k = 0; k <= steps; k++) {
            var t = k / (float)steps;
            var px = ax + dx * t;
            var pz = az + dz * t;
            var baseX = (int)math.floor(px);
            var baseZ = (int)math.floor(pz);

            for (var ox = -r; ox <= r; ox++) {
                for (var oz = -r; oz <= r; oz++) {
                    var cx = baseX + ox;
                    var cz = baseZ + oz;
                    if (cx < 0 || cx >= sizeX || cz < 0 || cz >= sizeZ) return false;

                    var rx = cx + 0.5f - px;
                    var rz = cz + 0.5f - pz;
                    var u = rx * cos - rz * sin;
                    var v = rx * sin + rz * cos;
                    if (!(math.abs(u) <= halfW) || !(math.abs(v) <= halfH)) continue;

                    if (walkable[cz * sizeX + cx] == 0 || occupied[cz * sizeX + cx] != 0) return false;
                }
            }
        }

        return true;
    }
}

/// <summary>
/// Reusable A* working set. Generation stamps stand in for clearing: a cell belongs to the
/// current search only when its stamp equals <see cref="NextGeneration"/>'s value, so a request
/// costs nothing proportional to map size.
/// </summary>
public sealed class PathScratch : IDisposable {
    public readonly int heapCapacity;
    public NativeArray<uint> visitStamp;
    public NativeArray<uint> closedStamp;
    public NativeArray<int> gScore;
    public NativeArray<int> cameFrom;
    public NativeArray<long> heap;
    public NativeArray<int> rawPath;
    public NativeArray<int> outPath;
    public NativeArray<int> outLength;

    private uint generation;

    public PathScratch(int numCells) {
        visitStamp = new NativeArray<uint>(numCells, Allocator.Persistent);
        closedStamp = new NativeArray<uint>(numCells, Allocator.Persistent);
        gScore = new NativeArray<int>(numCells, Allocator.Persistent);
        cameFrom = new NativeArray<int>(numCells, Allocator.Persistent);
        heapCapacity = numCells * 2 + 64;
        heap = new NativeArray<long>(heapCapacity, Allocator.Persistent);
        rawPath = new NativeArray<int>(numCells, Allocator.Persistent);
        outPath = new NativeArray<int>(numCells, Allocator.Persistent);
        outLength = new NativeArray<int>(1, Allocator.Persistent);
    }

    public uint NextGeneration() {
        generation++;
        if (generation == 0) generation = 1;
        return generation;
    }

    public void Dispose() {
        visitStamp.Dispose();
        closedStamp.Dispose();
        gScore.Dispose();
        cameFrom.Dispose();
        heap.Dispose();
        rawPath.Dispose();
        outPath.Dispose();
        outLength.Dispose();
    }
}