using UnityEngine;
using RimWorld;
using Verse;
using Axle.Pathing;

namespace Axle.Vehicles;

/// <summary>
/// Executes a planned action sequence for one vehicle. It owns the continuous pose (a float position
/// and heading in degrees, 0 = north) and replays exactly the actions the planner emitted — turn one
/// orientation step, or drive one cell forward or backward — so it never invents motion of its own.
/// Grid registration follows the integer cell the pose sits in.
/// </summary>
public class VehiclePathFollower : IExposable {
    /// <summary>Do not let our body overlap <see cref="other"/> near <see cref="crossing"/>.</summary>
    public readonly struct Hold {
        public readonly Vehicle other;
        public readonly Vector3 crossing;

        public Hold(Vehicle other, Vector3 crossing) {
            this.other = other;
            this.crossing = crossing;
        }
    }

    private readonly List<byte> actions = [];
    private readonly List<IntVec3> cells = [];
    private readonly List<float> headings = [];
    private readonly Vehicle vehicle = null!;
    private Vector3 pos;
    private float heading;
    private float actionStartHeading;
    private int bucket;
    private Vector3 actionTarget;
    private int actionIndex;
    private bool moving;
    private bool parking;
    private IntVec3 parkGoal;
    private bool hasPending;
    private IntVec3 pendingGoal;
    private IntVec3 moveGoal = IntVec3.Invalid;
    private IntVec3 planStart;
    private long plannedTerrainRevision;
    private int plannedParkedRevision;
    private readonly List<Hold> holds = new();
    private Vector3 smoothedPos;
    private int lastTweenFrame = -1;

    public float Heading => heading;
    public bool Moving => moving;
    public IReadOnlyList<IntVec3> Path => cells;
    public int PathIndex => actionIndex;

    public void AddHold(Hold hold) {
        holds.Add(hold);
    }

    /// <summary>
    /// Draw-time interpolated position. The logical <see cref="pos"/> is advanced once per game tick;
    /// this eases toward it per frame so tick quantization and fast-forward do not read as stutter
    /// (same idea as <see cref="PawnTweener"/>).
    /// </summary>
    public Vector3 DrawPosition {
        get {
            if (lastTweenFrame == RealTime.frameCount) {
                return smoothedPos;
            }

            lastTweenFrame = RealTime.frameCount;

            if (!moving && (smoothedPos - pos).sqrMagnitude < 0.0004f) {
                smoothedPos = pos;
                return smoothedPos;
            }

            var tickMult = Find.TickManager != null ? Find.TickManager.TickRateMultiplier : 1f;
            var factor = 0.2f * RealTime.deltaTime * 60f * tickMult;
            if (RealTime.deltaTime > 0.05f) {
                factor = Mathf.Min(factor, 1f);
            }

            smoothedPos += (pos - smoothedPos) * Mathf.Clamp01(factor);
            return smoothedPos;
        }
    }

    public VehiclePathFollower() { }

    public VehiclePathFollower(Vehicle vehicle) {
        this.vehicle = vehicle;
    }

    public void Init() {
        pos = vehicle.Position.ToVector3Shifted();
        heading = 0f;        actionStartHeading = 0f;
        bucket = 0;
        actions.Clear();
        cells.Clear();
        headings.Clear();
        actionIndex = 0;
        moving = false;
        parking = false;
        hasPending = false;
        moveGoal = IntVec3.Invalid;
        planStart = vehicle.Position;
        holds.Clear();
        smoothedPos = pos;
        lastTweenFrame = -1;
    }

    /// <summary>
    /// Points a standing vehicle at an absolute heading. Only for posing it as it appears - driving sets its
    /// own heading - and it must be called after spawning, because <see cref="Init"/> faces north.
    /// </summary>
    public void SetHeading(float angle) {
        heading = angle;
    }

    public void SetDestination(IntVec3 goal) {
        var manager = vehicle.Map?.GetComponent<VehiclePathingManager>();
        if (manager == null) return;

        holds.Clear();
        hasPending = true;
        pendingGoal = goal;
        moveGoal = goal;
        parking = false;
        manager.ReleasePark(vehicle);
        manager.RequestPath(this, vehicle, goal);

        // Deliberately keep replaying the current plan until the new one arrives. A re-issued order
        // must not read as "stopped" for a tick: that would grow walls under a moving vehicle and make
        // rapid order spam (MOBA-style) thrash the parked layer.
    }

    public void SetParkOrder(IntVec3 goal, int parkBucket) {
        var map = vehicle.Map;
        if (map == null) return;

        var manager = map.GetComponent<VehiclePathingManager>();
        if (manager == null) {
            SetDestination(goal);
            return;
        }

        if (!manager.CanPark(vehicle, goal, parkBucket)) {
            Messages.Message("Axle: the vehicle does not fit there.", MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        // Parking is just a plan to a pose: reach the spot facing the chosen orientation. The planner
        // decides how to get there (drive or reverse in, line up outside, turn on the spot).
        var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
        parkBucket = (parkBucket % buckets + buckets) % buckets;

        holds.Clear();
        moving = false;
        actions.Clear();
        actionIndex = 0;
        hasPending = true;
        pendingGoal = goal;
        moveGoal = IntVec3.Invalid;
        parking = true;
        parkGoal = goal;
        manager.ClaimPark(vehicle, goal, parkBucket);
        manager.RequestPath(this, vehicle, goal, parkBucket);
    }

    public void OnPlanFound(IntVec3 goal, List<byte> plan, List<IntVec3> planCells, List<float> planHeadings,
        bool found, long terrainRevision, int parkedRevision) {
        if (!hasPending || goal != pendingGoal) return;
        hasPending = false;
        plannedTerrainRevision = terrainRevision;
        plannedParkedRevision = parkedRevision;

        actions.Clear();
        cells.Clear();
        headings.Clear();
        actionIndex = 0;
        moving = false;
        holds.Clear();

        if (!found) {
            if (parking) {
                parking = false;
                vehicle.Map?.GetComponent<VehiclePathingManager>()?.ReleasePark(vehicle);
            }

            Messages.Message("Axle: no path to target.", MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        actions.AddRange(plan);
        cells.AddRange(planCells);
        headings.AddRange(planHeadings);
        planStart = vehicle.Position;
        var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
        var bucketStep = 360f / buckets;
        bucket = Bucket(bucketStep, buckets);

        // An eight-way route assumes the vehicle already faces the bucket its search started from. If
        // it does not (a re-plan caught the vehicle mid-shortcut on an arbitrary heading), make the
        // approach to that bucket an explicit, validated action instead of silently rounding it away.
        if (actions.Count > 0 && actions[0] != VehicleAction.RotateTo) {
            var startAngle = bucket * bucketStep;
            if (Mathf.Abs(Mathf.DeltaAngle(heading, startAngle)) > 0.5f) {
                var entryManager = vehicle.Map?.GetComponent<VehiclePathingManager>();
                if (entryManager != null &&
                    entryManager.ValidateRotate(vehicle, vehicle.Position, heading, startAngle)) {
                    actions.Insert(0, VehicleAction.RotateTo);
                    cells.Insert(0, vehicle.Position);
                    headings.Insert(0, startAngle);
                }
            }
        }

        moving = actions.Count > 0;
        if (moving) {
            Latch();
        }

        if (!moving) {
            if (parking) {
                FinishPark();
            }

            return;
        }
    }

    public void Tick(int delta) {
        if (!moving) return;
        if (IsHeld() || ReplanIfBlocked()) return;

        var dt = delta / 60f;
        if (actions[actionIndex] is VehicleAction.Forward or VehicleAction.Backward or VehicleAction.DriveTo
            or VehicleAction.ReverseTo) {
            Drive(dt);
        } else {
            Rotate(dt);
        }

        UpdateCell();
    }

    private void Rotate(float dt) {
        var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
        var step = 360f / buckets;
        float target;
        if (actions[actionIndex] == VehicleAction.RotateTo) {
            target = headings[actionIndex];
        } else {
            var targetBucket = actions[actionIndex] == VehicleAction.TurnLeft
                ? (bucket + 1) % buckets
                : (bucket + buckets - 1) % buckets;
            target = targetBucket * step;
        }

        var delta = Mathf.DeltaAngle(heading, target);
        var maxTurn = vehicle.props.turnSpeed * dt;
        if (Mathf.Abs(delta) <= Mathf.Max(maxTurn, 0.01f)) {
            heading = Mathf.Repeat(target, 360f);
            bucket = Bucket(step, buckets);
            Advance();
            return;
        }

        heading = Mathf.Repeat(heading + Mathf.Clamp(delta, -maxTurn, maxTurn), 360f);
    }

    private void Drive(float dt) {
        var step = vehicle.props.moveSpeed * dt;
        var to = actionTarget - pos;
        to.y = 0f;
        var dist = to.magnitude;

        if (dist <= step || dist < 0.0001f) {
            pos = new Vector3(actionTarget.x, 0f, actionTarget.z);
            if (actions[actionIndex] is VehicleAction.Forward or VehicleAction.Backward) {
                var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
                heading = Mathf.Repeat(bucket * (360f / buckets), 360f);
            }

            Advance();
            return;
        }

        pos += to / dist * step;
    }

    /// <summary>
    /// Fixes the destination of the current drive action. It has to be latched once, when the action
    /// becomes current: the vehicle's cell changes the moment its position crosses the cell border,
    /// so deriving the target from the cell every tick would make the target run away ahead of the
    /// vehicle and it would drive forever.
    /// </summary>
    private void Latch() {
        actionStartHeading = heading;
        if (actions[actionIndex] is VehicleAction.Forward or VehicleAction.Backward or VehicleAction.DriveTo
            or VehicleAction.ReverseTo) {
            // Always aim at the planned landing cell's centre, never at "here plus one cell". If a plan
            // is taken over while the vehicle sits between two cells, "here plus one cell" would carry
            // that fractional offset for the rest of the route and the sprite would never line up with
            // the grid; aiming at the landing centre re-centres it as the move completes.
            actionTarget = cells[actionIndex].ToVector3Shifted();
        }
    }

    private int Bucket(float step, int buckets) {
        var b = Mathf.RoundToInt(heading / step);
        return (b % buckets + buckets) % buckets;
    }

    private void Advance() {
        actionIndex += 1;
        if (actionIndex >= actions.Count) {
            moving = false;
            if (parking) {
                FinishPark();
            }

            return;
        }

        Latch();
    }

    private void FinishPark() {
        parking = false;
        actions.Clear();
        cells.Clear();
        headings.Clear();
        actionIndex = 0;
        moving = false;
        vehicle.Map?.GetComponent<VehiclePathingManager>()?.ReleasePark(vehicle);
    }

    /// <summary>
    /// Re-plans only when the action we are about to perform has become illegal (a wall or a parked
    /// vehicle appeared in the way). A plain terrain-revision bump is deliberately ignored: a vehicle
    /// recalculates the path cost of the cells it occupies as it drives, so reacting to every bump
    /// would make it re-plan its route every tick and wander.
    /// </summary>
    private bool ReplanIfBlocked() {
        var manager = vehicle.Map?.GetComponent<VehiclePathingManager>();
        if (manager == null || parking || !moving || actionIndex >= actions.Count) return false;

        // The action was validated against a fixed world, so its answer cannot change until that
        // world does. Re-sweeping it every tick would re-check a whole shortcut leg, many times a
        // second, for nothing. A stopped-vehicle or terrain change is the only thing that can matter.
        if (manager.TerrainRevision == plannedTerrainRevision && manager.ParkedRevision == plannedParkedRevision) {
            return false;
        }

        if (NextActionValid(manager)) {
            plannedTerrainRevision = manager.TerrainRevision;
            plannedParkedRevision = manager.ParkedRevision;
            return false;
        }

        return Replan(manager);
    }

    private bool NextActionValid(VehiclePathingManager manager) {
        // Validate an action from the cell the plan started it from, never from the live cell: the
        // moment a drive crosses its cell border, vehicle.Position flips to the landing cell, and
        // checking from there would test the *next* action (usually a legal one, but off the end of
        // the route at the last step, where it reads as a wall and re-plans a completed move).
        var origin = actionIndex > 0 ? cells[actionIndex - 1] : planStart;
        var action = actions[actionIndex];
        if (action is VehicleAction.DriveTo or VehicleAction.ReverseTo) {
            return manager.ValidateDrive(vehicle, origin, cells[actionIndex], headings[actionIndex]);
        }

        if (action is VehicleAction.Forward or VehicleAction.Backward) {
            return manager.CanDrive(vehicle, origin, bucket, action == VehicleAction.Forward);
        }

        if (action == VehicleAction.RotateTo) {
            return manager.ValidateRotate(vehicle, origin, actionStartHeading, headings[actionIndex]);
        }

        var buckets = Mathf.Max(1, vehicle.props.orientationBuckets);
        var step = 360f / buckets;
        var to = action == VehicleAction.TurnLeft ? (bucket + 1) % buckets : (bucket + buckets - 1) % buckets;
        return manager.CanRotateInPlace(vehicle, origin, bucket * step, to * step);
    }

    private bool Replan(VehiclePathingManager manager) {
        if (hasPending) return false;

        hasPending = true;
        pendingGoal = moveGoal;
        actions.Clear();
        cells.Clear();
        headings.Clear();
        actionIndex = 0;
        moving = false;
        manager.RequestPath(this, vehicle, moveGoal);

        return true;
    }

    private bool IsHeld() {
        var mine = new Vector2(pos.x, pos.z);
        var myReach = Mathf.Max(vehicle.def.size.x, vehicle.def.size.z) / 2f;

        for (var i = 0; i < holds.Count; i++) {
            var hold = holds[i];
            var other = hold.other;
            if (other is not { Spawned: true }) continue;

            var reach = myReach + Mathf.Max(other.def.size.x, other.def.size.z) / 2f;
            if ((pos - hold.crossing).sqrMagnitude > reach * reach) continue;

            var theirs = new Vector2(other.follower.DrawPosition.x, other.follower.DrawPosition.z);
            if (BodyOverlap.Overlap(mine, heading, vehicle.def.size, theirs, other.follower.Heading, other.def.size)) {
                return true;
            }
        }

        return false;
    }

    private void UpdateCell() {
        if (vehicle is not { Spawned: true }) {
            return;
        }

        var cell = pos.ToIntVec3();
        if (!cell.InBounds(vehicle.Map)) {
            return;
        }

        if (cell != vehicle.Position) {
            vehicle.Position = cell;
        }
    }

    public void ExposeData() {
        Scribe_Values.Look(ref pos.x, "posX");
        Scribe_Values.Look(ref pos.z, "posZ");
        Scribe_Values.Look(ref heading, "heading");

        if (Scribe.mode != LoadSaveMode.PostLoadInit) return;

        actions.Clear();
        cells.Clear();
        headings.Clear();
        actionIndex = 0;
        moving = false;
        hasPending = false;
        parking = false;
        smoothedPos = pos;
        lastTweenFrame = -1;
    }
}
