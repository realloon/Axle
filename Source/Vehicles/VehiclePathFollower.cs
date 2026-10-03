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

    public float Heading => heading;
    public bool Moving { get; private set; }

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
        smoothedPos = pos;
        lastTweenFrame = -1;
    }

    public void SetDestination(IntVec3 goal) {
        var map = vehicle.Map;

        var manager = map?.GetComponent<VehiclePathingManager>();
        if (manager == null) return;

        hasPending = true;
        pendingGoal = goal;
        parking = false;
        parkFinal = false;
        manager.RequestPath(this, vehicle, goal);
    }

    public void OnPathFound(IntVec3 goal, List<IntVec3> cells, bool found) {
        if (!hasPending || goal != pendingGoal) return;
        hasPending = false;

        path.Clear();
        pathIndex = 0;
        Moving = false;
        reversing = false;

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
        }
    }

    public void Stop() {
        path.Clear();
        pathIndex = 0;
        Moving = false;
        reversing = false;
        parking = false;
        parkFinal = false;
        hasPending = false;
    }

    public void Tick(int delta) {
        if (parking && parkFinal) {
            TickParkFinal(delta);
            return;
        }

        if (!Moving || pathIndex >= path.Count) {
            Moving = false;
            if (!parking) return;

            parkFinal = true;
            TickParkFinal(delta);

            return;
        }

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

    private bool CanRotateInPlace(float desiredHeading) {
        var map = vehicle.Map;

        var manager = map?.GetComponent<VehiclePathingManager>();
        return manager == null || manager.CanRotateInPlace(vehicle.def, vehicle.Position, heading, desiredHeading);
    }

    public void SetParkOrder(IntVec3 goal, Rot4 rot) {
        hasPending = false;
        var map = vehicle.Map;
        if (map == null) return;

        var manager = map.GetComponent<VehiclePathingManager>();
        if (manager == null) {
            SetDestination(goal);
            return;
        }

        if (!manager.CanFit(vehicle.def, goal, rot)) {
            Messages.Message("Axle: the vehicle does not fit there.", MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        // Already on the spot and able to turn: align in place instead of detouring through a
        // pre-park cell and driving back.
        if (vehicle.Position == goal && manager.CanRotateInPlace(vehicle.def, goal, heading, rot.AsAngle)) {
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
            return;
        }

        var forward = rot.FacingCell;
        var side = (vehicle.Position.x - goal.x) * forward.x + (vehicle.Position.z - goal.z) * forward.z;

        // Back in when we are in front of the nose direction, drive in when we are behind it.
        var reverseFirst = side > 0;
        if (TryParkAlongAxis(manager, goal, rot, forward, reverseFirst)) return;

        if (TryParkAlongAxis(manager, goal, rot, forward, !reverseFirst)) return;

        if (TrySetParkPath(manager, goal, goal, rot, reverse: reverseFirst)) return;

        Messages.Message("Axle: no path to parking spot.", MessageTypeDefOf.RejectInput, historical: false);
    }

    /// <summary>
    /// Tank-style park: line up on the parking axis (on the nose side to back in, on the tail
    /// side to drive in), rotate to the target heading, then move straight along the axis into
    /// the spot. Scans outward from the spot so the pivot happens where there is actually room,
    /// instead of pivoting next to the spot.
    /// </summary>
    private bool TryParkAlongAxis(VehiclePathingManager manager, IntVec3 goal, Rot4 rot, IntVec3 forward,
        bool reverse) {
        var sign = reverse ? 1 : -1;
        for (var k = 1; k <= 8; k++) {
            var pre = goal + forward * (sign * k);

            // The straight run from here to the spot has to be clear for the body.
            if (!manager.CanFit(vehicle.def, pre, rot)) break;

            if (pre != vehicle.Position) {
                if (!manager.FindPath(vehicle.def, vehicle.props, vehicle.Position, pre, path)) continue;
            } else {
                path.Clear();
            }

            // Only line up here if we can rotate to the target heading on arrival. The approach
            // can be driven forward or in reverse, so require room from both possible facings;
            // ArrivalHeading() is the travel direction, which is opposite the nose when reversing.
            var arrival = ArrivalHeading();
            if (!manager.CanRotateInPlace(vehicle.def, pre, arrival, rot.AsAngle)) continue;
            if (!manager.CanRotateInPlace(vehicle.def, pre, arrival + 180f, rot.AsAngle)) continue;

            // Drop the start cell so we don't turn back toward our own cell center.
            if (path.Count > 0 && path[0] == vehicle.Position) {
                path.RemoveAt(0);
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
            return true;
        }

        return false;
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

    private bool TrySetParkPath(VehiclePathingManager manager, IntVec3 preParkCell, IntVec3 goal, Rot4 rot,
        bool reverse) {
        if (!manager.CanFit(vehicle.def, preParkCell, rot)) {
            return false;
        }

        if (preParkCell != vehicle.Position &&
            !manager.FindPath(vehicle.def, vehicle.props, vehicle.Position, preParkCell, path)) {
            return false;
        }

        if (preParkCell == vehicle.Position) {
            path.Clear();
        }

        // Drop the start cell so we don't turn back toward our own cell center.
        if (path.Count > 0 && path[0] == vehicle.Position) {
            path.RemoveAt(0);
        }

        prePark = preParkCell;
        parkGoal = goal;
        parkRot = rot;
        parkReverse = reverse;
        parking = true;
        parkFinal = false;
        pathIndex = 0;
        Moving = path.Count > 0;
        reversing = false;
        return true;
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