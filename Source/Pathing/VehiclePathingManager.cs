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
/// Reachability is decided only by the eight-way motion search: the arbitrary-angle shortcut is an
/// optimiser over an existing route and never grants access to a cell that search could not reach.
/// </summary>
[UsedImplicitly]
public sealed class VehiclePathingManager(Map map) : MapComponent(map) {
    private readonly Dictionary<ThingDef, VehicleNavigationGrid> grids = new();
    private readonly Queue<PathRequest> pending = new();
    private readonly List<IntVec3> deliveredPath = new();
    private readonly List<byte> deliveredActions = new();
    private readonly List<float> deliveredHeadings = new();

    private const int SearchBuckets = 8;
    private const int ShortcutLookahead = 32;

    private readonly List<IntVec3> footprintScratch = new();
    private readonly List<IntVec3> routeScratch = new();
    private readonly HashSet<int> claimScratch = new();
    private readonly HashSet<int> otherScratch = new();
    private readonly List<byte> shortActions = new();
    private readonly List<IntVec3> shortCells = new();
    private readonly List<float> shortHeadings = new();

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

    /// <summary>Bumps whenever the stopped-vehicle layer changes, so followers only re-check when it matters.</summary>
    public int ParkedRevision { get; private set; }

    public override void FinalizeInit() {
        InitializeArrays();

        // Populate the parked layer (and its blockers) before baking, so stopped vehicles are not
        // baked into the terrain grids as permanent walls.
        SyncParked();

        // Loaded things spawn before Map.FinalizeInit recalculates path costs, so a grid baked
        // during load may predate the live path grid. Rebuild it now that costs are populated.
        foreach (var grid in grids.Values) {
            grid.Rebuild(map, parkedCount);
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

        DespawnBlockers(vehicle);
    }

    /// <summary>
    /// Whether <paramref name="vehicle"/> may take the spot at <paramref name="cell"/> facing
    /// <paramref name="bucket"/>: it must fit the static world (terrain + stopped vehicles), not
    /// overlap a moving vehicle, and not collide with a spot another vehicle already claimed.
    /// </summary>
    public bool CanPark(Vehicle vehicle, IntVec3 cell, int bucket) {
        if (!CanFit(vehicle, cell, bucket)) return false;

        var step = 360f / Mathf.Max(1, vehicle.props.orientationBuckets);
        FootprintIndices(vehicle.def.size, bucket * step, cell, claimScratch);

        foreach (var v in vehicles) {
            if (v == vehicle || !v.Spawned || !v.follower.Moving) continue;
            foreach (var c in v.OccupiedRect()) {
                if (c.InBounds(map) && claimScratch.Contains(map.cellIndices.CellToIndex(c))) return false;
            }
        }

        foreach (var kv in claims) {
            if (kv.Key == vehicle || !kv.Key.Spawned) continue;
            var otherStep = 360f / Mathf.Max(1, kv.Key.props.orientationBuckets);
            FootprintIndices(kv.Key.def.size, kv.Value.bucket * otherStep, kv.Value.cell, otherScratch);
            if (claimScratch.Overlaps(otherScratch)) return false;
        }

        return true;
    }

    public void ClaimPark(Vehicle vehicle, IntVec3 cell, int bucket) {
        claims[vehicle] = new ParkClaim { cell = cell, bucket = bucket };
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
                grid.RecalculateCells(map, dirtyCells, parkedCount);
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
        request.terrainRevision = TerrainRevision;
        request.parkedRevision = ParkedRevision;
        activeRequest = request;
        hasActive = true;
    }

    private void DeliverActive() {
        // A negative length is a failed search; zero or more is a route. Zero actions means the
        // vehicle already stands on the goal, which is arrival, not a failure.
        var length = asyncScratch.outLength[0];
        var found = length >= 0;
        deliveredPath.Clear();
        deliveredActions.Clear();
        deliveredHeadings.Clear();
        for (var i = 0; i < length; i++) {
            deliveredPath.Add(map.cellIndices.IndexToCell(asyncScratch.outPath[i]));
            deliveredActions.Add(asyncScratch.outActions[i]);
            deliveredHeadings.Add(0f);
        }

        if (found && deliveredActions.Count > 0 && activeRequest.vehicle is { Spawned: true }) {
            ShortenPath(activeRequest.vehicle, activeRequest.goal, activeRequest.goalHeading, deliveredActions,
                deliveredPath, deliveredHeadings);
        }

        activeRequest.follower.OnPlanFound(activeRequest.goal, deliveredActions, deliveredPath, deliveredHeadings,
            found, activeRequest.terrainRevision, activeRequest.parkedRevision);
        if (length > 0 && activeRequest.vehicle is { Spawned: true } && deliveredActions.Count > 0) {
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
            parked = parkedCount,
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

        InitializeArrays();
        grid = new VehicleNavigationGrid(def, props.orientationBuckets);
        grid.Build(map, parkedCount);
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
            grid.Rebuild(map, parkedCount);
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
    /// True if the body at <paramref name="cell"/> facing <paramref name="bucket"/> fits the static
    /// world: impassable terrain plus vehicles that have stopped (which act as walls).
    /// </summary>
    public bool CanFit(Vehicle vehicle, IntVec3 cell, int bucket) {
        if (!cell.InBounds(map)) return false;

        var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
        bucket = (bucket % buckets + buckets) % buckets;

        if (grids.TryGetValue(vehicle.def, out var grid)) {
            var n = grid.buckets;
            if (grid.blocked[map.cellIndices.CellToIndex(cell) * n + bucket] != 0) return false;
        }

        // Parked vehicles are walls: the requested footprint must not cover a parked cell.
        footprintScratch.Clear();
        OrientedFootprint(vehicle.def.size, bucket * (360f / buckets), footprintScratch);
        foreach (var offset in footprintScratch) {
            if (ParkedAt(vehicle, cell + offset)) return false;
        }

        return true;
    }

    /// <summary>Cell indices a body of <paramref name="size"/> covers when centred on <paramref name="cell"/> at <paramref name="heading"/>.</summary>
    private void FootprintIndices(IntVec2 size, float heading, IntVec3 cell, HashSet<int> into) {
        into.Clear();
        footprintScratch.Clear();
        OrientedFootprint(size, heading, footprintScratch);
        foreach (var offset in footprintScratch) {
            var c = cell + offset;
            if (c.InBounds(map)) into.Add(map.cellIndices.CellToIndex(c));
        }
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
        var changed = false;
        for (var i = 0; i < vehicles.Count; i++) {
            var v = vehicles[i];
            var isParked = v is { Spawned: true } && !v.follower.Moving;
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

            if (footprint != null && footprint.cell == v.Position && footprint.heading == v.follower.Heading) {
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

    private static ThingDef parkedBlockerDef = null!;

    private static ThingDef ParkedBlockerDef =>
        parkedBlockerDef ??= DefDatabase<ThingDef>.GetNamed("Axle_ParkedBlocker");

    /// <summary>
    /// Spawns an invisible wall on every cell of a stopped vehicle's footprint: pawns cannot stand
    /// there, shots are blocked, and it gives the wall's 0.75 cover. Removed the moment it moves.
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

            // Same recovery RimWorld does when a wall appears under a pawn: nudge it out.
            foreach (var thing in cell.GetThingList(map)) {
                if (thing is Pawn pawn) {
                    pawn.pather.TryRecoverFromUnwalkablePosition(error: false);
                }
            }
        }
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

    /// <summary>
    /// True when the body travels straight from the centre of <paramref name="from"/> to the centre of
    /// <paramref name="to"/> facing <paramref name="heading"/> without covering impassable terrain or a
    /// parked vehicle. Same cell-centre model as the baked tables, but usable at an arbitrary heading.
    /// </summary>
    public bool ValidateDrive(Vehicle vehicle, IntVec3 from, IntVec3 to, float heading) {
        var a = from.ToVector3Shifted();
        var b = to.ToVector3Shifted();
        var dx = b.x - a.x;
        var dz = b.z - a.z;
        var steps = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(dx * dx + dz * dz) / 0.25f));
        for (var i = 0; i <= steps; i++) {
            var t = i / (float)steps;
            if (!FootprintClear(vehicle, heading, a.x + dx * t, a.z + dz * t)) return false;
        }

        return true;
    }

    /// <summary>
    /// True when the body can pivot in place between two headings: the exact start and end poses plus
    /// every orientation bucket swept between them. For bucket-aligned turns that is the accepted
    /// 21-cell rule; an arbitrary end heading is additionally checked where the body actually rests.
    /// </summary>
    public bool ValidateRotate(Vehicle vehicle, IntVec3 cell, float fromHeading, float toHeading) {
        var center = cell.ToVector3Shifted();
        if (!FootprintClear(vehicle, fromHeading, center.x, center.z)) return false;
        if (!FootprintClear(vehicle, toHeading, center.x, center.z)) return false;
        return RotateSweepClear(vehicle, cell, fromHeading, toHeading);
    }

    /// <summary>
    /// Checks the orientation buckets that lie strictly inside the swept angle range. For bucket-aligned
    /// turns that is the accepted union rule; for an arbitrary end heading it never checks a bucket the
    /// body does not actually pass through (which the rounded-endpoint walk would).
    /// </summary>
    private bool RotateSweepClear(Vehicle vehicle, IntVec3 cell, float fromHeading, float toHeading) {
        if (!grids.TryGetValue(vehicle.def, out var grid)) return true;

        var total = Mathf.DeltaAngle(fromHeading, toHeading);
        if (Mathf.Abs(total) < 0.01f) return true;

        var n = grid.buckets;
        var step = 360f / n;
        var cellIndex = map.cellIndices.CellToIndex(cell);
        for (var b = 0; b < n; b++) {
            var delta = Mathf.DeltaAngle(fromHeading, b * step);
            if (delta == 0f) continue;
            if (Mathf.Sign(delta) != Mathf.Sign(total)) continue;
            if (Mathf.Abs(delta) >= Mathf.Abs(total)) continue;
            if (grid.blocked[cellIndex * n + b] != 0) return false;
            if (BodyHitsParked(vehicle, cell, b, grid)) return false;
        }

        return true;
    }

    private bool FootprintClear(Vehicle vehicle, float heading, float cx, float cz) {
        footprintScratch.Clear();
        OrientedFootprintAt(vehicle.def.size, heading, cx, cz, footprintScratch);
        foreach (var cell in footprintScratch) {
            if (!TerrainClear(cell)) return false;
            if (ParkedAt(vehicle, cell)) return false;
        }

        return true;
    }

    private bool TerrainClear(IntVec3 cell) {
        if (!cell.InBounds(map)) return false;

        var idx = map.cellIndices.CellToIndex(cell);
        // A stopped vehicle's blocker reads as impassable in the perceived grid; for vehicle pathing
        // that cell belongs to the parked layer (checked separately), not to the terrain.
        if (parkedCount[idx] != 0) return true;
        return map.pathing.Normal.pathGrid.Grid_Unsafe[idx] < 10000 &&
               map.pathing.FenceBlocked.pathGrid.Grid_Unsafe[idx] < 10000;
    }

    /// <summary>
    /// If the route cuts a corner with a single diagonal step between two straight runs, put the
    /// orthogonal corner cell back when it is passable, so the shortcut pivots there rather than
    /// sliding diagonally around the corner.
    /// </summary>
    private void UncutCorners(Vehicle vehicle, List<IntVec3> route) {
        for (var i = 2; i < route.Count - 1; i++) {
            var p = route[i - 1];
            var d = route[i];
            var n = route[i + 1];
            var stepIn = d - p;
            var stepOut = n - d;
            var stepPrev = p - route[i - 2];
            if (Mathf.Abs(stepIn.x) + Mathf.Abs(stepIn.z) != 2) continue;
            if (Mathf.Abs(stepOut.x) + Mathf.Abs(stepOut.z) != 1) continue;
            if (Mathf.Abs(stepPrev.x) + Mathf.Abs(stepPrev.z) != 1) continue;

            var corner = p + stepPrev;
            if (corner != d - stepOut) continue;
            if (!TerrainClear(corner) || ParkedAt(vehicle, corner)) continue;

            route.Insert(i, corner);
            i += 1;
        }
    }

    /// <summary>
    /// Rewrites an eight-way route into fewer straight runs at arbitrary headings, each validated with
    /// the collision model the follower later re-checks. Every leg replaces a fully executable run and
    /// the route still starts and ends on a search pose (a cell centre facing a bucket, or the park
    /// heading), so the planner and the executor never disagree about where the vehicle is. This is an
    /// optimiser only: it runs on an existing eight-way route and never changes which cells are reachable.
    /// </summary>
    private void ShortenPath(Vehicle vehicle, IntVec3 goal, int goalHeading, List<byte> actions, List<IntVec3> cells,
        List<float> headings) {
        routeScratch.Clear();
        routeScratch.Add(vehicle.Position);
        foreach (var cell in cells) {
            if (cell != routeScratch[^1]) routeScratch.Add(cell);
        }

        UncutCorners(vehicle, routeScratch);

        if (routeScratch.Count < 2) return;

        var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
        var step = 360f / buckets;
        var goalAngle = goalHeading >= 0 ? goalHeading * step : -1f;

        shortActions.Clear();
        shortCells.Clear();
        shortHeadings.Clear();

        var curCell = routeScratch[0];
        var curHeading = vehicle.follower.Heading;
        var cursor = 1;
        var ok = true;
        while (cursor < routeScratch.Count) {
            var last = routeScratch.Count - 1;
            var best = -1;
            var line = 0f;
            var reverse = false;
            var limit = Mathf.Min(last, cursor + ShortcutLookahead);

            // Prefer to carry straight on: the farthest route cell dead ahead. Only pivot when the
            // route really turns, so a corner becomes one rotation instead of a diagonal cut.
            for (var j = limit; j >= cursor; j--) {
                var target = routeScratch[j];
                var angle = Mathf.Repeat(Mathf.Atan2(target.x - curCell.x, target.z - curCell.z) * Mathf.Rad2Deg, 360f);
                if (Mathf.Abs(Mathf.DeltaAngle(curHeading, angle)) > 0.5f) continue;
                if (!TryLine(vehicle, curCell, curHeading, target, angle, j == last, goal, goalAngle)) continue;
                best = j;
                line = angle;
                break;
            }

            for (var j = limit; best < 0 && j >= cursor; j--) {
                var target = routeScratch[j];
                var final = j == last;
                var angle = Mathf.Repeat(Mathf.Atan2(target.x - curCell.x, target.z - curCell.z) * Mathf.Rad2Deg, 360f);
                if (TryLine(vehicle, curCell, curHeading, target, angle, final, goal, goalAngle)) {
                    best = j;
                    line = angle;
                    break;
                }

                var back = Mathf.Repeat(angle + 180f, 360f);
                if (TryLine(vehicle, curCell, curHeading, target, back, final, goal, goalAngle)) {
                    best = j;
                    line = back;
                    reverse = true;
                    break;
                }
            }

            if (best < 0) {
                // No straight run works from here, so drop the whole shortcut: the base route is the
                // only version of this route whose poses the follower is guaranteed to verify.
                ok = false;
                break;
            }

            if (Mathf.Abs(Mathf.DeltaAngle(curHeading, line)) > 0.5f) {
                shortActions.Add(VehicleAction.RotateTo);
                shortCells.Add(curCell);
                shortHeadings.Add(line);
                curHeading = line;
            }

            shortActions.Add(reverse ? VehicleAction.ReverseTo : VehicleAction.DriveTo);
            shortCells.Add(routeScratch[best]);
            shortHeadings.Add(line);
            curCell = routeScratch[best];
            cursor = best + 1;
        }

        if (!ok) return;

        // Arbitrary headings live only inside a leg. End the route on a search pose — the park heading,
        // or a bucket the body can legally pivot into — so the next order, and any re-plan, starts from
        // a heading the eight-way search can represent.
        if (goalHeading >= 0) {
            if (shortActions.Count > 0 && Mathf.Abs(Mathf.DeltaAngle(curHeading, goalAngle)) > 0.5f &&
                ValidateRotate(vehicle, curCell, curHeading, goalAngle)) {
                shortActions.Add(VehicleAction.RotateTo);
                shortCells.Add(curCell);
                shortHeadings.Add(goalAngle);
            }
        } else if (shortActions.Count > 0 && NearestEntryAngle(vehicle, curCell, curHeading, out var entryAngle) &&
                   Mathf.Abs(Mathf.DeltaAngle(curHeading, entryAngle)) > 0.5f) {
            shortActions.Add(VehicleAction.RotateTo);
            shortCells.Add(curCell);
            shortHeadings.Add(entryAngle);
        }

        actions.Clear();
        cells.Clear();
        headings.Clear();
        actions.AddRange(shortActions);
        cells.AddRange(shortCells);
        headings.AddRange(shortHeadings);
    }

    private bool TryLine(Vehicle vehicle, IntVec3 curCell, float curHeading, IntVec3 target, float angle, bool final,
        IntVec3 goal, float goalAngle) {
        if (!ValidateRotate(vehicle, curCell, curHeading, angle)) return false;
        if (!ValidateDrive(vehicle, curCell, target, angle)) return false;
        if (!final) return true;

        // The route must be able to come to rest: a park on its goal heading, a move on some bucket
        // the body can legally pivot into. Otherwise the vehicle would be stranded at an angle the
        // eight-way search cannot start from.
        return goalAngle < 0
            ? NearestEntryAngle(vehicle, target, angle, out _)
            : ValidateRotate(vehicle, goal, angle, goalAngle);
    }

    /// <summary>Nearest bucket, by angular distance, whose rest pose the body can legally pivot into.</summary>
    private bool NearestEntryAngle(Vehicle vehicle, IntVec3 cell, float fromHeading, out float angle) {
        var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
        var step = 360f / buckets;
        var baseBucket = HeadingToBucket(fromHeading, buckets);
        for (var d = 0; d < buckets; d++) {
            var cw = (baseBucket + d) % buckets;
            var ccw = ((baseBucket - d) % buckets + buckets) % buckets;
            if (ValidateRotate(vehicle, cell, fromHeading, cw * step)) {
                angle = cw * step;
                return true;
            }

            if (ccw != cw && ValidateRotate(vehicle, cell, fromHeading, ccw * step)) {
                angle = ccw * step;
                return true;
            }
        }

        angle = 0f;
        return false;
    }

    /// <summary>
    /// Fills the cells whose centre falls inside a body of <paramref name="size"/> centred on the
    /// (possibly fractional) map position (<paramref name="cx"/>, <paramref name="cz"/>).
    /// </summary>
    private static void OrientedFootprintAt(IntVec2 size, float heading, float cx, float cz, List<IntVec3> into) {
        var halfW = size.x / 2f;
        var halfH = size.z / 2f;
        var r = Mathf.CeilToInt(Mathf.Sqrt(halfW * halfW + halfH * halfH)) + 2;
        var a = heading * Mathf.Deg2Rad;
        var c = Mathf.Cos(a);
        var s = Mathf.Sin(a);
        var baseX = Mathf.FloorToInt(cx);
        var baseZ = Mathf.FloorToInt(cz);
        for (var ox = -r; ox <= r; ox++) {
            for (var oz = -r; oz <= r; oz++) {
                var x = baseX + ox;
                var z = baseZ + oz;
                var rx = x + 0.5f - cx;
                var rz = z + 0.5f - cz;
                var u = rx * c - rz * s;
                var v = rx * s + rz * c;
                if (Mathf.Abs(u) <= halfW && Mathf.Abs(v) <= halfH) {
                    into.Add(new IntVec3(x, 0, z));
                }
            }
        }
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
    public long terrainRevision;
    public int parkedRevision;
}

public struct ParkClaim {
    public IntVec3 cell;
    public int bucket;
}

/// <summary>Cells a parked vehicle covered, so the parked layer can be updated when it moves off.</summary>
public sealed class ParkedFootprint {
    public IntVec3 cell;
    public float heading;
    public readonly List<IntVec3> cells = new();
}