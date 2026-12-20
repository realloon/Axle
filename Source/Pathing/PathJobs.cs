using System.Runtime.CompilerServices;
using Waylith.Jobs;

namespace Axle.Pathing;

/// <summary>Grid-space cell offset in the horizontal map plane.</summary>
public readonly record struct CellOffset(int X, int Z);

/// <summary>
/// Bakes, for every (cell, bucket), whether a vehicle body centered on that cell and rotated to
/// that bucket overlaps any non-walkable cell. Runs parallel across all (cell, bucket) pairs.
/// Reused as-is for the driving sweep table, where "bucket" is a move (heading x gear).
/// </summary>
public readonly struct BuildBlockedGridJob(
    int[] pathGrid,
    int[] fenceGrid,
    byte[] parked,
    CellOffset[] offsets,
    int[] bucketStart,
    int[] bucketCount,
    int sizeX,
    int sizeZ,
    int buckets,
    byte[] blocked) : IWaylithParallelForJob {
    public void Execute(int index) {
        var (cell, bucket) = Math.DivRem(index, buckets);
        var (cz, cx) = Math.DivRem(cell, sizeX);

        byte value = 0;
        foreach (var o in offsets.AsSpan(bucketStart[bucket], bucketCount[bucket])) {
            var x = cx + o.X;
            var z = cz + o.Z;
            if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) {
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
/// Motion-primitive A* over states <c>(cell, heading)</c>. Every edge is an action the vehicle can
/// really perform: turn one bucket left or right in place, or drive one cell forward or backward
/// along the current heading. Edges are validated with the baked swept tables and the parked
/// snapshot, so the emitted route is executable rather than merely geometrically clear.
/// </summary>
public readonly struct FindPlanJob(
    VehicleNavigationGrid grid,
    CellOffset[] dirs,
    int[] cost,
    byte[] occupied,
    byte[] parked,
    bool anyOccupied,
    int sizeX,
    int sizeZ,
    int startState,
    int goalCell,
    int goalHeading,
    int baseMoveCost,
    int turnCost,
    int reverseCost,
    PathScratch scratch,
    uint generation) : IWaylithJob {
    public void Execute() {
        scratch.outLength = -1;
        var buckets = grid.buckets;
        var startCell = startState / buckets;
        if (startCell >= sizeX * sizeZ) return;

        var (goalZ, goalX) = Math.DivRem(goalCell, sizeX);
        var diagonalCost = baseMoveCost * 1414 / 1000;

        var visitStamp = scratch.visitStamp;
        var closedStamp = scratch.closedStamp;
        var gScore = scratch.gScore;
        var cameFrom = scratch.cameFrom;
        var heap = scratch.heap;

        var heapCount = 0;
        visitStamp[startState] = generation;
        gScore[startState] = 0;
        cameFrom[startState] = -1;
        Push(heap, ref heapCount, Key(Heuristic(startCell, goalX, goalZ, diagonalCost), startState));

        var goalState = -1;
        var iterations = 0;
        var maxIterations = sizeX * sizeZ * buckets;

        while (heapCount > 0 && iterations++ <= maxIterations) {
            var key = Pop(heap, ref heapCount);
            var state = (int)(key & 0xFFFFFFFFL);
            if (closedStamp[state] == generation) continue;
            closedStamp[state] = generation;

            var (cell, heading) = Math.DivRem(state, buckets);
            if (cell == goalCell && (goalHeading < 0 || heading == goalHeading)) {
                goalState = state;
                break;
            }

            Turn(ref heapCount, state, cell, heading, (heading + 1) % buckets, goalX, goalZ, diagonalCost);
            Turn(ref heapCount, state, cell, heading, (heading + buckets - 1) % buckets, goalX, goalZ, diagonalCost);
            Drive(ref heapCount, state, cell, heading, true, goalX, goalZ, diagonalCost);
            Drive(ref heapCount, state, cell, heading, false, goalX, goalZ, diagonalCost);
        }

        if (goalState < 0) return;
        Reconstruct(goalState);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Turn(ref int heapCount, int state, int cell, int from, int to, int goalX, int goalZ,
        int diagonalCost) {
        // A pivot step sweeps both the starting and the ending orientation.
        if (!RestFree(cell, from) || !RestFree(cell, to)) return;

        Relax(ref heapCount, state, cell * grid.buckets + to, scratch.gScore[state] + turnCost, cell, goalX, goalZ,
            diagonalCost);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Drive(ref int heapCount, int state, int cell, int heading, bool forward, int goalX, int goalZ,
        int diagonalCost) {
        var move = heading * 2 + (forward ? 0 : 1);
        if (grid.driveBlocked[cell * grid.moves + move] != 0) return;
        if (DriveHitsParked(cell, move)) return;

        var d = dirs[heading];
        var stepX = forward ? d.X : -d.X;
        var stepZ = forward ? d.Z : -d.Z;
        var (cz, cx) = Math.DivRem(cell, sizeX);
        var nx = cx + stepX;
        var nz = cz + stepZ;
        if ((uint)nx >= (uint)sizeX || (uint)nz >= (uint)sizeZ) return;

        var ncell = nx + nz * sizeX;
        var step = stepX != 0 && stepZ != 0 ? diagonalCost : baseMoveCost;

        // Reversing is a fallback, not a preference: it costs extra so the planner only uses it when
        // there is no room to turn the nose, as in a tight parking spot.
        if (!forward) step += reverseCost;

        // A stopped vehicle's cells are 10000 in the perceived grid (its blocker is a wall), but for
        // the vehicle itself they are just the spot it is standing on. Charge no terrain cost there,
        // or the search would bolt sideways off its own footprint before going anywhere.
        var cellCost = parked[ncell] != 0 ? 0 : cost[ncell];
        Relax(ref heapCount, state, ncell * grid.buckets + heading, scratch.gScore[state] + step + cellCost, ncell,
            goalX, goalZ, diagonalCost);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Relax(ref int heapCount, int from, int to, int g, int cell, int goalX, int goalZ, int diagonalCost) {
        var visitStamp = scratch.visitStamp;
        var gScore = scratch.gScore;
        var cameFrom = scratch.cameFrom;
        if (visitStamp[to] != generation) {
            visitStamp[to] = generation;
            gScore[to] = int.MaxValue;
            cameFrom[to] = -1;
        }

        // Never reopen a settled state; that is what keeps cameFrom acyclic.
        if (scratch.closedStamp[to] == generation) return;
        if (g >= gScore[to]) return;

        gScore[to] = g;
        cameFrom[to] = from;
        Push(scratch.heap, ref heapCount, Key(g + Heuristic(cell, goalX, goalZ, diagonalCost), to));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool RestFree(int cell, int bucket) {
        if (grid.blocked[cell * grid.buckets + bucket] != 0) return false;
        if (!anyOccupied) return true;

        var (cz, cx) = Math.DivRem(cell, sizeX);
        foreach (var o in grid.offsets.AsSpan(grid.bucketStart[bucket], grid.bucketCount[bucket])) {
            var x = cx + o.X;
            var z = cz + o.Z;
            if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) continue;
            if (occupied[x + z * sizeX] != 0) return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool DriveHitsParked(int cell, int move) {
        if (!anyOccupied) return false;

        var (cz, cx) = Math.DivRem(cell, sizeX);
        foreach (var o in grid.driveOffsets.AsSpan(grid.driveStart[move], grid.driveCount[move])) {
            var x = cx + o.X;
            var z = cz + o.Z;
            if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) continue;
            if (occupied[x + z * sizeX] != 0) return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Key(int f, int state) => ((long)f << 32) | (uint)state;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Heuristic(int cell, int goalX, int goalZ, int diagonalCost) {
        var (cz, cx) = Math.DivRem(cell, sizeX);
        var dx = Math.Abs(cx - goalX);
        var dz = Math.Abs(cz - goalZ);
        var (mn, mx) = dx < dz ? (dx, dz) : (dz, dx);
        return baseMoveCost * (mx - mn) + diagonalCost * mn;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Push(long[] heap, ref int count, long key) {
        if (count >= heap.Length) return;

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Pop(long[] heap, ref int count) {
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
        var rawPath = scratch.rawPath;
        var cameFrom = scratch.cameFrom;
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
            scratch.outLength = -1;
            return;
        }

        // A chain of length one means the start already satisfies the goal: the walk below emits
        // nothing, so outLength stays 0 — the caller reads that as "arrived" (an empty route), which
        // is distinct from a failed search (negative length).

        var buckets = grid.buckets;
        var (prevCell, prevHeading) = Math.DivRem(rawPath[n - 1], buckets);
        var outActions = scratch.outActions;
        var outPath = scratch.outPath;
        var write = 0;
        for (var i = n - 2; i >= 0; i--) {
            var (cell, heading) = Math.DivRem(rawPath[i], buckets);

            byte action;
            if (cell == prevCell) {
                action = (heading - prevHeading + buckets) % buckets == 1
                    ? VehicleAction.TurnLeft
                    : VehicleAction.TurnRight;
            } else {
                var d = dirs[heading];
                action = cell == prevCell + d.X + d.Z * sizeX ? VehicleAction.Forward : VehicleAction.Backward;
            }

            outActions[write] = action;
            outPath[write] = cell;
            write += 1;
            prevCell = cell;
            prevHeading = heading;
        }

        scratch.outLength = write;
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
public sealed class PathScratch {
    public readonly uint[] visitStamp;
    public readonly uint[] closedStamp;
    public readonly int[] gScore;
    public readonly int[] cameFrom;
    public readonly long[] heap;
    public readonly int[] rawPath;
    public readonly int[] outPath;
    public readonly byte[] outActions;
    public int outLength;

    private uint generation;

    public PathScratch(int numCells, int buckets) {
        var states = numCells * buckets;
        visitStamp = new uint[states];
        closedStamp = new uint[states];
        gScore = new int[states];
        cameFrom = new int[states];
        heap = new long[states * 2 + 64];
        rawPath = new int[states];
        outPath = new int[states];
        outActions = new byte[states];
    }

    public uint NextGeneration() {
        generation += 1;

        if (generation == 0) {
            generation = 1;
        }

        return generation;
    }
}