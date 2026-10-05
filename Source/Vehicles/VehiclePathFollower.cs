using RimWorld;
using UnityEngine;
using Verse;
using Axle.Pathing;

namespace Axle.Vehicles;

/// <summary>
/// Continuous pose + waypoint follower for a single vehicle. Keeps a float position and a
/// continuous heading (degrees, 0 = north, increasing toward east) and steers tank-style
/// along the A* waypoints. Grid registration follows the integer cell the pose sits in.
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

    private readonly List<IntVec3> path = [];
    private readonly Vehicle vehicle = null!;
    private Vector3 pos;
    private float heading;
    private int pathIndex;
    private bool reversing;
    private bool parking;
    private bool parkFinal;
    private IntVec3 parkGoal;
    private IntVec3 prePark;
    private Rot4 parkRot;
    private bool parkReverse;
    private const float ForwardAlignThreshold = 15f;
    private const float ReverseAngleThreshold = 90f;
    private Vector3 smoothedPos;
    private int lastTweenFrame = -1;
    private bool hasPending;
    private IntVec3 pendingGoal;
    private IntVec3 moveGoal = IntVec3.Invalid;
    private long plannedTerrainRevision;
    private readonly List<Hold> holds = new();

    public float Heading => heading;
    public bool Moving { get; private set; }
    public IReadOnlyList<IntVec3> Path => path;
    public int PathIndex => pathIndex;

    public void AddHold(Hold hold) {
        holds.Add(hold);
    }

    /// <summary>
    /// Draw-time interpolated position. The logical <see cref="pos"/> is advanced once per
    /// game tick; this eases toward it per frame so tick quantization and fast-forward do
    /// not read as stutter (same idea as <see cref="PawnTweener"/>).
    /// </summary>
    public Vector3 DrawPosition {
        get {
            if (lastTweenFrame == RealTime.frameCount) {
                return smoothedPos;
            }

            lastTweenFrame = RealTime.frameCount;

            if (!Moving && (smoothedPos - pos).sqrMagnitude < 0.0004f) {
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
        heading = 0f;
        path.Clear();
        pathIndex = 0;
        Moving = false;
        reversing = false;
        parking = false;
        parkFinal = false;
        hasPending = false;
        moveGoal = IntVec3.Invalid;
        holds.Clear();
        smoothedPos = pos;
        lastTweenFrame = -1;
    }

    public void SetDestination(IntVec3 goal) {
        var map = vehicle.Map;

        var manager = map?.GetComponent<VehiclePathingManager>();
        if (manager == null) return;

        hasPending = true;
        pendingGoal = goal;
        moveGoal = goal;
        parking = false;
        parkFinal = false;
        manager.ReleasePark(vehicle);
        manager.RequestPath(this, vehicle, goal);
    }

    public void OnPathFound(IntVec3 goal, List<IntVec3> cells, bool found) {
        if (!hasPending || goal != pendingGoal) return;
        hasPending = false;

        path.Clear();
        pathIndex = 0;
        Moving = false;
        reversing = false;
        holds.Clear();

        if (!found) {
            Messages.Message("Axle: no path to target.", MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        path.AddRange(cells);
        // The A* path starts at the vehicle's current cell. Drop it so we steer from where we
        // actually are, instead of turning back toward our own cell center.
        if (path.Count > 0 && path[0] == vehicle.Position) {
            path.RemoveAt(0);
        }

        Moving = path.Count > 0;
        if (!Moving) {
            path.Clear();
            return;
        }

        var manager = vehicle.Map?.GetComponent<VehiclePathingManager>();
        if (manager != null) {
            plannedTerrainRevision = manager.TerrainRevision;
        }
    }

    public void Tick(int delta) {
        if (parking && parkFinal) {
            TickParkFinal(delta);
            return;
        }

        if (!Moving || pathIndex >= path.Count) {
            Moving = false;

            if (parking && parkReverse) {
                parkFinal = true;
                TickParkFinal(delta);
                return;
            }

            if (!AlignOnArrival(delta)) return;

            if (parking) {
                FinishPark();
            }

            return;
        }

        if (IsHeld() || (!parking && ReplanIfTerrainChanged())) return;

        var props = vehicle.props;
        var dt = delta / 60f;
        var maxTurn = props.turnSpeed * dt;
        var step = props.moveSpeed * dt;

        var target = path[pathIndex].ToVector3Shifted();
        var to = target - pos;
        to.y = 0f;
        var dist = to.magnitude;

        if (dist < 0.08f) {
            pos = new Vector3(target.x, 0f, target.z);
            Advance();
            return;
        }

        var desired = Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg;
        var deltaAngle = Mathf.DeltaAngle(heading, desired);
        var absDelta = Mathf.Abs(deltaAngle);

        switch (absDelta) {
            case <= ForwardAlignThreshold: {
                reversing = false;
                heading += Mathf.Clamp(deltaAngle, -maxTurn, maxTurn);
                heading = Mathf.Repeat(heading, 360f);

                var dir = new Vector3(to.x, 0f, to.z);
                if (dir.sqrMagnitude > 1e-6f) {
                    dir.Normalize();
                }

                pos += dir * step;
                if (TryArrive(target, step)) {
                    return;
                }

                break;
            }
            case > ReverseAngleThreshold when (reversing || !CanRotateInPlace(desired)): {
                // The waypoint is behind us and there is no room to pivot (tight garage): back
                // straight out along the current heading instead of turning through the walls.
                // Once reversing, commit to it until the waypoint is no longer behind, otherwise
                // regaining room mid-back-out would pivot us toward the backing direction.
                reversing = true;
                var forward = new Vector3(Mathf.Sin(heading * Mathf.Deg2Rad), 0f, Mathf.Cos(heading * Mathf.Deg2Rad));
                pos -= forward * step;
                if (TryArrive(target, step)) {
                    return;
                }

                break;
            }
            default:
                reversing = false;
                heading += Mathf.Clamp(deltaAngle, -maxTurn, maxTurn);
                heading = Mathf.Repeat(heading, 360f);
                break;
        }

        UpdateCell();
    }

    private bool TryArrive(Vector3 target, float step) {
        if (!((pos - target).sqrMagnitude <= step * step)) {
            return false;
        }

        pos = new Vector3(target.x, 0f, target.z);
        Advance();

        return true;
    }

    private bool ReplanIfTerrainChanged() {
        var manager = vehicle.Map?.GetComponent<VehiclePathingManager>();
        if (manager == null || !moveGoal.IsValid) return false;
        return manager.TerrainRevision != plannedTerrainRevision && Replan(manager);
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

    private bool Replan(VehiclePathingManager manager) {
        if (hasPending || !moveGoal.IsValid) return false;

        hasPending = true;
        pendingGoal = moveGoal;
        path.Clear();
        pathIndex = 0;
        Moving = false;
        reversing = false;
        manager.RequestPath(this, vehicle, moveGoal);

        return true;
    }

    private bool CanRotateInPlace(float desiredHeading) {
        var map = vehicle.Map;

        var manager = map?.GetComponent<VehiclePathingManager>();
        return manager == null || manager.CanRotateInPlace(vehicle, vehicle.Position, heading, desiredHeading);
    }

    public void SetParkOrder(IntVec3 goal, Rot4 rot) {
        hasPending = false;
        moveGoal = IntVec3.Invalid;
        holds.Clear();
        var map = vehicle.Map;
        if (map == null) return;

        var manager = map.GetComponent<VehiclePathingManager>();
        if (manager == null) {
            SetDestination(goal);
            return;
        }

        if (!manager.CanPark(vehicle, goal, rot)) {
            Messages.Message("Axle: the vehicle does not fit there.", MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        // Already on the spot and able to turn: align in place instead of detouring through a
        // pre-park cell and driving back.
        if (vehicle.Position == goal && manager.CanRotateInPlace(vehicle, goal, heading, rot.AsAngle)) {
            prePark = goal;
            parkGoal = goal;
            parkRot = rot;
            parkReverse = false;
            parking = true;
            parkFinal = true;
            path.Clear();
            pathIndex = 0;
            Moving = false;
            reversing = false;
            ParkSetupDone(manager);
            return;
        }

        var forward = rot.FacingCell;
        var side = (vehicle.Position.x - goal.x) * forward.x + (vehicle.Position.z - goal.z) * forward.z;
        var reverseFirst = side > 0;

        // The room to turn around may be on either side of the spot, so try both and keep whichever
        // lines up closer, instead of trusting where the vehicle happens to sit.
        var firstPre = FindParkAxisCell(manager, goal, rot, forward, reverseFirst, out var firstCost);
        var firstPath = firstPre.IsValid ? new List<IntVec3>(path) : null;
        var secondPre = FindParkAxisCell(manager, goal, rot, forward, !reverseFirst, out var secondCost);

        IntVec3 pre;
        bool reverse;
        if (firstPre.IsValid && (!secondPre.IsValid || firstCost <= secondCost)) {
            pre = firstPre;
            reverse = reverseFirst;
            path.Clear();
            path.AddRange(firstPath!);
        } else if (secondPre.IsValid) {
            pre = secondPre;
            reverse = !reverseFirst;
        } else {
            Messages.Message("Axle: no path to parking spot.", MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        prePark = pre;
        parkGoal = goal;
        parkRot = rot;
        parkReverse = reverse;
        parking = true;
        parkFinal = false;
        pathIndex = 0;
        Moving = path.Count > 0;
        reversing = false;
        ParkSetupDone(manager);
    }

    /// <summary>
    /// Finds the nearest cell on the parking axis (on the tail side to drive in, on the nose side to
    /// back in) where the vehicle can line up to face the target heading, with the straight run into
    /// the spot clear. On success the route to that cell (plus the run into the spot when driving in)
    /// is left in <see cref="path"/>, and <paramref name="cost"/> is roughly how far the maneuver
    /// reaches. Nothing is committed, so the caller can compare both sides and pick the nearer one.
    /// </summary>
    private IntVec3 FindParkAxisCell(VehiclePathingManager manager, IntVec3 goal, Rot4 rot, IntVec3 forward,
        bool reverse, out int cost) {
        cost = 0;
        var sign = reverse ? 1 : -1;
        for (var k = 1; ; k++) {
            var pre = goal + forward * (sign * k);

            // The straight run from the spot out to here has to stay clear for the body. Once a cell
            // on the axis stops fitting, no cell farther out can fit either, so stop scanning.
            if (!manager.CanFit(vehicle, pre, rot)) break;

            if (pre != vehicle.Position) {
                if (!manager.FindPath(vehicle, vehicle.Position, pre, path)) continue;
            } else {
                path.Clear();
            }

            // The vehicle has to be able to face the target heading here. Already on this cell we
            // know its heading exactly; otherwise it is the last segment's movement direction, and
            // the nose may point the other way if the arrival was in reverse, so require room to
            // turn from either. If that does not fit, this cell cannot line us up.
            if (pre == vehicle.Position) {
                if (!manager.CanRotateInPlace(vehicle, pre, heading, rot.AsAngle)) continue;
            } else {
                var arrival = ArrivalHeading();
                if (!manager.CanRotateInPlace(vehicle, pre, arrival, rot.AsAngle)) continue;
                if (!manager.CanRotateInPlace(vehicle, pre, arrival + 180f, rot.AsAngle)) continue;
            }

            if (path.Count > 0 && path[0] == vehicle.Position) {
                path.RemoveAt(0);
            }

            if (!reverse) {
                path.Add(goal);
            }

            cost = path.Count + k;
            return pre;
        }

        path.Clear();
        return IntVec3.Invalid;
    }

    private void ParkSetupDone(VehiclePathingManager manager) {
        manager.ClaimPark(vehicle, parkGoal, parkRot);
        manager.ScheduleRoute(vehicle);
    }

    private float ArrivalHeading() {
        if (path.Count == 0) {
            return heading;
        }

        var last = path[^1];
        var prev = path.Count >= 2 ? path[^2] : vehicle.Position;
        var d = last.ToVector3Shifted() - prev.ToVector3Shifted();
        if (d.sqrMagnitude < 1e-6f) {
            return heading;
        }

        return Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
    }

    /// <summary>
    /// Turns in place toward the heading the destination should end on: the chosen <c>parkRot</c>
    /// for a park, otherwise the last segment's direction (the orientation the A* validated).
    /// A park must always end on the requested orientation, even when it had to fall back to a
    /// plain path to the spot instead of a straight run along that orientation. Returns true once aligned.
    /// </summary>
    private bool AlignOnArrival(int delta) {
        var arrival = parking ? parkRot.AsAngle : ArrivalHeading();
        var deltaAngle = Mathf.DeltaAngle(heading, arrival);
        if (Mathf.Abs(deltaAngle) <= 1f) {
            heading = Mathf.Repeat(arrival, 360f);
            UpdateCell();
            return true;
        }

        var maxTurn = vehicle.props.turnSpeed * delta / 60f;
        heading += Mathf.Clamp(deltaAngle, -maxTurn, maxTurn);
        heading = Mathf.Repeat(heading, 360f);
        UpdateCell();
        return false;
    }

    private void TickParkFinal(int delta) {
        var props = vehicle.props;
        var dt = delta / 60f;
        var maxTurn = props.turnSpeed * dt;
        var step = props.moveSpeed * dt;

        // First align to the final orientation (the pre-park cell is outside the spot, so the
        // pivot has room), then move straight in along that heading.
        var deltaAngle = Mathf.DeltaAngle(heading, parkRot.AsAngle);
        if (Mathf.Abs(deltaAngle) > 1f) {
            heading += Mathf.Clamp(deltaAngle, -maxTurn, maxTurn);
            heading = Mathf.Repeat(heading, 360f);
            UpdateCell();
            return;
        }

        heading = parkRot.AsAngle;

        if (prePark == parkGoal) {
            UpdateCell();
            FinishPark();
            return;
        }

        var target = parkGoal.ToVector3Shifted();
        if ((target - pos).sqrMagnitude < 0.0004f) {
            pos = new Vector3(target.x, 0f, target.z);
            UpdateCell();
            FinishPark();
            return;
        }

        var forward = new Vector3(Mathf.Sin(heading * Mathf.Deg2Rad), 0f, Mathf.Cos(heading * Mathf.Deg2Rad));
        pos += forward * (parkReverse ? -step : step);

        if ((pos - target).sqrMagnitude <= step * step) {
            pos = new Vector3(target.x, 0f, target.z);
        }

        UpdateCell();
    }

    private void FinishPark() {
        parking = false;
        parkFinal = false;
        path.Clear();
        pathIndex = 0;
        Moving = false;
        reversing = false;
        vehicle.Map?.GetComponent<VehiclePathingManager>()?.ReleasePark(vehicle);
    }

    private void Advance() {
        pathIndex += 1;
        if (pathIndex >= path.Count) {
            Moving = false;
        }

        UpdateCell();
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

        path.Clear();
        pathIndex = 0;
        Moving = false;
        hasPending = false;
        smoothedPos = pos;
        lastTweenFrame = -1;
    }
}