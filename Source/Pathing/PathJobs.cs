using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Axle.Pathing;

/// <summary>
/// Bakes, for every (cell, bucket), whether a vehicle body centered on that cell and rotated to
/// that bucket overlaps any non-walkable cell. Runs parallel across all (cell, bucket) pairs.
/// Reused as-is for the driving sweep table, where "bucket" is a move (heading x gear).
/// </summary>
[BurstCompile]
public struct BuildBlockedGridJob : IJobParallelFor {
    [ReadOnly]
    public NativeArray<int> pathGrid;

    [ReadOnly]
    public NativeArray<int> fenceGrid;

    [ReadOnly]
    public NativeArray<byte> parked;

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
            // A stopped vehicle is a wall through the parked layer, not terrain: its cells must stay
            // passable in the bake, or the vehicle would block itself from driving out.
            if (parked[idx] != 0) continue;
            if (pathGrid[idx] < 10000 && fenceGrid[idx] < 10000) continue;

            value = 1;
            break;
        }

        blocked[index] = value;
    }
}

/// <summary>
/// Snapshots the live path grid into a stable per-map array so scheduled jobs never race the game
/// mutating its grids on the main thread.
/// </summary>
[BurstCompile]
public struct SnapshotJob : IJobParallelFor {
    [ReadOnly]
    public NativeArray<int> pathGrid;

    [WriteOnly]
    public NativeArray<int> cost;

    public void Execute(int index) {
        cost[index] = pathGrid[index];
    }
}

/// <summary>
/// Motion-primitive A* over states <c>(cell, heading)</c>. Every edge is an action the vehicle can
/// really perform: turn one bucket left or right in place, or drive one cell forward or backward
/// along the current heading. Edges are validated with the baked swept tables and the parked
/// snapshot, so the emitted route is executable rather than merely geometrically clear.
/// </summary>
[BurstCompile]
public struct FindPlanJob : IJob {
    [ReadOnly]
    public NativeArray<byte> blocked;

    [ReadOnly]
    public NativeArray<byte> driveBlocked;

    [ReadOnly]
    public NativeArray<byte> occupied;

    [ReadOnly]
    public NativeArray<byte> parked;

    [ReadOnly]
    public NativeArray<int2> offsets;

    [ReadOnly]
    public NativeArray<int> bucketStart;

    [ReadOnly]
    public NativeArray<int> bucketCount;

    [ReadOnly]
    public NativeArray<int2> driveOffsets;

    [ReadOnly]
    public NativeArray<int> driveStart;

    [ReadOnly]
    public NativeArray<int> driveCount;

    [ReadOnly]
    public NativeArray<int2> dirs;

    [ReadOnly]
    public NativeArray<int> cost;

    public byte anyOccupied;
    public int sizeX;
    public int sizeZ;
    public int buckets;
    public int moves;
    public int startState;
    public int goalCell;
    public int goalHeading;
    public int baseMoveCost;
    public int turnCost;
    public int reverseCost;
    public uint generation;

    public NativeArray<uint> visitStamp;
    public NativeArray<uint> closedStamp;
    public NativeArray<int> gScore;
    public NativeArray<int> cameFrom;
    public NativeArray<long> heap;
    public int heapCapacity;
    public NativeArray<int> rawPath;
    public NativeArray<int> outPath;
    public NativeArray<byte> outActions;
    public NativeArray<int> outLength;

    public void Execute() {
        outLength[0] = -1;
        if (startState / buckets >= sizeX * sizeZ) return;

        var heapCount = 0;
        visitStamp[startState] = generation;
        gScore[startState] = 0;
        cameFrom[startState] = -1;
        Push(ref heapCount, Key(Heuristic(startState / buckets), startState));

        var goalState = -1;
        var iterations = 0;
        var maxIterations = sizeX * sizeZ * buckets;

        while (heapCount > 0 && iterations++ <= maxIterations) {
            var key = Pop(ref heapCount);
            var state = (int)(key & 0xFFFFFFFFL);
            if (closedStamp[state] == generation) continue;
            closedStamp[state] = generation;

            var cell = state / buckets;
            var heading = state - cell * buckets;
            if (cell == goalCell && (goalHeading < 0 || heading == goalHeading)) {
                goalState = state;
                break;
            }

            Turn(ref heapCount, state, cell, heading, (heading + 1) % buckets);
            Turn(ref heapCount, state, cell, heading, (heading + buckets - 1) % buckets);
            Drive(ref heapCount, state, cell, heading, true);
            Drive(ref heapCount, state, cell, heading, false);
        }

        if (goalState < 0) return;
        Reconstruct(goalState);
    }

    private void Turn(ref int heapCount, int state, int cell, int from, int to) {
        // A pivot step sweeps both the starting and the ending orientation.
        if (!RestFree(cell, from) || !RestFree(cell, to)) return;

        Relax(ref heapCount, state, cell * buckets + to, gScore[state] + turnCost, cell);
    }

    private void Drive(ref int heapCount, int state, int cell, int heading, bool forward) {
        var move = heading * 2 + (forward ? 0 : 1);
        if (driveBlocked[cell * moves + move] != 0) return;
        if (DriveHitsParked(cell, move)) return;

        var d = dirs[heading];
        var stepX = forward ? d.x : -d.x;
        var stepZ = forward ? d.y : -d.y;
        var nx = cell % sizeX + stepX;
        var nz = cell / sizeX + stepZ;
        if (nx < 0 || nx >= sizeX || nz < 0 || nz >= sizeZ) return;

        var ncell = nx + nz * sizeX;
        var step = stepX != 0 && stepZ != 0 ? baseMoveCost * 1414 / 1000 : baseMoveCost;

        // Reversing is a fallback, not a preference: it costs extra so the planner only uses it when
        // there is no room to turn the nose, as in a tight parking spot.
        if (!forward) step += reverseCost;

        // A stopped vehicle's cells are 10000 in the perceived grid (its blocker is a wall), but for
        // the vehicle itself they are just the spot it is standing on. Charge no terrain cost there,
        // or the search would bolt sideways off its own footprint before going anywhere.
        var cellCost = parked[ncell] != 0 ? 0 : cost[ncell];
        Relax(ref heapCount, state, ncell * buckets + heading, gScore[state] + step + cellCost, ncell);
    }

    private void Relax(ref int heapCount, int from, int to, int g, int cell) {
        if (visitStamp[to] != generation) {
            visitStamp[to] = generation;
            gScore[to] = int.MaxValue;
            cameFrom[to] = -1;
        }

        // Never reopen a settled state; that is what keeps cameFrom acyclic.
        if (closedStamp[to] == generation) return;
        if (g >= gScore[to]) return;

        gScore[to] = g;
        cameFrom[to] = from;
        Push(ref heapCount, Key(g + Heuristic(cell), to));
    }

    /// <summary>Whether a resting body at <paramref name="cell"/> oriented <paramref name="bucket"/> is clear.</summary>
    private bool RestFree(int cell, int bucket) {
        if (blocked[cell * buckets + bucket] != 0) return false;
        if (anyOccupied == 0) return true;

        var start = bucketStart[bucket];
        var count = bucketCount[bucket];
        var cx = cell % sizeX;
        var cz = cell / sizeX;
        for (var i = 0; i < count; i++) {
            var o = offsets[start + i];
            var x = cx + o.x;
            var z = cz + o.y;
            if (x < 0 || x >= sizeX || z < 0 || z >= sizeZ) continue;
            if (occupied[x + z * sizeX] != 0) return false;
        }

        return true;
    }

    private bool DriveHitsParked(int cell, int move) {
        if (anyOccupied == 0) return false;

        var start = driveStart[move];
        var count = driveCount[move];
        var cx = cell % sizeX;
        var cz = cell / sizeX;
        for (var i = 0; i < count; i++) {
            var o = driveOffsets[start + i];
            var x = cx + o.x;
            var z = cz + o.y;
            if (x < 0 || x >= sizeX || z < 0 || z >= sizeZ) continue;
            if (occupied[x + z * sizeX] != 0) return true;
        }

        return false;
    }

    private static long Key(int f, int state) {
        return ((long)f << 32) | (uint)state;
    }

    private int Heuristic(int cell) {
        var cx = cell % sizeX;
        var cz = cell / sizeX;
        var gx = goalCell % sizeX;
        var gz = goalCell / sizeX;
        var dx = cx > gx ? cx - gx : gx - cx;
        var dz = cz > gz ? cz - gz : gz - cz;
        var mn = dx < dz ? dx : dz;
        var mx = dx > dz ? dx : dz;
        var diagonal = baseMoveCost * 1414 / 1000;
        return baseMoveCost * (mx - mn) + diagonal * mn;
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

    private void Reconstruct(int goalState) {
        var n = 0;
        var cur = goalState;
        var guard = 0;
        while (cur != -1 && n < rawPath.Length && guard++ <= rawPath.Length) {
            rawPath[n++] = cur;
            if (cur == startState) break;
            cur = cameFrom[cur];
        }

        // A valid chain must reach the start; otherwise the search's cameFrom was broken and the
        // route is garbage, so report no path instead of emitting a runaway plan.
        if (cur != startState) {
            outLength[0] = -1;
            return;
        }

        // A chain of length one means the start already satisfies the goal: the walk below emits
        // nothing, so outLength stays 0 — the caller reads that as "arrived" (an empty route), which
        // is distinct from a failed search (negative length).

        // Walk the states forward and emit the action that produced each one.
        var prev = rawPath[n - 1];
        var prevCell = prev / buckets;
        var prevHeading = prev - prevCell * buckets;
        var write = 0;
        for (var i = n - 2; i >= 0; i--) {
            var state = rawPath[i];
            var cell = state / buckets;
            var heading = state - cell * buckets;

            byte action;
            if (cell == prevCell) {
                action = (heading - prevHeading + buckets) % buckets == 1
                    ? VehicleAction.TurnLeft
                    : VehicleAction.TurnRight;
            } else {
                var d = dirs[heading];
                action = cell == prevCell + d.x + d.y * sizeX ? VehicleAction.Forward : VehicleAction.Backward;
            }

            outActions[write] = action;
            outPath[write] = cell;
            write += 1;
            prevCell = cell;
            prevHeading = heading;
        }

        outLength[0] = write;
    }
}

/// <summary>A single executable step in a route: the exact motion the follower performs.</summary>
public static class VehicleAction {
    public const byte TurnLeft = 0;
    public const byte TurnRight = 1;
    public const byte Forward = 2;
    public const byte Backward = 3;

    /// <summary>Rotate in place to an exact heading, then translate along it — an arbitrary-angle shortcut leg.</summary>
    public const byte RotateTo = 4;

    public const byte DriveTo = 5;
    public const byte ReverseTo = 6;
}

/// <summary>
/// Reusable A* working set, sized for <c>cells x buckets</c> states. Generation stamps stand in for
/// clearing: a state belongs to the current search only when its stamp equals <see cref="NextGeneration"/>'s
/// value, so a request costs nothing proportional to map size.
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
    public NativeArray<byte> outActions;
    public NativeArray<int> outLength;

    private uint generation;

    public PathScratch(int numCells, int buckets) {
        var states = numCells * buckets;
        visitStamp = new NativeArray<uint>(states, Allocator.Persistent);
        closedStamp = new NativeArray<uint>(states, Allocator.Persistent);
        gScore = new NativeArray<int>(states, Allocator.Persistent);
        cameFrom = new NativeArray<int>(states, Allocator.Persistent);
        heapCapacity = states * 2 + 64;
        heap = new NativeArray<long>(heapCapacity, Allocator.Persistent);
        rawPath = new NativeArray<int>(states, Allocator.Persistent);
        outPath = new NativeArray<int>(states, Allocator.Persistent);
        outActions = new NativeArray<byte>(states, Allocator.Persistent);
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
        outActions.Dispose();
        outLength.Dispose();
    }
}
