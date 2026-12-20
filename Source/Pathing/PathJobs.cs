using System.Runtime.CompilerServices;
using UnityEngine;
using Waylith.Jobs;

namespace Axle.Pathing;

/// <summary>Grid-space cell offset in the horizontal map plane.</summary>
public readonly record struct CellOffset(int X, int Z);

/// <summary>Kind of motion primitive executed by <see cref="Vehicles.VehiclePathFollower"/>.</summary>
public enum VehicleStepKind : byte {
    RotateTo = 0,
    DriveTo = 1,
    ReverseTo = 2,
    ArcTo = 3,
}

/// <summary>
/// A single executable motion primitive in world XZ coordinates. Consecutive straight legs at a corner
/// can be smoothed into an <see cref="VehicleStepKind.ArcTo"/> step with C1 tangent continuity.
/// </summary>
public readonly struct VehicleStep {
    public readonly VehicleStepKind Kind;

    /// <summary>World XZ endpoint (for DriveTo/ReverseTo/ArcTo) or pivot center (for RotateTo).</summary>
    public readonly Vector2 Target;

    /// <summary>Heading in degrees: target heading for RotateTo, travel heading for Drive/Reverse, exit heading for ArcTo.</summary>
    public readonly float Heading;

    public readonly Vector2 ArcCenter;
    public readonly float ArcRadius;
    public readonly float StartHeading;

    /// <summary>Signed heading sweep in degrees along the arc: positive turns right (CW), negative turns left (CCW).</summary>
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

    /// <summary>Returns the remaining slice of this arc starting at <paramref name="progress"/> in [0, 1).</summary>
    public VehicleStep RemainingArc(float progress) {
        var remaining = Math.Clamp(1f - progress, 0f, 1f);
        var start = StartHeading + DeltaHeading * progress;
        var sweep = DeltaHeading * remaining;
        return Arc(Target, Heading, ArcCenter, ArcRadius, start, sweep);
    }

    /// <summary>Evaluates world XZ position and tangent heading (degrees) at fraction <paramref name="t"/> in [0, 1].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EvaluateArc(float t, out Vector2 pos, out float heading) {
        heading = StartHeading + DeltaHeading * t;
        var (s, c) = MathF.SinCos(float.DegreesToRadians(heading));
        var sign = DeltaHeading > 0f ? -1f : 1f;
        pos = new Vector2(ArcCenter.x + sign * c * ArcRadius, ArcCenter.y - sign * s * ArcRadius);
    }
}

/// <summary>A compressed geometric leg emitted by <see cref="FindPlanJob"/> before corner arc smoothing.</summary>
public readonly record struct RawLeg(int EndCell, bool Reverse, bool EndIsHub);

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

/// <summary>Marks each cell where all orientation buckets are statically clear (the 21-cell pivot space for 3x5).</summary>
public readonly struct BuildPivotGridJob(byte[] blocked, int buckets, byte[] canPivot) : IWaylithParallelForJob {
    public void Execute(int cell) {
        canPivot[cell] = VehicleNavigationGrid.ComputeCanPivot(blocked, cell, buckets);
    }
}

/// <summary>
/// Hybrid Lazy Theta* over a two-regime state space:
/// <list type="bullet">
///   <item><description><c>Hub(cell)</c> (<c>mode == buckets</c>): any cell whose pivot mask (21 cells for 3x5) is clear.
///   Heading-free; Lazy Theta* pulls edges directly to ancestors via continuous inset-OBB sweep to produce global
///   any-angle shortest paths.</description></item>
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
    uint generation) : IWaylithJob {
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
        scratch.outLength = -1;
        scratch.outContinueArc = false;
        var numCells = sizeX * sizeZ;
        if ((uint)startCell >= (uint)numCells || (uint)goalCell >= (uint)numCells) return;
        if (!CanGoalFit()) return;

        var buckets = grid.buckets;
        var statesPerCell = buckets + 1;
        var hubMode = buckets;
        var (goalZ, goalX) = Math.DivRem(goalCell, sizeX);

        var closedStamp = scratch.closedStamp;
        var gScore = scratch.gScore;
        var cameFrom = scratch.cameFrom;
        var heap = scratch.heap;

        var heapCount = 0;
        SeedStart(statesPerCell, hubMode, goalX, goalZ, ref heapCount);
        if (heapCount == 0) return;

        var goalState = -1;
        var iterations = 0;
        var maxIterations = numCells * statesPerCell * 2;

        while (heapCount > 0 && iterations++ <= maxIterations) {
            var key = Pop(heap, ref heapCount);
            var poppedF = (int)(key >> 32);
            var state = (int)(key & 0xFFFFFFFFL);
            if (closedStamp[state] == generation) continue;

            var (cell, mode) = Math.DivRem(state, statesPerCell);
            var h = Heuristic(cell, goalX, goalZ);
            if (poppedF != gScore[state] + h) continue;

            // Lazy Theta* vertex check: verify line-of-sight from a Hub ancestor only when popped.
            if (mode == hubMode) {
                var parent = cameFrom[state];
                if (parent >= 0 && parent % statesPerCell == hubMode) {
                    var parentCell = parent / statesPerCell;
                    if (!DriveClear(parentCell, cell)) {
                        if (!ReattachHub(state, cell, statesPerCell, hubMode, goalX, goalZ, ref heapCount)) {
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
                ExpandHub(state, cell, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
            } else {
                ExpandDir(state, cell, mode, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
            }
        }

        if (goalState < 0) return;
        Reconstruct(goalState, statesPerCell, hubMode);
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
        if (PivotFree(startCell)) {
            SeedState(startCell * statesPerCell + hubMode, RootParent, 0, startCell, goalX, goalZ, ref heapCount);
            return;
        }

        // When replanning mid-arc in a tight intersection, finishing the remaining verified arc slice is
        // always a legal, C1-continuous way back onto the search graph.
        if (hasActiveArc && (uint)activeArcEndCell < (uint)(sizeX * sizeZ)) {
            if (PivotFree(activeArcEndCell)) {
                SeedState(activeArcEndCell * statesPerCell + hubMode, EscapeArcParent, activeArcRemainingCost,
                    activeArcEndCell, goalX, goalZ, ref heapCount);
            } else if (RestFree(activeArcEndCell, activeArcEndBucket)) {
                SeedState(activeArcEndCell * statesPerCell + activeArcEndBucket, EscapeArcParent,
                    activeArcRemainingCost, activeArcEndCell, goalX, goalZ, ref heapCount);
            }
        }

        // If aligned on a corridor/garage axis and the static footprint fits, start directly in Dir mode.
        var bucketAngle = startBucket * (360f / grid.buckets);
        var arbitraryHeading = MathF.Abs(Mathf.DeltaAngle(startHeading, bucketAngle)) > 0.5f;
        if (!arbitraryHeading && RestFree(startCell, startBucket)) {
            SeedState(startCell * statesPerCell + startBucket, RootParent, 0, startCell, goalX, goalZ, ref heapCount);
        }

        // Probe straight along live heading (and reverse) from the exact continuous pose to escape
        // non-pivotable straightaways, plus a small local neighborhood scan so off-center poses never wedge.
        if (arbitraryHeading || heapCount == 0) {
            SeedEscapeRay(startHeading, false, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
            SeedEscapeRay(startHeading, true, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
            SeedLocalEscapes(statesPerCell, hubMode, goalX, goalZ, ref heapCount);
        }

        if (heapCount == 0 && RestFree(startCell, startBucket)) {
            SeedState(startCell * statesPerCell + startBucket, RootParent, 0, startCell, goalX, goalZ, ref heapCount);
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
                g, candidate, goalX, goalZ, ref heapCount);
            break;
        }
    }

    private void SeedLocalEscapes(int statesPerCell, int hubMode, int goalX, int goalZ, ref int heapCount) {
        var (startZ, startX) = Math.DivRem(startCell, sizeX);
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
                    SeedState(candidate * statesPerCell + hubMode, parent, baseCost, candidate, goalX, goalZ,
                        ref heapCount);
                    continue;
                }

                // Also allow sliding straight onto an adjacent corridor cell whose axis matches our live heading.
                if (Math.Abs(dx) > 1 || Math.Abs(dz) > 1) continue;
                var b = startBucket;
                if (RestFree(candidate, b) && MathF.Abs(Mathf.DeltaAngle(startHeading, b * bucketStep)) <= 25f &&
                    DriveClearFromPos(startPosX, startPosZ, tx, tz, b * bucketStep)) {
                    SeedState(candidate * statesPerCell + b, parent, baseCost, candidate, goalX, goalZ, ref heapCount);
                }
            }
        }
    }

    private void SeedState(int state, int parent, int g, int cell, int goalX, int goalZ, ref int heapCount) {
        if (scratch.visitStamp[state] == generation && g >= scratch.gScore[state]) return;

        scratch.visitStamp[state] = generation;
        scratch.gScore[state] = g;
        scratch.cameFrom[state] = parent;
        Push(scratch.heap, ref heapCount, Key(g + Heuristic(cell, goalX, goalZ), state));
    }

    /// <summary>
    /// Lazy Theta* fallback when an optimistic Hub ancestor loses line-of-sight: picks the cheapest
    /// already-closed neighbor with a verified edge and re-queues the state so heap order stays monotonic.
    /// </summary>
    private bool ReattachHub(int state, int cell, int statesPerCell, int hubMode, int goalX, int goalZ,
        ref int heapCount) {
        var (cz, cx) = Math.DivRem(cell, sizeX);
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

            // Closed Hub neighbor: verify with DriveClear directly so the next pop is guaranteed to pass.
            var nHub = nCell * statesPerCell + hubMode;
            if (closedStamp[nHub] == generation) {
                var candG = gScore[nHub] + step;
                if (candG < bestG && DriveClear(nCell, cell)) {
                    bestG = candG;
                    bestParent = nHub;
                }
            }

            // Closed Dir neighbor stepping forward into this Hub (moving along opp: nCell -> cell).
            var nDirFwd = nCell * statesPerCell + opp;
            if (closedStamp[nDirFwd] == generation) {
                var candG = gScore[nDirFwd] + step;
                if (candG < bestG && DriveStepFree(nCell, opp, forward: true)) {
                    bestG = candG;
                    bestParent = nDirFwd;
                }
            }

            // Closed Dir neighbor stepping backward into this Hub (nose faces dirIdx, reversing along opp).
            var nDirBack = nCell * statesPerCell + dirIdx;
            if (closedStamp[nDirBack] == generation) {
                var candG = gScore[nDirBack] + step + ReversePenalty;
                if (candG < bestG && DriveStepFree(nCell, dirIdx, forward: false)) {
                    bestG = candG;
                    bestParent = nDirBack;
                }
            }
        }

        if (bestParent < 0) return false;

        gScore[state] = bestG;
        scratch.cameFrom[state] = bestParent;
        Push(scratch.heap, ref heapCount, Key(bestG + Heuristic(cell, goalX, goalZ), state));
        return true;
    }

    private void ExpandHub(int state, int cell, int statesPerCell, int hubMode, int goalX, int goalZ,
        ref int heapCount) {
        var (cz, cx) = Math.DivRem(cell, sizeX);
        var buckets = grid.buckets;
        var halfBuckets = buckets / 2;

        // Lazy Theta* path-2 anchor: inherit the Hub ancestor when available so long open legs pull straight.
        var parent = scratch.cameFrom[state];
        var losParent = parent >= 0 && parent % statesPerCell == hubMode ? parent : state;
        var losParentCell = losParent / statesPerCell;
        var losParentG = scratch.gScore[losParent];
        var stateG = scratch.gScore[state];

        for (var dirIdx = 0; dirIdx < dirs.Length; dirIdx++) {
            var d = dirs[dirIdx];
            var nx = cx + d.X;
            var nz = cz + d.Z;
            if ((uint)nx >= (uint)sizeX || (uint)nz >= (uint)sizeZ) continue;

            var nCell = nx + nz * sizeX;

            if (PivotFree(nCell)) {
                if (!DriveStepFree(cell, dirIdx, forward: true)) continue;

                var nHub = nCell * statesPerCell + hubMode;
                var candG = losParentG + DistCost(losParentCell, nCell);
                Relax(ref heapCount, losParent, nHub, candG, nCell, goalX, goalZ);
                continue;
            }

            // Entering a narrow corridor or parking slot from a Hub: try forward, then backing in.
            var step = StepCost(d);
            if (DriveStepFree(cell, dirIdx, forward: true) && RestFree(nCell, dirIdx)) {
                Relax(ref heapCount, state, nCell * statesPerCell + dirIdx, stateG + step, nCell, goalX, goalZ);
            }

            var reverseHeading = (dirIdx + halfBuckets) % buckets;
            if (DriveStepFree(cell, reverseHeading, forward: false) && RestFree(nCell, reverseHeading)) {
                Relax(ref heapCount, state, nCell * statesPerCell + reverseHeading, stateG + step + ReversePenalty,
                    nCell, goalX, goalZ);
            }
        }
    }

    private void ExpandDir(int state, int cell, int heading, int statesPerCell, int hubMode, int goalX, int goalZ,
        ref int heapCount) {
        StepFromDir(state, cell, heading, forward: true, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
        StepFromDir(state, cell, heading, forward: false, statesPerCell, hubMode, goalX, goalZ, ref heapCount);
    }

    private void StepFromDir(int state, int cell, int heading, bool forward, int statesPerCell, int hubMode,
        int goalX, int goalZ, ref int heapCount) {
        if (!DriveStepFree(cell, heading, forward)) return;

        var d = dirs[heading];
        var stepX = forward ? d.X : -d.X;
        var stepZ = forward ? d.Z : -d.Z;
        var (cz, cx) = Math.DivRem(cell, sizeX);
        var nx = cx + stepX;
        var nz = cz + stepZ;
        if ((uint)nx >= (uint)sizeX || (uint)nz >= (uint)sizeZ) return;

        var nCell = nx + nz * sizeX;
        var step = StepCost(d) + (forward ? 0 : ReversePenalty);
        var g = scratch.gScore[state] + step;

        if (PivotFree(nCell)) {
            Relax(ref heapCount, state, nCell * statesPerCell + hubMode, g, nCell, goalX, goalZ);
        } else if (RestFree(nCell, heading)) {
            Relax(ref heapCount, state, nCell * statesPerCell + heading, g, nCell, goalX, goalZ);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Relax(ref int heapCount, int from, int to, int g, int cell, int goalX, int goalZ) {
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
        Push(scratch.heap, ref heapCount, Key(g + Heuristic(cell, goalX, goalZ), to));
    }

    /// <summary>True when the cell's 21-cell pivot space is free of terrain and parked vehicles.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool PivotFree(int cell) {
        if (grid.canPivot[cell] == 0) return false;
        if (!anyOccupied) return true;

        var (cz, cx) = Math.DivRem(cell, sizeX);
        foreach (var o in grid.pivotOffsets) {
            var x = cx + o.X;
            var z = cz + o.Z;
            if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) continue;
            if (occupied[x + z * sizeX] != 0) return false;
        }

        return true;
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
    private bool DriveStepFree(int cell, int heading, bool forward) {
        var move = heading * 2 + (forward ? 0 : 1);
        if (grid.driveBlocked[cell * grid.moves + move] != 0) return false;
        if (!anyOccupied) return true;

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
    /// increments, using the rotated OBB's tight AABB so each sample touches only the overlapping cells.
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

        // Fast-reject at the midpoint before walking every quarter-cell sample.
        if (!FootprintClearAt(ax + dx * 0.5f, az + dz * 0.5f, s, c, halfW, halfH, extX, extZ)) {
            return false;
        }

        var steps = Math.Max(1, (int)MathF.Ceiling(dist * 4f));
        for (var i = 1; i < steps; i++) {
            var t = i / (float)steps;
            if (!FootprintClearAt(ax + dx * t, az + dz * t, s, c, halfW, halfH, extX, extZ)) {
                return false;
            }
        }

        return true;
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
            if (!FootprintClearAt(ax + dx * t, az + dz * t, s, c, halfW, halfH, extX, extZ)) {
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
    private int DistCost(int cellA, int cellB) {
        var (az, ax) = Math.DivRem(cellA, sizeX);
        var (bz, bx) = Math.DivRem(cellB, sizeX);
        var dx = bx - ax;
        var dz = bz - az;
        return (int)MathF.Round(MathF.Sqrt(dx * dx + dz * dz) * CostScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Heuristic(int cell, int goalX, int goalZ) {
        var (cz, cx) = Math.DivRem(cell, sizeX);
        var dx = cx - goalX;
        var dz = cz - goalZ;
        return (int)MathF.Round(MathF.Sqrt(dx * dx + dz * dz) * CostScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Key(int f, int state) => ((long)f << 32) | (uint)state;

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

        // If the search continued from an active arc or escaped a non-pivotable cell, record that transition first.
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

/// <summary>
/// Reusable Hybrid Lazy Theta* working set, sized for <c>cells x (buckets + 1)</c> states. Generation stamps
/// stand in for clearing: a state belongs to the current search only when its stamp equals
/// <see cref="NextGeneration"/>'s value, so a request costs nothing proportional to map size.
/// </summary>
public sealed class PathScratch {
    public readonly uint[] visitStamp;
    public readonly uint[] closedStamp;
    public readonly int[] gScore;
    public readonly int[] cameFrom;
    public readonly long[] heap;
    public readonly int[] rawPath;
    public readonly RawLeg[] outLegs;
    public bool outContinueArc;
    public int outLength;

    private uint generation;

    public PathScratch(int numCells, int buckets) {
        var states = numCells * (buckets + 1);
        visitStamp = new uint[states];
        closedStamp = new uint[states];
        gScore = new int[states];
        cameFrom = new int[states];
        heap = new long[states * 2 + 64];
        rawPath = new int[states];
        outLegs = new RawLeg[numCells];
    }

    public uint NextGeneration() {
        generation += 1;

        if (generation == 0) {
            generation = 1;
        }

        return generation;
    }
}