using System.Runtime.InteropServices;
using JetBrains.Annotations;
using Unity.Collections;
using UnityEngine;
using Verse;
using Verse.AI;
using Waylith.Jobs;
using Waylith.Profiling;
using Axle.Vehicles;

namespace Axle.Pathing;

/// <summary>
/// Per-map pathing service. Runs Hybrid Lazy Theta* asynchronously on Waylith workers to produce
/// global any-angle shortest paths (with directional narrow-corridor/garage traversal), then smooths
/// eligible corners into circular arcs (<see cref="VehicleStepKind.ArcTo"/>) while always settling
/// stopped vehicles onto an 8-way resting heading.
/// </summary>
[UsedImplicitly]
public sealed class VehiclePathingManager(Map map) : MapComponent(map) {
    private readonly Dictionary<ThingDef, VehicleNavigationGrid> grids = new();
    private readonly List<PathRequest> pending = [];
    private readonly List<VehicleStep> deliveredSteps = [];
    private readonly List<Pawn> blockedPawns = [];
    private readonly List<IntVec3> footprintScratch = [];
    private readonly HashSet<int> claimScratch = [];
    private readonly HashSet<int> otherScratch = [];
    private readonly List<IntVec3> dirtyCells = [];
    private readonly HashSet<IntVec3> dirtyCellSet = [];
    private readonly List<Vehicle> vehicles = [];
    private readonly List<int> occupiedCells = [];
    private readonly List<int> occupiedPivotCells = [];
    private readonly Dictionary<Vehicle, ParkClaim> claims = new();
    private readonly Dictionary<Vehicle, ParkedFootprint> parked = new();

    private static readonly CellOffset[] Dirs = [
        new(0, 1),
        new(1, 1),
        new(1, 0),
        new(1, -1),
        new(0, -1),
        new(-1, -1),
        new(-1, 0),
        new(-1, 1),
    ];

    private const int SearchBuckets = 8;
    private const int FullRebuildThreshold = 1024;
    private const float MinArcRadius = 0.8f;

    /// <summary>Ignore sub-0.01 deg float drift when checking whether a parked footprint needs rebuilding.</summary>
    private const float HeadingTolerance = 0.01f;

    private PathScratch? asyncScratch;
    private int[] costSnapshot = [];
    private int[] fenceSnapshot = [];
    private byte[] occupied = [];
    private byte[] occupiedPivot = [];
    private byte[] parkedCount = [];
    private byte[] parkedSnapshot = [];
    private bool initialized;
    private bool snapshotsReady;
    private int activeHandle;
    private PathRequest activeRequest;
    private bool hasActive;
    private bool subscribed;

    public long TerrainRevision { get; private set; }

    public int ParkedRevision { get; private set; }

    private static ThingDef ParkedBlockerDef =>
        field ??= DefDatabase<ThingDef>.GetNamed("Axle_ParkedBlocker");

    /// <summary>
    /// Allocates buffers and subscribes to map events on first vehicle use so vehicle-free maps cost nothing.
    /// </summary>
    private void EnsureInitialized() {
        if (!initialized) {
            var numCells = map.cellIndices.NumGridCells;
            asyncScratch = new PathScratch(numCells, SearchBuckets);
            costSnapshot = new int[numCells];
            fenceSnapshot = new int[numCells];
            occupied = new byte[numCells];
            occupiedPivot = new byte[numCells];
            parkedCount = new byte[numCells];
            parkedSnapshot = new byte[numCells];
            initialized = true;
        }

        SubscribeEvents();
    }

    private void SubscribeEvents() {
        if (subscribed || map.events == null) return;

        map.events.PathCostRecalculate += OnCellChanged;
        map.events.BuildingSpawned += OnBuildingChanged;
        map.events.BuildingDespawned += OnBuildingChanged;
        subscribed = true;
    }

    public override void FinalizeInit() {
        if (!initialized && vehicles.Count == 0 && grids.Count == 0) return;

        EnsureInitialized();

        // Populate the parked layer (and its blockers) before baking, so stopped vehicles are not
        // baked into the terrain grids as permanent walls.
        SyncParked();

        // Loaded things spawn before Map.FinalizeInit recalculates path costs, so a grid baked
        // during load may predate the live path grid. Refresh snapshots and rebuild now that costs are populated.
        RebuildSnapshots();
        foreach (var grid in grids.Values) {
            grid.Rebuild(map.Size.x, map.Size.z, costSnapshot, fenceSnapshot, parkedCount);
        }
    }

    private void OnCellChanged(IntVec3 cell) => MarkDirty(cell);

    private void OnBuildingChanged(Building building) => MarkDirty(building.OccupiedRect());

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

    public void Precache(ThingDef def, VehicleProperties props) => EnsureGrid(def, props);

    public void Register(Vehicle vehicle) {
        EnsureInitialized();
        if (!vehicles.Contains(vehicle)) {
            vehicles.Add(vehicle);
        }
    }

    public void Unregister(Vehicle vehicle) {
        vehicles.Remove(vehicle);

        if (parked.TryGetValue(vehicle, out var footprint)) {
            if (initialized) {
                Unmark(footprint);
            }

            parked.Remove(vehicle);
        }

        DespawnBlockers(vehicle);
    }

    public bool CanPark(Vehicle vehicle, IntVec3 cell, int bucket) {
        if (!CanFit(vehicle, cell, bucket)) return false;

        var step = 360f / Math.Max(1, vehicle.props.orientationBuckets);
        FootprintIndices(vehicle.def.size, bucket * step, cell, claimScratch);

        foreach (var v in vehicles) {
            if (v == vehicle || !v.Spawned || !v.follower.Moving) continue;
            foreach (var c in v.OccupiedRect()) {
                if (c.InBounds(map) && claimScratch.Contains(map.cellIndices.CellToIndex(c))) return false;
            }
        }

        foreach (var (other, claim) in claims) {
            if (other == vehicle || !other.Spawned) continue;
            var otherStep = 360f / Math.Max(1, other.props.orientationBuckets);
            FootprintIndices(other.def.size, claim.Bucket * otherStep, claim.Cell, otherScratch);
            if (claimScratch.Overlaps(otherScratch)) return false;
        }

        return true;
    }

    public void ClaimPark(Vehicle vehicle, IntVec3 cell, int bucket) {
        claims[vehicle] = new ParkClaim(cell, bucket);
    }

    public void ReleasePark(Vehicle vehicle) {
        claims.Remove(vehicle);
    }

    /// <summary>
    /// Plans vehicle-vs-vehicle encounters up front: for the freshly committed route of
    /// <paramref name="vehicle"/>, every crossing with an already-committed route is resolved
    /// geometrically (the later arrival yields) by giving the yielder a wait point.
    /// </summary>
    private void ScheduleRoute(Vehicle vehicle) {
        var mySteps = vehicle.follower.Steps;
        if (mySteps.Count == 0) return;

        var myStart = new Vector2(vehicle.follower.Position.x, vehicle.follower.Position.z);
        foreach (var other in vehicles) {
            if (other == vehicle || !other.Spawned) continue;
            var theirSteps = other.follower.Steps;
            if (theirSteps.Count == 0) continue;

            var theirStart = new Vector2(other.follower.Position.x, other.follower.Position.z);
            if (!FirstCrossing(myStart, mySteps, vehicle.follower.PathIndex, theirStart, theirSteps,
                    other.follower.PathIndex, out var point)) continue;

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
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private static bool FirstCrossing(Vector2 myStart, IReadOnlyList<VehicleStep> mine, int myFrom,
        Vector2 theirStart, IReadOnlyList<VehicleStep> theirs, int theirFrom, out Vector2 point) {
        point = default;
        var a0 = myStart;
        for (var i = myFrom; i < mine.Count; i++) {
            var myStep = mine[i];
            if (myStep.Kind == VehicleStepKind.RotateTo) continue;

            var a1 = myStep.Target;
            var b0 = theirStart;
            for (var j = theirFrom; j < theirs.Count; j++) {
                var theirStep = theirs[j];
                if (theirStep.Kind == VehicleStepKind.RotateTo) continue;

                var b1 = theirStep.Target;
                if (SegmentsCross(a0, a1, b0, b1, out point)) return true;
                b0 = b1;
            }

            a0 = a1;
        }

        return false;
    }

    private static bool SegmentsCross(Vector2 a0, Vector2 a1, Vector2 b0, Vector2 b1, out Vector2 point) {
        point = default;
        var rx = a1.x - a0.x;
        var rz = a1.y - a0.y;
        var sx = b1.x - b0.x;
        var sz = b1.y - b0.y;
        var qx = b0.x - a0.x;
        var qz = b0.y - a0.y;
        var denom = rx * sz - rz * sx;

        if (MathF.Abs(denom) < 1e-6f) {
            // Parallel: a conflict only when collinear, facing opposite ways (head-on), and overlapping.
            if (MathF.Abs(qx * rz - qz * rx) > 1e-3f) return false;
            if (rx * sx + rz * sz >= 0f) return false;

            var rr = rx * rx + rz * rz;
            if (rr < 1e-6f) return false;
            var t0 = (qx * rx + qz * rz) / rr;
            var t1 = ((b1.x - a0.x) * rx + (b1.y - a0.y) * rz) / rr;
            var (lo, hi) = t0 < t1 ? (t0, t1) : (t1, t0);
            if (lo > 1f || hi < 0f) return false;

            var mid = Math.Clamp((lo + hi) * 0.5f, 0f, 1f);
            point = new Vector2(a0.x + rx * mid, a0.y + rz * mid);
            return true;
        }

        var t = (qx * sz - qz * sx) / denom;
        var u = (qx * rz - qz * rx) / denom;
        if (t < 0f || t > 1f || u < 0f || u > 1f) return false;

        point = new Vector2(a0.x + rx * t, a0.y + rz * t);
        return true;
    }

    private void BuildOccupied(Vehicle exclude, VehicleNavigationGrid grid) {
        foreach (var idx in CollectionsMarshal.AsSpan(occupiedCells)) {
            occupied[idx] = 0;
        }

        occupiedCells.Clear();

        foreach (var idx in CollectionsMarshal.AsSpan(occupiedPivotCells)) {
            occupiedPivot[idx] = 0;
        }

        occupiedPivotCells.Clear();

        var sizeX = map.Size.x;
        var sizeZ = map.Size.z;
        var pivotOffsets = grid.pivotOffsets;

        foreach (var (key, footprint) in parked) {
            if (key == exclude) continue;

            foreach (var offset in CollectionsMarshal.AsSpan(footprint.cells)) {
                var c = footprint.cell + offset;
                if (!c.InBounds(map)) continue;
                var idx = map.cellIndices.CellToIndex(c);
                if (occupied[idx] != 0) continue;
                occupied[idx] = 1;
                occupiedCells.Add(idx);

                foreach (var po in pivotOffsets) {
                    var ax = c.x - po.X;
                    var az = c.z - po.Z;
                    if ((uint)ax >= (uint)sizeX || (uint)az >= (uint)sizeZ) continue;
                    var aIdx = ax + az * sizeX;
                    if (occupiedPivot[aIdx] != 0) continue;
                    occupiedPivot[aIdx] = 1;
                    occupiedPivotCells.Add(aIdx);
                }
            }
        }
    }

    public void RequestPath(VehiclePathFollower follower, Vehicle vehicle, IntVec3 goal, int goalHeading = -1) {
        EnsureInitialized();
        var request = new PathRequest {
            follower = follower,
            vehicle = vehicle,
            goal = goal,
            goalHeading = goalHeading,
        };

        // Keep only the latest pending order per vehicle so rapid right-clicking never builds a stale backlog.
        for (var i = 0; i < pending.Count; i++) {
            if (pending[i].follower != follower) continue;
            pending[i] = request;
            return;
        }

        pending.Add(request);
    }

    public override void MapComponentTick() {
        if (!initialized) return;

        using (FrameProfiler.Scope("Axle.Pathing.Tick")) {
            SyncParked();

            if (hasActive && WaylithJobRuntime.IsCompleted(activeHandle)) {
                WaylithJobRuntime.Complete(activeHandle);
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
    }

    private void FlushDirty() {
        if (dirtyCells.Count > FullRebuildThreshold) {
            RebuildAll();
        } else {
            UpdateSnapshotCells();
            foreach (var grid in grids.Values) {
                grid.RecalculateCells(map.Size.x, map.Size.z, dirtyCells, costSnapshot, fenceSnapshot, parkedCount);
            }
        }

        dirtyCells.Clear();
        dirtyCellSet.Clear();
        TerrainRevision += 1;
    }

    private void UpdateSnapshotCells() {
        var pathGrid = map.pathing.Normal.pathGrid.Grid_Unsafe;
        var fenceGrid = map.pathing.FenceBlocked.pathGrid.Grid_Unsafe;
        foreach (var cell in CollectionsMarshal.AsSpan(dirtyCells)) {
            var idx = map.cellIndices.CellToIndex(cell);
            costSnapshot[idx] = pathGrid[idx];
            fenceSnapshot[idx] = fenceGrid[idx];
        }
    }

    private void StartNext() {
        var request = pending[0];
        pending.RemoveAt(0);
        var vehicle = request.vehicle;
        if (vehicle is not { Spawned: true } || vehicle.Map != map) return;
        if (!request.follower.MatchesPending(request.goal)) return;

        var startCell = vehicle.Position;
        if (!CanRegionReach(vehicle, startCell, request.goal)) {
            deliveredSteps.Clear();
            request.follower.OnPlanFound(request.goal, deliveredSteps, found: false, TerrainRevision, ParkedRevision);
            return;
        }

        var grid = EnsureGrid(vehicle.def, vehicle.props);
        BuildOccupied(vehicle, grid);
        parkedCount.AsSpan().CopyTo(parkedSnapshot);
        var generation = asyncScratch!.NextGeneration();
        var startPos = request.follower.Position;
        var startHeading = request.follower.Heading;
        var startBucket = HeadingToBucket(startHeading, grid.buckets);

        var hasActiveArc = request.follower.TryGetActiveArc(out var activeArc, out var activeArcProgress);
        var activeArcEndCell = 0;
        var activeArcEndBucket = 0;
        var activeArcRemainingCost = 0;
        if (hasActiveArc) {
            var endInt = new IntVec3((int)MathF.Floor(activeArc.Target.x), 0, (int)MathF.Floor(activeArc.Target.y));
            if (endInt.InBounds(map)) {
                activeArcEndCell = map.cellIndices.CellToIndex(endInt);
                activeArcEndBucket = HeadingToBucket(activeArc.Heading, grid.buckets);
                activeArcRemainingCost =
                    (int)MathF.Round(activeArc.ArcLength * Math.Clamp(1f - activeArcProgress, 0f, 1f) * 1000f);
            } else {
                hasActiveArc = false;
            }
        }

        var job = new FindPlanJob(
            grid,
            Dirs,
            costSnapshot,
            fenceSnapshot,
            occupied,
            occupiedPivot,
            parkedSnapshot,
            occupiedCells.Count > 0,
            map.Size.x,
            map.Size.z,
            map.cellIndices.CellToIndex(startCell),
            startPos.x,
            startPos.z,
            startHeading,
            startBucket,
            hasActiveArc,
            activeArcEndCell,
            activeArcEndBucket,
            activeArcRemainingCost,
            map.cellIndices.CellToIndex(request.goal),
            request.goalHeading,
            asyncScratch,
            generation);
        activeHandle = WaylithJobRuntime.Schedule(job);
        request.startCell = startCell;
        request.hasActiveArc = hasActiveArc;
        request.activeArc = activeArc;
        request.terrainRevision = TerrainRevision;
        request.parkedRevision = ParkedRevision;
        activeRequest = request;
        hasActive = true;
    }

    /// <summary>
    /// O(1) vanilla region-graph pre-check: rejects goals in sealed rooms or unreachable islands
    /// immediately before scheduling the full vehicle A* search.
    /// </summary>
    private bool CanRegionReach(Vehicle vehicle, IntVec3 startCell, IntVec3 goal) {
        if (!goal.InBounds(map)) return false;
        if (startCell == goal) return true;

        var isParked = parked.TryGetValue(vehicle, out var own) && own.cells.Count > 0;
        if (isParked && Owns(own!, goal)) return true;

        var reachability = map.reachability;
        if (reachability == null) return true;

        var parms = TraverseParms.For(TraverseMode.PassDoors);
        if (!isParked) {
            return !startCell.Walkable(map) || reachability.CanReach(startCell, goal, PathEndMode.OnCell, parms);
        }

        // Parked vehicles spawn impassable Axle_ParkedBlocker walls on their footprint, so startCell has no Region.
        // Test reachability from any walkable cell on the 1-cell border ring around the parked footprint.
        otherScratch.Clear();
        foreach (var offset in CollectionsMarshal.AsSpan(own!.cells)) {
            var c = own.cell + offset;
            foreach (var dir in GenAdj.CardinalDirections) {
                var n = c + dir;
                if (!n.InBounds(map)) continue;
                var idx = map.cellIndices.CellToIndex(n);
                if (!otherScratch.Add(idx)) continue;
                if (Owns(own, n) || !n.Walkable(map)) continue;
                if (reachability.CanReach(n, goal, PathEndMode.OnCell, parms)) return true;
            }
        }

        return false;
    }

    private void DeliverActive() {
        if (!activeRequest.follower.MatchesPending(activeRequest.goal)) {
            activeRequest = default;
            return;
        }

        var length = asyncScratch!.outLength;
        var found = length >= 0;
        deliveredSteps.Clear();

        if (found && activeRequest.vehicle is { Spawned: true }) {
            var curPos = CellCenter(activeRequest.startCell);
            var curHeading = activeRequest.follower.Heading;
            var continuedArc = false;

            if (asyncScratch.outContinueArc && activeRequest.hasActiveArc) {
                // Only emit the remaining arc slice if the follower is still on that exact arc; if it already
                // finished the arc while the job was in flight, avoid replaying the tail backwards.
                if (activeRequest.follower.TryGetActiveArc(out var liveArc, out var liveProgress) &&
                    liveArc.ArcCenter == activeRequest.activeArc.ArcCenter &&
                    liveArc.Target == activeRequest.activeArc.Target) {
                    var remainingArc = liveArc.RemainingArc(liveProgress);
                    if (remainingArc.ArcLength > 0.02f) {
                        deliveredSteps.Add(remainingArc);
                    }

                    curPos = liveArc.Target;
                    curHeading = liveArc.Heading;
                    continuedArc = true;
                } else {
                    curPos = activeRequest.activeArc.Target;
                }
            }

            EmitSteps(activeRequest.vehicle, curPos, curHeading, continuedArc,
                activeRequest.goal, activeRequest.goalHeading, asyncScratch.outLegs.AsSpan(0, length), deliveredSteps);
        }

        activeRequest.follower.OnPlanFound(activeRequest.goal, deliveredSteps, found, activeRequest.terrainRevision,
            activeRequest.parkedRevision);
        if (found && activeRequest.vehicle is { Spawned: true } && deliveredSteps.Count > 0) {
            ScheduleRoute(activeRequest.vehicle);
        }

        activeRequest = default;
    }

    /// <summary>
    /// Converts compressed geometric legs from Hybrid Lazy Theta* into executable motion primitives:
    /// consecutive forward legs at a Hub corner are rounded into inscribed circular arcs when the
    /// inset-OBB sweep clears, falling back cleanly to an in-place <see cref="VehicleStepKind.RotateTo"/>.
    /// Every completed route settles onto an 8-way resting heading.
    /// </summary>
    private void EmitSteps(Vehicle vehicle, Vector2 startPos, float curHeading, bool continuedArc,
        IntVec3 goalCell, int goalHeading, ReadOnlySpan<RawLeg> legs, List<VehicleStep> steps) {
        using (FrameProfiler.Scope("Axle.Pathing.EmitSteps")) {
            var buckets = Math.Max(1, vehicle.props.orientationBuckets);
            var bucketStep = 360f / buckets;
            var livePos = continuedArc
                ? startPos
                : new Vector2(vehicle.follower.Position.x, vehicle.follower.Position.z);
            var curPos = startPos;

            for (var k = 0; k < legs.Length; k++) {
                var leg = legs[k];
                var legStart = k == 0 ? startPos : CellCenter(map.cellIndices.IndexToCell(legs[k - 1].EndCell));
                var legEnd = CellCenter(map.cellIndices.IndexToCell(leg.EndCell));
                var legHeading = LegHeading(legStart, legEnd, leg.Reverse);

                if (k < legs.Length - 1 && !leg.Reverse && !legs[k + 1].Reverse && leg.EndIsHub) {
                    var nextEnd = CellCenter(map.cellIndices.IndexToCell(legs[k + 1].EndCell));
                    var nextHeading = LegHeading(legEnd, nextEnd, false);
                    var deltaDeg = Mathf.DeltaAngle(legHeading, nextHeading);

                    if (MathF.Abs(deltaDeg) is >= 2f and <= 155f) {
                        var availIn = Vector2.Distance(curPos, legEnd);
                        var availOut = k + 1 < legs.Length - 1
                            ? Vector2.Distance(legEnd, nextEnd) * 0.5f
                            : Vector2.Distance(legEnd, nextEnd);

                        if (TryBuildFillet(vehicle, legEnd, legHeading, nextHeading, deltaDeg, availIn, availOut,
                                out var t1, out var arc)) {
                            EmitRotateIfNeeded(vehicle, curPos, ref curHeading, legHeading, steps);

                            var leadDist = k == 0 ? Vector2.Distance(livePos, t1) : Vector2.Distance(curPos, t1);
                            if (leadDist > 0.05f) {
                                steps.Add(VehicleStep.Drive(t1, legHeading));
                            }

                            steps.Add(arc);
                            curPos = arc.Target;
                            curHeading = nextHeading;
                            continue;
                        }
                    }
                }

                EmitRotateIfNeeded(vehicle, curPos, ref curHeading, legHeading, steps);

                var moveDist = k == 0 ? Vector2.Distance(livePos, legEnd) : Vector2.Distance(curPos, legEnd);
                if (moveDist > 0.01f) {
                    steps.Add(leg.Reverse
                        ? VehicleStep.Reverse(legEnd, legHeading)
                        : VehicleStep.Drive(legEnd, legHeading));
                    curPos = legEnd;
                }
            }

            // Always settle onto an 8-way resting pose (explicit park heading, or nearest valid bucket for moves)
            // so stopped footprints and cover cells stay predictable for players and pawns.
            var finalAngle = goalHeading >= 0
                ? goalHeading * bucketStep
                : HeadingToBucket(curHeading, buckets) * bucketStep;
            if (MathF.Abs(Mathf.DeltaAngle(curHeading, finalAngle)) > 0.5f && IsPivotFree(vehicle, goalCell)) {
                steps.Add(VehicleStep.Rotate(curPos, finalAngle));
            }
        }
    }

    private void EmitRotateIfNeeded(Vehicle vehicle, Vector2 at, ref float curHeading, float targetHeading,
        List<VehicleStep> steps) {
        if (MathF.Abs(Mathf.DeltaAngle(curHeading, targetHeading)) <= 0.5f) return;

        var cell = new IntVec3((int)MathF.Floor(at.x), 0, (int)MathF.Floor(at.y));
        if (!IsPivotFree(vehicle, cell)) return;

        steps.Add(VehicleStep.Rotate(at, targetHeading));
        curHeading = targetHeading;
    }

    private bool TryBuildFillet(Vehicle vehicle, Vector2 corner, float hIn, float hOut, float deltaDeg,
        float availIn, float availOut, out Vector2 t1, out VehicleStep arc) {
        t1 = default;
        arc = default;

        var preferredRadius = vehicle.props.turnRadius;
        if (preferredRadius < MinArcRadius) return false;

        var tanHalf = MathF.Tan(float.DegreesToRadians(MathF.Abs(deltaDeg)) * 0.5f);
        if (tanHalf < 1e-4f) return false;

        var maxSetback = MathF.Min(availIn, availOut);
        var maxRadius = MathF.Min(preferredRadius, maxSetback / tanHalf);
        if (maxRadius < MinArcRadius) return false;

        var (sIn, cIn) = MathF.SinCos(float.DegreesToRadians(hIn));
        var (sOut, cOut) = MathF.SinCos(float.DegreesToRadians(hOut));
        var uIn = new Vector2(sIn, cIn);
        var uOut = new Vector2(sOut, cOut);
        var centerNormal = deltaDeg > 0f ? new Vector2(cIn, -sIn) : new Vector2(-cIn, sIn);

        ReadOnlySpan<float> scales = [1f, 0.7f, 0.45f];
        foreach (var scale in scales) {
            var radius = maxRadius * scale;
            if (radius < MinArcRadius) continue;

            var setback = radius * tanHalf;
            var start = corner - uIn * setback;
            var end = corner + uOut * setback;
            var center = start + centerNormal * radius;
            var candidate = VehicleStep.Arc(end, hOut, center, radius, hIn, deltaDeg);
            if (!ValidateArc(vehicle, candidate)) continue;

            t1 = start;
            arc = candidate;
            return true;
        }

        return false;
    }

    private static Vector2 CellCenter(IntVec3 cell) => new(cell.x + 0.5f, cell.z + 0.5f);

    private static float LegHeading(Vector2 from, Vector2 to, bool reverse) {
        var angle = Mathf.Repeat(float.RadiansToDegrees(MathF.Atan2(to.x - from.x, to.y - from.y)), 360f);
        return reverse ? Mathf.Repeat(angle + 180f, 360f) : angle;
    }

    private VehicleNavigationGrid EnsureGrid(ThingDef def, VehicleProperties props) {
        EnsureInitialized();
        if (grids.TryGetValue(def, out var grid)) {
            return grid;
        }

        if (!snapshotsReady) {
            RebuildSnapshots();
        }

        grid = new VehicleNavigationGrid(def, props.orientationBuckets);
        grid.Build(map.Size.x, map.Size.z, costSnapshot, fenceSnapshot, parkedCount);
        grids[def] = grid;

        return grid;
    }

    private void RebuildAll() {
        RebuildSnapshots();
        foreach (var grid in grids.Values) {
            grid.Rebuild(map.Size.x, map.Size.z, costSnapshot, fenceSnapshot, parkedCount);
        }
    }

    private void RebuildSnapshots() {
        NativeArray<int>.Copy(map.pathing.Normal.pathGrid.Grid_Unsafe, costSnapshot);
        NativeArray<int>.Copy(map.pathing.FenceBlocked.pathGrid.Grid_Unsafe, fenceSnapshot);
        snapshotsReady = true;
    }

    public bool IsPivotFree(Vehicle vehicle, IntVec3 cell) {
        if (!cell.InBounds(map)) return false;
        if (!grids.TryGetValue(vehicle.def, out var grid)) return true;

        var idx = map.cellIndices.CellToIndex(cell);
        if (grid.canPivot[idx] == 0) return false;

        foreach (var o in grid.pivotOffsets) {
            if (ParkedAt(vehicle, new IntVec3(cell.x + o.X, 0, cell.z + o.Z))) return false;
        }

        return true;
    }

    private bool CanFit(Vehicle vehicle, IntVec3 cell, int bucket) {
        if (!cell.InBounds(map)) return false;

        var buckets = Math.Max(1, vehicle.props.orientationBuckets);
        bucket = (bucket % buckets + buckets) % buckets;

        if (grids.TryGetValue(vehicle.def, out var grid)) {
            var n = grid.buckets;
            if (grid.blocked[map.cellIndices.CellToIndex(cell) * n + bucket] != 0) return false;
        }

        footprintScratch.Clear();
        OrientedFootprint(vehicle.def.size, bucket * (360f / buckets), footprintScratch);
        foreach (var offset in CollectionsMarshal.AsSpan(footprintScratch)) {
            if (ParkedAt(vehicle, cell + offset)) return false;
        }

        return true;
    }

    private void FootprintIndices(IntVec2 size, float heading, IntVec3 cell, HashSet<int> into) {
        into.Clear();
        footprintScratch.Clear();
        OrientedFootprint(size, heading, footprintScratch);
        foreach (var offset in CollectionsMarshal.AsSpan(footprintScratch)) {
            var c = cell + offset;
            if (c.InBounds(map)) into.Add(map.cellIndices.CellToIndex(c));
        }
    }

    /// <summary>
    /// Parked vehicles never overlap each other, so skipping <paramref name="exclude"/>'s own footprint is safe.
    /// </summary>
    private bool ParkedAt(Vehicle exclude, IntVec3 cell) {
        if (!initialized || !cell.InBounds(map)) return false;
        if (parkedCount[map.cellIndices.CellToIndex(cell)] == 0) return false;

        return !parked.TryGetValue(exclude, out var own) || !Owns(own, cell);
    }

    private static bool Owns(ParkedFootprint footprint, IntVec3 cell) {
        foreach (var offset in CollectionsMarshal.AsSpan(footprint.cells)) {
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
        var changed = false;
        foreach (var v in vehicles) {
            var isParked = v is { Spawned: true, follower.Moving: false };
            parked.TryGetValue(v, out var footprint);

            if (!isParked) {
                if (footprint != null) {
                    Unmark(footprint);
                    parked.Remove(v);
                    changed = true;
                }

                if (v.parkedBlockers.Count > 0) {
                    DespawnBlockers(v);
                }

                continue;
            }

            if (footprint != null && footprint.cell == v.Position
                                  && MathF.Abs(Mathf.DeltaAngle(footprint.heading, v.follower.Heading)) <
                                  HeadingTolerance) {
                continue;
            }

            if (footprint == null) {
                footprint = new ParkedFootprint();
                parked[v] = footprint;
            } else {
                Unmark(footprint);
                DespawnBlockers(v);
            }

            footprint.cell = v.Position;
            footprint.heading = v.follower.Heading;
            Mark(footprint, v.def.size);
            if (v.parkedBlockers.Count == 0) {
                SpawnBlockers(v, footprint);
            }

            changed = true;
        }

        if (changed) {
            ParkedRevision += 1;
        }
    }

    /// <summary>
    /// Spawns invisible impassable blockers over a stopped vehicle's footprint so pawns cannot stand
    /// under it and path around it. Cover and projectile interception come from the vehicle itself.
    /// </summary>
    private void SpawnBlockers(Vehicle vehicle, ParkedFootprint footprint) {
        foreach (var offset in footprint.cells) {
            var cell = footprint.cell + offset;
            if (!cell.InBounds(map)) continue;

            // Place it by hand rather than GenSpawn.Spawn: spawning an impassable thing would wipe
            // items on the cell, and a vehicle may well park over dropped loot.
            var blocker = ThingMaker.MakeThing(ParkedBlockerDef);
            blocker.Rotation = Rot4.North;
            blocker.Position = cell;
            blocker.SpawnSetup(map, respawningAfterLoad: false);
            vehicle.parkedBlockers.Add(blocker);
        }

        // Nudge anyone the vehicle has just parked on, and only once every blocker is in place. Recovering a
        // pawn moves it, which edits the thing list of the cell it was standing on, so the cells are walked
        // first and the pawns moved afterwards; doing it per cell would also shove a pawn into a cell that is
        // not blocked yet and shove it again on the next pass.
        blockedPawns.Clear();
        foreach (var offset in footprint.cells) {
            var cell = footprint.cell + offset;
            if (!cell.InBounds(map)) continue;

            foreach (var thing in cell.GetThingList(map)) {
                // One creature can cover several cells, and must only be recovered once.
                if (thing is Pawn pawn && !blockedPawns.Contains(pawn)) {
                    blockedPawns.Add(pawn);
                }
            }
        }

        foreach (var pawn in blockedPawns) {
            pawn.pather.TryRecoverFromUnwalkablePosition(error: false);
        }

        blockedPawns.Clear();
    }

    private static void DespawnBlockers(Vehicle vehicle) {
        foreach (var blocker in vehicle.parkedBlockers) {
            if (blocker is { Spawned: true }) {
                blocker.DeSpawn();
            }
        }

        vehicle.parkedBlockers.Clear();
    }

    private void Mark(ParkedFootprint footprint, IntVec2 size) {
        footprint.cells.Clear();
        OrientedFootprint(size, footprint.heading, footprint.cells);
        foreach (var offset in CollectionsMarshal.AsSpan(footprint.cells)) {
            var c = footprint.cell + offset;
            if (!c.InBounds(map)) continue;
            var idx = map.cellIndices.CellToIndex(c);
            parkedCount[idx] = (byte)(parkedCount[idx] + 1);
        }
    }

    private void Unmark(ParkedFootprint footprint) {
        foreach (var offset in CollectionsMarshal.AsSpan(footprint.cells)) {
            var c = footprint.cell + offset;
            if (!c.InBounds(map)) continue;
            var idx = map.cellIndices.CellToIndex(c);
            parkedCount[idx] = (byte)(parkedCount[idx] - 1);
        }
    }

    private static void OrientedFootprint(IntVec2 size, float heading, List<IntVec3> into) {
        var halfW = size.x * 0.5f - VehicleNavigationGrid.BodyInset;
        var halfH = size.z * 0.5f - VehicleNavigationGrid.BodyInset;
        var r = (int)MathF.Ceiling(MathF.Sqrt(halfW * halfW + halfH * halfH)) + 1;
        var (s, c) = MathF.SinCos(float.DegreesToRadians(heading));

        for (var dx = -r; dx <= r; dx++) {
            for (var dz = -r; dz <= r; dz++) {
                var u = dx * c - dz * s;
                var v = dx * s + dz * c;
                if (MathF.Abs(u) <= halfW && MathF.Abs(v) <= halfH) {
                    into.Add(new IntVec3(dx, 0, dz));
                }
            }
        }
    }

    private static int HeadingToBucket(float heading, int buckets) {
        var b = (int)MathF.Round(heading / (360f / buckets));
        return (b % buckets + buckets) % buckets;
    }

    public bool ValidateDrive(Vehicle vehicle, Vector2 from, Vector2 to, float heading) {
        var dx = to.x - from.x;
        var dz = to.y - from.y;
        var dist = MathF.Sqrt(dx * dx + dz * dz);
        var (s, c) = MathF.SinCos(float.DegreesToRadians(heading));
        var steps = Math.Max(1, (int)MathF.Ceiling(dist * 4f));
        for (var i = 0; i <= steps; i++) {
            var t = i / (float)steps;
            if (!FootprintClear(vehicle, s, c, from.x + dx * t, from.y + dz * t)) return false;
        }

        return true;
    }

    public bool ValidateArc(Vehicle vehicle, in VehicleStep arc, float startT = 0f) {
        var remaining = Math.Clamp(1f - startT, 0f, 1f);
        var arcLen = arc.ArcLength * remaining;
        var steps = Math.Max(2, (int)MathF.Ceiling(arcLen * 4f));
        for (var i = 0; i <= steps; i++) {
            var t = startT + remaining * (i / (float)steps);
            arc.EvaluateArc(t, out var p, out var h);
            var (s, c) = MathF.SinCos(float.DegreesToRadians(h));
            if (!FootprintClear(vehicle, s, c, p.x, p.y)) return false;
        }

        return true;
    }

    public bool ValidateRotate(Vehicle vehicle, IntVec3 cell, float fromHeading, float toHeading) =>
        MathF.Abs(Mathf.DeltaAngle(fromHeading, toHeading)) < 0.01f || IsPivotFree(vehicle, cell);

    private bool FootprintClear(Vehicle vehicle, float s, float c, float cx, float cz) {
        var halfW = vehicle.def.size.x * 0.5f - VehicleNavigationGrid.BodyInset;
        var halfH = vehicle.def.size.z * 0.5f - VehicleNavigationGrid.BodyInset;
        var extX = MathF.Abs(c) * halfW + MathF.Abs(s) * halfH;
        var extZ = MathF.Abs(s) * halfW + MathF.Abs(c) * halfH;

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

                var cell = new IntVec3(x, 0, z);
                if (!TerrainClear(cell) || ParkedAt(vehicle, cell)) return false;
            }
        }

        return true;
    }

    private bool TerrainClear(IntVec3 cell) {
        if (!cell.InBounds(map)) return false;

        var idx = map.cellIndices.CellToIndex(cell);
        // A stopped vehicle's blocker reads as impassable in the path grid; vehicle pathing tracks it
        // separately in the parked layer so a vehicle can ignore its own blockers.
        if (initialized && parkedCount[idx] != 0) return true;

        return map.pathing.Normal.pathGrid.WalkableFast(idx) &&
               map.pathing.FenceBlocked.pathGrid.WalkableFast(idx);
    }

    public override void MapRemoved() {
        if (hasActive) {
            WaylithJobRuntime.Complete(activeHandle);
            hasActive = false;
        }

        if (subscribed) {
            map.events.PathCostRecalculate -= OnCellChanged;
            map.events.BuildingSpawned -= OnBuildingChanged;
            map.events.BuildingDespawned -= OnBuildingChanged;
            subscribed = false;
        }

        grids.Clear();
        pending.Clear();
        dirtyCells.Clear();
        dirtyCellSet.Clear();
        vehicles.Clear();
        occupiedCells.Clear();
        occupiedPivotCells.Clear();
        claims.Clear();
        parked.Clear();
        asyncScratch = null;
        costSnapshot = [];
        fenceSnapshot = [];
        occupied = [];
        occupiedPivot = [];
        parkedCount = [];
        parkedSnapshot = [];
        initialized = false;
        snapshotsReady = false;
    }
}

public struct PathRequest {
    public VehiclePathFollower follower;
    public Vehicle vehicle;
    public IntVec3 startCell;
    public IntVec3 goal;
    public int goalHeading;
    public bool hasActiveArc;
    public VehicleStep activeArc;
    public long terrainRevision;
    public int parkedRevision;
}

public readonly record struct ParkClaim(IntVec3 Cell, int Bucket);

public sealed class ParkedFootprint {
    public IntVec3 cell;
    public float heading;
    public readonly List<IntVec3> cells = [];
}