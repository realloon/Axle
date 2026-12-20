using System.Runtime.CompilerServices;
using UnityEngine;
using Waylith.Jobs;
using Waylith.Profiling;

namespace Axle.Pathing;

public readonly record struct CellOffset(int X, int Z);

public enum VehicleStepKind : byte {
    RotateTo = 0,
    DriveTo = 1,
    ReverseTo = 2,
    ArcTo = 3,
}

public readonly struct VehicleStep {
    public readonly VehicleStepKind Kind;
    public readonly Vector2 Target;
    public readonly float Heading;
    public readonly Vector2 ArcCenter;
    public readonly float ArcRadius;
    public readonly float StartHeading;

    /// <summary>Signed heading sweep in degrees: positive turns CW, negative turns CCW.</summary>
    public readonly float DeltaHeading;

    public float ArcLength => ArcRadius * float.DegreesToRadians(MathF.Abs(DeltaHeading));

    private VehicleStep(VehicleStepKind kind, Vector2 target, float heading, Vector2 arcCenter = default,
        float arcRadius = 0f, float startHeading = 0f, float deltaHeading = 0f) {
        Kind = kind;
        Target = target;
        Heading = heading;
        ArcCenter = arcCenter;
        ArcRadius = arcRadius;
        StartHeading = startHeading;
        DeltaHeading = deltaHeading;
    }

    public static VehicleStep Rotate(Vector2 pivot, float heading) =>
        new(VehicleStepKind.RotateTo, pivot, heading);

    public static VehicleStep Drive(Vector2 target, float heading) =>
        new(VehicleStepKind.DriveTo, target, heading);

    public static VehicleStep Reverse(Vector2 target, float heading) =>
        new(VehicleStepKind.ReverseTo, target, heading);

    public static VehicleStep Arc(Vector2 target, float exitHeading, Vector2 center, float radius,
        float startHeading, float deltaHeading) =>
        new(VehicleStepKind.ArcTo, target, exitHeading, center, radius, startHeading, deltaHeading);

    public VehicleStep RemainingArc(float progress) {
        var remaining = Math.Clamp(1f - progress, 0f, 1f);
        var start = StartHeading + DeltaHeading * progress;
        var sweep = DeltaHeading * remaining;
        return Arc(Target, Heading, ArcCenter, ArcRadius, start, sweep);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EvaluateArc(float t, out Vector2 pos, out float heading) {
        heading = StartHeading + DeltaHeading * t;
        var (s, c) = MathF.SinCos(float.DegreesToRadians(heading));
        var sign = DeltaHeading > 0f ? -1f : 1f;
        pos = new Vector2(ArcCenter.x + sign * c * ArcRadius, ArcCenter.y - sign * s * ArcRadius);
    }
}

public readonly record struct RawLeg(int EndCell, bool Reverse, bool EndIsHub);

public readonly struct BuildPivotGridJob(
    int[] pathGrid,
    int[] fenceGrid,
    byte[] parked,
    CellOffset[] pivotOffsets,
    int sizeX,
    int sizeZ,
    byte[] canPivot) : IWaylithParallelForJob {
    public void Execute(int cell) {
        var (cz, cx) = Math.DivRem(cell, sizeX);
        canPivot[cell] = VehicleNavigationGrid.IsPivotClearAt(cx, cz, sizeX, sizeZ, pathGrid, fenceGrid, parked,
            pivotOffsets);
    }
}

public readonly struct BuildBlockedGridJob(
    int[] pathGrid,
    int[] fenceGrid,
    byte[] parked,
    byte[] canPivot,
    CellOffset[] offsets,
    int[] bucketStart,
    int[] bucketCount,
    int sizeX,
    int sizeZ,
    int buckets,
    byte[] blocked) : IWaylithParallelForJob {
    public void Execute(int cell) {
        if (canPivot[cell] != 0) {
            blocked.AsSpan(cell * buckets, buckets).Clear();
            return;
        }

        var (cz, cx) = Math.DivRem(cell, sizeX);
        VehicleNavigationGrid.BakeCell(blocked, buckets, offsets, bucketStart, bucketCount, cx, cz, sizeX, sizeZ,
            pathGrid, fenceGrid, parked);
    }
}

/// <summary>
/// Bakes single-step driving sweeps; a cell whose 3x3 neighborhood is all pivot-free skips offset scanning.
/// </summary>
public readonly struct BuildDriveBlockedGridJob(
    int[] pathGrid,
    int[] fenceGrid,
    byte[] parked,
    byte[] canPivot,
    CellOffset[] driveOffsets,
    int[] driveStart,
    int[] driveCount,
    int sizeX,
    int sizeZ,
    int moves,
    byte[] driveBlocked) : IWaylithParallelForJob {
    public void Execute(int cell) {
        var (cz, cx) = Math.DivRem(cell, sizeX);
        if (canPivot[cell] != 0 && cx > 0 && cx < sizeX - 1 && cz > 0 && cz < sizeZ - 1) {
            var rowUp = cell + sizeX;
            var rowDn = cell - sizeX;
            if ((canPivot[rowUp - 1] & canPivot[rowUp] & canPivot[rowUp + 1] &
                 canPivot[cell - 1] & canPivot[cell + 1] &
                 canPivot[rowDn - 1] & canPivot[rowDn] & canPivot[rowDn + 1]) != 0) {
                driveBlocked.AsSpan(cell * moves, moves).Clear();
                return;
            }
        }

        VehicleNavigationGrid.BakeCell(driveBlocked, moves, driveOffsets, driveStart, driveCount, cx, cz, sizeX, sizeZ,
            pathGrid, fenceGrid, parked);
    }
}

/// <summary>
/// Hybrid Lazy Theta* over a two-regime state space:
/// <list type="bullet">
///   <item><description><c>Hub(cell)</c> (<c>mode == buckets</c>): any cell whose pivot mask (21 cells for 3x5) is clear.
///   Heading-free; Lazy Theta* pulls edges directly to ancestors via continuous inset-OBB sweep (accelerated with
///   exact 2x2 pivot-quad fast-path) to produce global any-angle shortest paths.</description></item>
///   <item><description><c>Dir(cell, h)</c> (<c>mode in 0..buckets-1</c>): tight corridors and parking slots where in-place
///   pivoting is forbidden. Only straight forward/backward motion along axis <c>h</c> is allowed until entering a Hub
///   or reaching the goal.</description></item>
/// </list>
/// </summary>
public readonly struct FindPlanJob(
    VehicleNavigationGrid grid,
    CellOffset[] dirs,
    int[] cost,
    int[] fence,
    byte[] occupied,
    byte[] occupiedPivot,
    byte[] parked,
    bool anyOccupied,
    int sizeX,
    int sizeZ,
    int startCell,
    float startPosX,
    float startPosZ,
    float startHeading,
    int startBucket,
    bool hasActiveArc,
    int activeArcEndCell,
    int activeArcEndBucket,
    int activeArcRemainingCost,
    int goalCell,
    int goalHeading,
    PathScratch scratch,
    ushort generation) : IWaylithJob {
    private const int CostScale = 1000;
    private const int CardinalCost = 1000;
    private const int DiagonalCost = 1414;
    private const int ReversePenalty = 4000;
    private const int EscapeRayCells = 16;
    private const int LocalEscapeRadius = 2;

    private const int RootParent = -1;
    private const int EscapeForwardParent = -2;
    private const int EscapeBackwardParent = -3;
    private const int EscapeArcParent = -4;

    public void Execute() {
        using (FrameProfiler.Scope("Axle.Pathing.FindPlan")) {
            scratch.outLength = -1;
            scratch.outContinueArc = false;
            var numCells = sizeX * sizeZ;
            if ((uint)startCell >= (uint)numCells || (uint)goalCell >= (uint)numCells) return;
            if (!CanGoalFit()) return;

            if (startCell == goalCell && (goalHeading < 0 || PivotFree(startCell) || startBucket == goalHeading)) {
                scratch.outLength = 0;
                return;
            }

            // Skip direct-shot shortcut while mid-arc so FindPlanJob can evaluate continuing the active corner.
            if (!hasActiveArc && PivotFree(startCell) && PivotFree(goalCell) && DriveClear(startCell, goalCell)) {
                scratch.outLegs[0] = new RawLeg(goalCell, Reverse: false, EndIsHub: true);
                scratch.outLength = 1;
                return;
            }

            var buckets = grid.buckets;
            var statesPerCell = buckets + 1;
            var hubMode = buckets;
            var (goalZ, goalX) = Math.DivRem(goalCell, sizeX);

            var closedStamp = scratch.closedStamp;
            var gScore = scratch.gScore;
            var cameFrom = scratch.cameFrom;

            var heapCount = 0;
            SeedStart(statesPerCell, hubMode, goalX, goalZ, ref heapCount);
            if (heapCount == 0) return;

            var goalState = -1;
            var iterations = 0;
            var maxIterations = numCells * statesPerCell * 2;

            while (heapCount > 0 && iterations++ <= maxIterations) {
                var key = Pop(scratch.heap, ref heapCount);
                var poppedF = (int)(key >> 32);
                var state = (int)(key & 0xFFFFFFFFL);
                if (closedStamp[state] == generation) continue;

                var (cell, mode) = Math.DivRem(state, statesPerCell);
                var (cz, cx) = Math.DivRem(cell, sizeX);
                var h = Heuristic(cx, cz, goalX, goalZ);
                if (poppedF != gScore[state] + h) continue;

                // Lazy Theta* vertex check: verify line-of-sight from a Hub ancestor only when popped.
                if (mode == hubMode) {
                    var parent = cameFrom[state];
                    if (parent >= 0 && parent % statesPerCell == hubMode) {
                        var parentCell = parent / statesPerCell;
                        if (!DriveClear(parentCell, cell)) {
                            if (!ReattachHub(state, cell, cx, cz, statesPerCell, hubMode, goalX, goalZ,
                                    ref heapCount)) {
                                closedStamp[state] = generation;
                            }

                            continue;
                        }
                    }
                }

                closedStamp[state] = generation;

                if (cell == goalCell) {
                    if (goalHeading < 0 || mode == hubMode || mode == goalHeading) {
                        goalState = state;
                        break;
                    }
                }

                if (mode == hubMode) {
                    ExpandHub(state, cell, cx, cz, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
                } else {
                    ExpandDir(state, cell, cx, cz, mode, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
                }
            }

            if (goalState < 0) return;
            Reconstruct(goalState, statesPerCell, hubMode);
        }
    }

    private bool CanGoalFit() {
        if (PivotFree(goalCell)) return true;
        if (goalHeading >= 0) return RestFree(goalCell, goalHeading);

        for (var b = 0; b < grid.buckets; b++) {
            if (RestFree(goalCell, b)) return true;
        }

        return false;
    }

    private void SeedStart(int statesPerCell, int hubMode, int goalX, int goalZ, ref int heapCount) {
        var (startZ, startX) = Math.DivRem(startCell, sizeX);
        if (PivotFree(startCell)) {
            SeedState(startCell * statesPerCell + hubMode, RootParent, 0, startX, startZ, goalX, goalZ, ref heapCount);
            return;
        }

        // When replanning mid-arc in a tight intersection, finishing the remaining verified arc slice is
        // always a legal, C1-continuous way back onto the search graph.
        if (hasActiveArc && (uint)activeArcEndCell < (uint)(sizeX * sizeZ)) {
            var (az, ax) = Math.DivRem(activeArcEndCell, sizeX);
            if (PivotFree(activeArcEndCell)) {
                SeedState(activeArcEndCell * statesPerCell + hubMode, EscapeArcParent, activeArcRemainingCost,
                    ax, az, goalX, goalZ, ref heapCount);
            } else if (RestFree(activeArcEndCell, activeArcEndBucket)) {
                SeedState(activeArcEndCell * statesPerCell + activeArcEndBucket, EscapeArcParent,
                    activeArcRemainingCost, ax, az, goalX, goalZ, ref heapCount);
            }
        }

        // If aligned on a corridor/garage axis and the static footprint fits, start directly in Dir mode.
        var bucketAngle = startBucket * (360f / grid.buckets);
        var arbitraryHeading = MathF.Abs(Mathf.DeltaAngle(startHeading, bucketAngle)) > 0.5f;
        if (!arbitraryHeading && RestFree(startCell, startBucket)) {
            SeedState(startCell * statesPerCell + startBucket, RootParent, 0, startX, startZ, goalX, goalZ,
                ref heapCount);
        }

        // Probe straight along live heading (and reverse) from the exact continuous pose to escape
        // non-pivotable straightaways, plus a small local neighborhood scan so off-center poses never wedge.
        if (arbitraryHeading || heapCount == 0) {
            SeedEscapeRay(startHeading, false, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
            SeedEscapeRay(startHeading, true, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
            SeedLocalEscapes(startX, startZ, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
        }

        if (heapCount == 0 && RestFree(startCell, startBucket)) {
            SeedState(startCell * statesPerCell + startBucket, RootParent, 0, startX, startZ, goalX, goalZ,
                ref heapCount);
        }
    }

    private void SeedEscapeRay(float heading, bool reverse, int statesPerCell, int hubMode,
        int goalX, int goalZ, ref int heapCount) {
        var travelAngle = reverse ? heading + 180f : heading;
        var (s, c) = MathF.SinCos(float.DegreesToRadians(travelAngle));
        var lastCell = startCell;

        for (var dist = 1; dist <= EscapeRayCells; dist++) {
            var cx = (int)MathF.Floor(startPosX + s * dist);
            var cz = (int)MathF.Floor(startPosZ + c * dist);
            if ((uint)cx >= (uint)sizeX || (uint)cz >= (uint)sizeZ) break;

            var candidate = cx + cz * sizeX;
            if (candidate == lastCell) continue;
            lastCell = candidate;

            if (!PivotFree(candidate)) continue;
            if (!DriveClearFromPos(startPosX, startPosZ, cx + 0.5f, cz + 0.5f, heading)) break;

            var g = DistCostFromPos(startPosX, startPosZ, cx + 0.5f, cz + 0.5f) + (reverse ? ReversePenalty : 0);
            SeedState(candidate * statesPerCell + hubMode, reverse ? EscapeBackwardParent : EscapeForwardParent,
                g, cx, cz, goalX, goalZ, ref heapCount);
            break;
        }
    }

    private void SeedLocalEscapes(int startX, int startZ, int statesPerCell, int hubMode, int goalX, int goalZ,
        ref int heapCount) {
        var buckets = grid.buckets;
        var bucketStep = 360f / buckets;

        for (var dz = -LocalEscapeRadius; dz <= LocalEscapeRadius; dz++) {
            var cz = startZ + dz;
            if ((uint)cz >= (uint)sizeZ) continue;

            for (var dx = -LocalEscapeRadius; dx <= LocalEscapeRadius; dx++) {
                var cx = startX + dx;
                if ((uint)cx >= (uint)sizeX) continue;

                var candidate = cx + cz * sizeX;
                if (candidate == startCell) continue;

                var tx = cx + 0.5f;
                var tz = cz + 0.5f;
                var toAngle = Mathf.Repeat(float.RadiansToDegrees(MathF.Atan2(tx - startPosX, tz - startPosZ)), 360f);
                var reverse = MathF.Abs(Mathf.DeltaAngle(startHeading, toAngle)) > 90f;
                var parent = reverse ? EscapeBackwardParent : EscapeForwardParent;
                var baseCost = DistCostFromPos(startPosX, startPosZ, tx, tz) + (reverse ? ReversePenalty : 0);

                if (PivotFree(candidate) && DriveClearFromPos(startPosX, startPosZ, tx, tz, startHeading)) {
                    SeedState(candidate * statesPerCell + hubMode, parent, baseCost, cx, cz, goalX, goalZ,
                        ref heapCount);
                    continue;
                }

                // Also allow sliding straight onto an adjacent corridor cell whose axis matches our live heading.
                if (Math.Abs(dx) > 1 || Math.Abs(dz) > 1) continue;
                var b = startBucket;
                if (RestFree(candidate, b) && MathF.Abs(Mathf.DeltaAngle(startHeading, b * bucketStep)) <= 25f &&
                    DriveClearFromPos(startPosX, startPosZ, tx, tz, b * bucketStep)) {
                    SeedState(candidate * statesPerCell + b, parent, baseCost, cx, cz, goalX, goalZ, ref heapCount);
                }
            }
        }
    }

    private void SeedState(int state, int parent, int g, int cx, int cz, int goalX, int goalZ, ref int heapCount) {
        if (scratch.visitStamp[state] == generation && g >= scratch.gScore[state]) return;

        scratch.visitStamp[state] = generation;
        scratch.gScore[state] = g;
        scratch.cameFrom[state] = parent;
        Push(scratch, ref heapCount, Key(g + Heuristic(cx, cz, goalX, goalZ), state));
    }

    /// <summary>
    /// Lazy Theta* fallback when an optimistic Hub ancestor loses line-of-sight: picks the cheapest
    /// already-closed neighbor with a verified edge and re-queues the state so heap order stays monotonic.
    /// </summary>
    private bool ReattachHub(int state, int cell, int cx, int cz, int statesPerCell, int hubMode, int goalX, int goalZ,
        ref int heapCount) {
        var buckets = grid.buckets;
        var halfBuckets = buckets / 2;
        var closedStamp = scratch.closedStamp;
        var gScore = scratch.gScore;

        var bestG = int.MaxValue;
        var bestParent = -1;

        for (var dirIdx = 0; dirIdx < dirs.Length; dirIdx++) {
            var d = dirs[dirIdx];
            var nx = cx + d.X;
            var nz = cz + d.Z;
            if ((uint)nx >= (uint)sizeX || (uint)nz >= (uint)sizeZ) continue;

            var nCell = nx + nz * sizeX;
            var step = StepCost(d);
            var opp = (dirIdx + halfBuckets) % buckets;

            var nHub = nCell * statesPerCell + hubMode;
            if (closedStamp[nHub] == generation) {
                var candG = gScore[nHub] + step;
                if (candG < bestG && DriveClear(nCell, cell)) {
                    bestG = candG;
                    bestParent = nHub;
                }
            }

            var nDirFwd = nCell * statesPerCell + opp;
            if (closedStamp[nDirFwd] == generation) {
                var candG = gScore[nDirFwd] + step;
                if (candG < bestG && DriveStepFree(nCell, cell, opp, forward: true)) {
                    bestG = candG;
                    bestParent = nDirFwd;
                }
            }

            var nDirBack = nCell * statesPerCell + dirIdx;
            if (closedStamp[nDirBack] == generation) {
                var candG = gScore[nDirBack] + step + ReversePenalty;
                if (candG < bestG && DriveStepFree(nCell, cell, dirIdx, forward: false)) {
                    bestG = candG;
                    bestParent = nDirBack;
                }
            }
        }

        if (bestParent < 0) return false;

        gScore[state] = bestG;
        scratch.cameFrom[state] = bestParent;
        Push(scratch, ref heapCount, Key(bestG + Heuristic(cx, cz, goalX, goalZ), state));
        return true;
    }

    private void ExpandHub(int state, int cell, int cx, int cz, int statesPerCell, int hubMode, int goalX, int goalZ,
        ref int heapCount) {
        var buckets = grid.buckets;
        var halfBuckets = buckets / 2;

        // Lazy Theta* path-2 anchor: inherit the Hub ancestor when available so long open legs pull straight.
        var parent = scratch.cameFrom[state];
        var losParent = parent >= 0 && parent % statesPerCell == hubMode ? parent : state;
        var losParentCell = losParent / statesPerCell;
        var (losParentZ, losParentX) = Math.DivRem(losParentCell, sizeX);
        var losParentG = scratch.gScore[losParent];
        var stateG = scratch.gScore[state];

        for (var dirIdx = 0; dirIdx < dirs.Length; dirIdx++) {
            var d = dirs[dirIdx];
            var nx = cx + d.X;
            var nz = cz + d.Z;
            if ((uint)nx >= (uint)sizeX || (uint)nz >= (uint)sizeZ) continue;

            var nCell = nx + nz * sizeX;

            if (PivotFree(nCell)) {
                if (!DriveStepFree(cell, nCell, dirIdx, forward: true)) continue;

                var nHub = nCell * statesPerCell + hubMode;
                var candG = losParentG + DistCost(losParentX, losParentZ, nx, nz);
                Relax(ref heapCount, losParent, nHub, candG, nx, nz, goalX, goalZ);
                continue;
            }

            // Entering a narrow corridor or parking slot from a Hub: try forward, then backing in.
            var step = StepCost(d);
            if (DriveStepFree(cell, nCell, dirIdx, forward: true) && RestFree(nCell, dirIdx)) {
                Relax(ref heapCount, state, nCell * statesPerCell + dirIdx, stateG + step, nx, nz, goalX, goalZ);
            }

            var reverseHeading = (dirIdx + halfBuckets) % buckets;
            if (DriveStepFree(cell, nCell, reverseHeading, forward: false) && RestFree(nCell, reverseHeading)) {
                Relax(ref heapCount, state, nCell * statesPerCell + reverseHeading, stateG + step + ReversePenalty,
                    nx, nz, goalX, goalZ);
            }
        }
    }

    private void ExpandDir(int state, int cell, int cx, int cz, int heading, int statesPerCell, int hubMode,
        int goalX, int goalZ, ref int heapCount) {
        StepFromDir(state, cell, cx, cz, heading, forward: true, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
        StepFromDir(state, cell, cx, cz, heading, forward: false, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
    }

    private void StepFromDir(int state, int cell, int cx, int cz, int heading, bool forward, int statesPerCell,
        int hubMode, int goalX, int goalZ, ref int heapCount) {
        var d = dirs[heading];
        var stepX = forward ? d.X : -d.X;
        var stepZ = forward ? d.Z : -d.Z;
        var nx = cx + stepX;
        var nz = cz + stepZ;
        if ((uint)nx >= (uint)sizeX || (uint)nz >= (uint)sizeZ) return;

        var nCell = nx + nz * sizeX;
        if (!DriveStepFree(cell, nCell, heading, forward)) return;

        var step = StepCost(d) + (forward ? 0 : ReversePenalty);
        var g = scratch.gScore[state] + step;

        if (PivotFree(nCell)) {
            Relax(ref heapCount, state, nCell * statesPerCell + hubMode, g, nx, nz, goalX, goalZ);
        } else if (RestFree(nCell, heading)) {
            Relax(ref heapCount, state, nCell * statesPerCell + heading, g, nx, nz, goalX, goalZ);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Relax(ref int heapCount, int from, int to, int g, int nx, int nz, int goalX, int goalZ) {
        var visitStamp = scratch.visitStamp;
        var gScore = scratch.gScore;
        var cameFrom = scratch.cameFrom;
        if (visitStamp[to] != generation) {
            visitStamp[to] = generation;
            gScore[to] = int.MaxValue;
            cameFrom[to] = RootParent;
        }

        if (scratch.closedStamp[to] == generation) return;
        if (g >= gScore[to]) return;

        gScore[to] = g;
        cameFrom[to] = from;
        Push(scratch, ref heapCount, Key(g + Heuristic(nx, nz, goalX, goalZ), to));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool PivotFree(int cell) =>
        grid.canPivot[cell] != 0 && (!anyOccupied || occupiedPivot[cell] == 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool RestFree(int cell, int bucket) {
        if (grid.blocked[cell * grid.buckets + bucket] != 0) return false;
        if (!anyOccupied || occupiedPivot[cell] == 0) return true;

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
    private bool DriveStepFree(int cell, int nextCell, int heading, bool forward) {
        var move = heading * 2 + (forward ? 0 : 1);
        if (grid.driveBlocked[cell * grid.moves + move] != 0) return false;
        if (!anyOccupied || (occupiedPivot[cell] == 0 && occupiedPivot[nextCell] == 0)) return true;

        var (cz, cx) = Math.DivRem(cell, sizeX);
        foreach (var o in grid.driveOffsets.AsSpan(grid.driveStart[move], grid.driveCount[move])) {
            var x = cx + o.X;
            var z = cz + o.Z;
            if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) continue;
            if (occupied[x + z * sizeX] != 0) return false;
        }

        return true;
    }

    /// <summary>
    /// Sweeps the inset OBB straight from <paramref name="fromCell"/> to <paramref name="toCell"/> at 0.25-cell
    /// increments. When the 2x2 cell-center quad surrounding a sample is all <see cref="PivotFree"/>, the entire
    /// 1x1 quad is mathematically guaranteed OBB-clear at any angle and skips the per-cell OBB scan.
    /// </summary>
    private bool DriveClear(int fromCell, int toCell) {
        if (fromCell == toCell) return true;

        var (fz, fx) = Math.DivRem(fromCell, sizeX);
        var (tz, tx) = Math.DivRem(toCell, sizeX);
        var dx = (float)(tx - fx);
        var dz = (float)(tz - fz);
        var dist = MathF.Sqrt(dx * dx + dz * dz);
        var s = dx / dist;
        var c = dz / dist;

        var halfW = grid.bodySize.x * 0.5f - VehicleNavigationGrid.BodyInset;
        var halfH = grid.bodySize.z * 0.5f - VehicleNavigationGrid.BodyInset;
        var extX = MathF.Abs(c) * halfW + MathF.Abs(s) * halfH;
        var extZ = MathF.Abs(s) * halfW + MathF.Abs(c) * halfH;

        var ax = fx + 0.5f;
        var az = fz + 0.5f;

        if (!SampleClear(ax + dx * 0.5f, az + dz * 0.5f, s, c, halfW, halfH, extX, extZ)) return false;
        if (dist > 8f) {
            if (!SampleClear(ax + dx * 0.25f, az + dz * 0.25f, s, c, halfW, halfH, extX, extZ)) return false;
            if (!SampleClear(ax + dx * 0.75f, az + dz * 0.75f, s, c, halfW, halfH, extX, extZ)) return false;
        }

        var canPivot = grid.canPivot;
        var maxQuadX = sizeX - 1;
        var maxQuadZ = sizeZ - 1;
        var lastSafeX = int.MinValue;
        var lastSafeZ = int.MinValue;

        var steps = Math.Max(1, (int)MathF.Ceiling(dist * 4f));
        var invSteps = 1f / steps;
        for (var i = 1; i < steps; i++) {
            var t = i * invSteps;
            var px = ax + dx * t;
            var pz = az + dz * t;

            var x0 = (int)MathF.Floor(px - 0.5f);
            var z0 = (int)MathF.Floor(pz - 0.5f);
            if (x0 == lastSafeX && z0 == lastSafeZ) continue;

            if ((uint)x0 < (uint)maxQuadX && (uint)z0 < (uint)maxQuadZ) {
                var row0 = x0 + z0 * sizeX;
                var row1 = row0 + sizeX;
                var quadFree = (canPivot[row0] & canPivot[row0 + 1] &
                                canPivot[row1] & canPivot[row1 + 1]) != 0;
                if (quadFree && anyOccupied) {
                    quadFree = (occupiedPivot[row0] | occupiedPivot[row0 + 1] |
                                occupiedPivot[row1] | occupiedPivot[row1 + 1]) == 0;
                }

                if (quadFree) {
                    lastSafeX = x0;
                    lastSafeZ = z0;
                    continue;
                }
            }

            if (!FootprintClearAt(px, pz, s, c, halfW, halfH, extX, extZ)) return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool SampleClear(float px, float pz, float s, float c, float halfW, float halfH, float extX, float extZ) {
        var x0 = (int)MathF.Floor(px - 0.5f);
        var z0 = (int)MathF.Floor(pz - 0.5f);
        if ((uint)x0 < (uint)(sizeX - 1) && (uint)z0 < (uint)(sizeZ - 1)) {
            var row0 = x0 + z0 * sizeX;
            var row1 = row0 + sizeX;
            var canPivot = grid.canPivot;
            var quadFree = (canPivot[row0] & canPivot[row0 + 1] &
                            canPivot[row1] & canPivot[row1 + 1]) != 0;
            if (quadFree && anyOccupied) {
                quadFree = (occupiedPivot[row0] | occupiedPivot[row0 + 1] |
                            occupiedPivot[row1] | occupiedPivot[row1 + 1]) == 0;
            }

            if (quadFree) return true;
        }

        return FootprintClearAt(px, pz, s, c, halfW, halfH, extX, extZ);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool FootprintClearAt(float cx, float cz, float s, float c, float halfW, float halfH, float extX,
        float extZ) {
        var minX = (int)MathF.Ceiling(cx - extX - 0.5f);
        var maxX = (int)MathF.Floor(cx + extX - 0.5f);
        var minZ = (int)MathF.Ceiling(cz - extZ - 0.5f);
        var maxZ = (int)MathF.Floor(cz + extZ - 0.5f);

        for (var z = minZ; z <= maxZ; z++) {
            var rz = z + 0.5f - cz;
            for (var x = minX; x <= maxX; x++) {
                var rx = x + 0.5f - cx;
                var u = rx * c - rz * s;
                var v = rx * s + rz * c;
                if (MathF.Abs(u) > halfW || MathF.Abs(v) > halfH) continue;

                if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) return false;

                var idx = x + z * sizeX;
                if (anyOccupied && occupied[idx] != 0) return false;
                if (parked[idx] != 0) continue;
                if (cost[idx] >= 10000 || fence[idx] >= 10000) return false;
            }
        }

        return true;
    }

    private bool DriveClearFromPos(float ax, float az, float bx, float bz, float heading) {
        var dx = bx - ax;
        var dz = bz - az;
        var dist = MathF.Sqrt(dx * dx + dz * dz);
        var (s, c) = MathF.SinCos(float.DegreesToRadians(heading));
        var halfW = grid.bodySize.x * 0.5f - VehicleNavigationGrid.BodyInset;
        var halfH = grid.bodySize.z * 0.5f - VehicleNavigationGrid.BodyInset;
        var extX = MathF.Abs(c) * halfW + MathF.Abs(s) * halfH;
        var extZ = MathF.Abs(s) * halfW + MathF.Abs(c) * halfH;

        var steps = Math.Max(1, (int)MathF.Ceiling(dist * 4f));
        for (var i = 1; i <= steps; i++) {
            var t = i / (float)steps;
            if (!SampleClear(ax + dx * t, az + dz * t, s, c, halfW, halfH, extX, extZ)) {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DistCostFromPos(float ax, float az, float bx, float bz) {
        var dx = bx - ax;
        var dz = bz - az;
        return (int)MathF.Round(MathF.Sqrt(dx * dx + dz * dz) * CostScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int StepCost(CellOffset d) => d.X != 0 && d.Z != 0 ? DiagonalCost : CardinalCost;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DistCost(int ax, int az, int bx, int bz) {
        var dx = bx - ax;
        var dz = bz - az;
        return (int)MathF.Round(MathF.Sqrt(dx * dx + dz * dz) * CostScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Heuristic(int cx, int cz, int goalX, int goalZ) {
        var dx = cx - goalX;
        var dz = cz - goalZ;
        return (int)MathF.Round(MathF.Sqrt(dx * dx + dz * dz) * CostScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Key(int f, int state) => ((long)f << 32) | (uint)state;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Push(PathScratch scratch, ref int count, long key) {
        var heap = scratch.heap;
        if (count >= heap.Length) {
            Array.Resize(ref scratch.heap, heap.Length * 2);
            heap = scratch.heap;
        }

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

    private void Reconstruct(int goalState, int statesPerCell, int hubMode) {
        var rawPath = scratch.rawPath;
        var cameFrom = scratch.cameFrom;
        var n = 0;
        var cur = goalState;
        var guard = 0;
        while (cur >= 0 && n < rawPath.Length && guard++ <= rawPath.Length) {
            rawPath[n++] = cur;
            cur = cameFrom[cur];
        }

        if (n == 0 || cur >= 0) {
            scratch.outLength = -1;
            return;
        }

        var outLegs = scratch.outLegs;
        var write = 0;
        var rootState = rawPath[n - 1];
        var (prevCell, prevMode) = Math.DivRem(rootState, statesPerCell);

        if (cur == EscapeArcParent) {
            scratch.outContinueArc = true;
        } else if (cur is EscapeForwardParent or EscapeBackwardParent) {
            outLegs[write++] = new RawLeg(prevCell, cur == EscapeBackwardParent, prevMode == hubMode);
        }

        var prevStepDx = 0;
        var prevStepDz = 0;
        var prevWasCorridor = false;

        for (var i = n - 2; i >= 0; i--) {
            var (cell, mode) = Math.DivRem(rawPath[i], statesPerCell);
            var (pz, px) = Math.DivRem(prevCell, sizeX);
            var (cz, cx) = Math.DivRem(cell, sizeX);
            var dx = cx - px;
            var dz = cz - pz;

            var isHub = mode == hubMode;
            var prevIsHub = prevMode == hubMode;

            var reverse = false;
            if (!isHub) {
                var d = dirs[mode];
                reverse = dx != d.X || dz != d.Z;
            } else if (!prevIsHub) {
                var d = dirs[prevMode];
                reverse = dx != d.X || dz != d.Z;
            }

            // Merge consecutive collinear single-cell corridor steps (same direction & gear) into one straight leg
            // so the fillet emitter sees the full straight run before and after any narrow doorway.
            var isCorridorStep = (!prevIsHub || !isHub) && Math.Abs(dx) <= 1 && Math.Abs(dz) <= 1;
            if (isCorridorStep && prevWasCorridor && write > 0 && outLegs[write - 1].Reverse == reverse &&
                dx == prevStepDx && dz == prevStepDz) {
                outLegs[write - 1] = new RawLeg(cell, reverse, isHub);
            } else {
                outLegs[write++] = new RawLeg(cell, reverse, isHub);
            }

            prevStepDx = dx;
            prevStepDz = dz;
            prevWasCorridor = isCorridorStep;
            prevCell = cell;
            prevMode = mode;
        }

        scratch.outLength = write;
    }
}

public sealed class PathScratch {
    public readonly ushort[] visitStamp;
    public readonly ushort[] closedStamp;
    public readonly int[] gScore;
    public readonly int[] cameFrom;
    public long[] heap;
    public readonly int[] rawPath;
    public readonly RawLeg[] outLegs;
    public bool outContinueArc;
    public int outLength;

    private ushort generation;

    public PathScratch(int numCells, int buckets) {
        var states = numCells * (buckets + 1);
        visitStamp = new ushort[states];
        closedStamp = new ushort[states];
        gScore = new int[states];
        cameFrom = new int[states];
        heap = new long[Math.Min(states, 16384)];
        rawPath = new int[numCells * 2];
        outLegs = new RawLeg[numCells];
    }

    public ushort NextGeneration() {
        generation += 1;
        if (generation == 0) {
            Array.Clear(visitStamp);
            Array.Clear(closedStamp);
            generation = 1;
        }

        return generation;
    }
}