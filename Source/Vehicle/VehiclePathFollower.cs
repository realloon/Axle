using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle;

/// <summary>
/// Continuous pose + waypoint follower for a single vehicle. Keeps a float position and a
/// continuous heading (degrees, 0 = north, increasing toward east) and steers tank-style
/// along the A* waypoints. Grid registration follows the integer cell the pose sits in.
/// </summary>
public class VehiclePathFollower : IExposable
{
    public Vehicle vehicle = null!;
    public Vector3 pos;
    public float heading;

    private readonly List<IntVec3> path = new List<IntVec3>();
    private int pathIndex;
    private bool moving;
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

    public float X => pos.x;
    public float Z => pos.z;
    public float Heading => heading;
    public bool Moving => moving;

    /// <summary>
    /// Draw-time interpolated position. The logical <see cref="pos"/> is advanced once per
    /// game tick; this eases toward it per frame so tick quantization and fast-forward do
    /// not read as stutter (same idea as <see cref="PawnTweener"/>).
    /// </summary>
    public Vector3 DrawPosition
    {
        get
        {
            if (lastTweenFrame == RealTime.frameCount)
            {
                return smoothedPos;
            }
            lastTweenFrame = RealTime.frameCount;

            if (!moving && (smoothedPos - pos).sqrMagnitude < 0.0004f)
            {
                smoothedPos = pos;
                return smoothedPos;
            }

            float tickMult = Find.TickManager != null ? Find.TickManager.TickRateMultiplier : 1f;
            float factor = 0.2f * RealTime.deltaTime * 60f * tickMult;
            if (RealTime.deltaTime > 0.05f)
            {
                factor = Mathf.Min(factor, 1f);
            }
            smoothedPos += (pos - smoothedPos) * Mathf.Clamp01(factor);
            return smoothedPos;
        }
    }

    public VehiclePathFollower()
    {
    }

    public VehiclePathFollower(Vehicle vehicle)
    {
        this.vehicle = vehicle;
    }

    public void Init()
    {
        pos = vehicle.Position.ToVector3Shifted();
        heading = 0f;
        path.Clear();
        pathIndex = 0;
        moving = false;
        reversing = false;
        parking = false;
        parkFinal = false;
        smoothedPos = pos;
        lastTweenFrame = -1;
    }

    public void SetDestination(IntVec3 goal)
    {
        Map map = vehicle.Map;
        if (map == null)
        {
            return;
        }

        VehiclePathingManager manager = map.GetComponent<VehiclePathingManager>();
        if (manager == null)
        {
            return;
        }

        if (manager.FindPath(vehicle.def, vehicle.Props, vehicle.Position, goal, path))
        {
            // The A* path starts at the vehicle's current cell. Drop it so we steer from
            // where we actually are, instead of turning back toward our own cell center
            // when a new order is issued mid-move.
            if (path.Count > 0 && path[0] == vehicle.Position)
            {
                path.RemoveAt(0);
            }

            pathIndex = 0;
            moving = path.Count > 0;
            reversing = false;
            parking = false;
            parkFinal = false;
            if (!moving)
            {
                path.Clear();
            }
        }
        else
        {
            path.Clear();
            pathIndex = 0;
            moving = false;
            reversing = false;
            parking = false;
            parkFinal = false;
            Messages.Message("Axle: no path to target.", MessageTypeDefOf.RejectInput, historical: false);
        }
    }

    public void Stop()
    {
        path.Clear();
        pathIndex = 0;
        moving = false;
        reversing = false;
        parking = false;
        parkFinal = false;
    }

    public void Tick(int delta)
    {
        if (parking && parkFinal)
        {
            TickParkFinal(delta);
            return;
        }

        if (!moving || pathIndex >= path.Count)
        {
            moving = false;
            if (parking)
            {
                parkFinal = true;
                TickParkFinal(delta);
            }
            return;
        }

        VehicleProperties props = vehicle.Props;
        float dt = delta / 60f;
        float maxTurn = props.turnSpeed * dt;
        float step = props.moveSpeed * dt;

        Vector3 target = path[pathIndex].ToVector3Shifted();
        Vector3 to = target - pos;
        to.y = 0f;
        float dist = to.magnitude;

        if (dist < 0.08f)
        {
            pos = new Vector3(target.x, 0f, target.z);
            Advance();
            return;
        }

        float desired = Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg;
        float deltaAngle = Mathf.DeltaAngle(heading, desired);
        float absDelta = Mathf.Abs(deltaAngle);

        if (absDelta <= ForwardAlignThreshold)
        {
            // Facing the waypoint: steer out the last few degrees and drive forward.
            reversing = false;
            heading += Mathf.Clamp(deltaAngle, -maxTurn, maxTurn);
            heading = Mathf.Repeat(heading, 360f);

            Vector3 dir = new Vector3(to.x, 0f, to.z);
            if (dir.sqrMagnitude > 1e-6f)
            {
                dir.Normalize();
            }
            pos += dir * step;
            if (TryArrive(target, step))
            {
                return;
            }
        }
        else if (absDelta > ReverseAngleThreshold && (reversing || !CanRotateInPlace(desired)))
        {
            // The waypoint is behind us and there is no room to pivot (tight garage): back
            // straight out along the current heading instead of turning through the walls.
            // Once reversing, commit to it until the waypoint is no longer behind, otherwise
            // regaining room mid-back-out would pivot us toward the backing direction.
            reversing = true;
            Vector3 forward = new Vector3(Mathf.Sin(heading * Mathf.Deg2Rad), 0f, Mathf.Cos(heading * Mathf.Deg2Rad));
            pos -= forward * step;
            if (TryArrive(target, step))
            {
                return;
            }
        }
        else
        {
            // Pivot in place until roughly facing the waypoint.
            reversing = false;
            heading += Mathf.Clamp(deltaAngle, -maxTurn, maxTurn);
            heading = Mathf.Repeat(heading, 360f);
        }

        UpdateCell();
    }

    private bool TryArrive(Vector3 target, float step)
    {
        if ((pos - target).sqrMagnitude <= step * step)
        {
            pos = new Vector3(target.x, 0f, target.z);
            Advance();
            return true;
        }
        return false;
    }

    private bool CanRotateInPlace(float desiredHeading)
    {
        Map map = vehicle.Map;
        if (map == null)
        {
            return true;
        }
        VehiclePathingManager manager = map.GetComponent<VehiclePathingManager>();
        if (manager == null)
        {
            return true;
        }
        return manager.CanRotateInPlace(vehicle.def, vehicle.Position, heading, desiredHeading);
    }

    /// <summary>
    /// Order a park at <paramref name="goal"/> facing <paramref name="rot"/>. Drives to a
    /// pre-park cell and then moves into the spot along the chosen orientation: a forward park
    /// when the cell behind the spot is clear, otherwise a reverse park (back in) from the cell
    /// in front of it.
    /// </summary>
    public void SetParkOrder(IntVec3 goal, Rot4 rot)
    {
        Map map = vehicle.Map;
        if (map == null)
        {
            return;
        }
        VehiclePathingManager manager = map.GetComponent<VehiclePathingManager>();
        if (manager == null)
        {
            SetDestination(goal);
            return;
        }

        if (!manager.CanFit(vehicle.def, goal, rot))
        {
            Messages.Message("Axle: the vehicle does not fit there.", MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        IntVec3 forward = rot.FacingCell;
        int side = (vehicle.Position.x - goal.x) * forward.x + (vehicle.Position.z - goal.z) * forward.z;

        // Back in when we are in front of the nose direction, drive in when we are behind it.
        bool reverseFirst = side > 0;
        if (TryParkAlongAxis(manager, goal, rot, forward, reverseFirst))
        {
            return;
        }
        if (TryParkAlongAxis(manager, goal, rot, forward, !reverseFirst))
        {
            return;
        }
        if (TrySetParkPath(manager, goal, goal, rot, reverse: reverseFirst))
        {
            return;
        }

        Messages.Message("Axle: no path to parking spot.", MessageTypeDefOf.RejectInput, historical: false);
    }

    /// <summary>
    /// Tank-style park: line up on the parking axis (on the nose side to back in, on the tail
    /// side to drive in), rotate to the target heading, then move straight along the axis into
    /// the spot. Scans outward from the spot so the pivot happens where there is actually room,
    /// instead of pivoting next to the spot.
    /// </summary>
    private bool TryParkAlongAxis(VehiclePathingManager manager, IntVec3 goal, Rot4 rot, IntVec3 forward, bool reverse)
    {
        int sign = reverse ? 1 : -1;
        for (int k = 1; k <= 8; k++)
        {
            IntVec3 pre = goal + forward * (sign * k);

            // The straight run from here to the spot has to be clear for the body.
            if (!manager.CanFit(vehicle.def, pre, rot))
            {
                break;
            }

            if (pre != vehicle.Position)
            {
                if (!manager.FindPath(vehicle.def, vehicle.Props, vehicle.Position, pre, path))
                {
                    continue;
                }
            }
            else
            {
                path.Clear();
            }

            // Only line up here if we can actually rotate to the target heading on arrival.
            float arrival = ArrivalHeading();
            if (!manager.CanRotateInPlace(vehicle.def, pre, arrival, rot.AsAngle))
            {
                continue;
            }

            // Drop the start cell so we don't turn back toward our own cell center.
            if (path.Count > 0 && path[0] == vehicle.Position)
            {
                path.RemoveAt(0);
            }

            prePark = pre;
            parkGoal = goal;
            parkRot = rot;
            parkReverse = reverse;
            parking = true;
            parkFinal = false;
            pathIndex = 0;
            moving = path.Count > 0;
            reversing = false;
            return true;
        }
        return false;
    }

    private float ArrivalHeading()
    {
        if (path.Count == 0)
        {
            return heading;
        }
        IntVec3 last = path[path.Count - 1];
        IntVec3 prev = path.Count >= 2 ? path[path.Count - 2] : vehicle.Position;
        Vector3 d = last.ToVector3Shifted() - prev.ToVector3Shifted();
        if (d.sqrMagnitude < 1e-6f)
        {
            return heading;
        }
        return Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
    }

    private bool TrySetParkPath(VehiclePathingManager manager, IntVec3 preParkCell, IntVec3 goal, Rot4 rot, bool reverse)
    {
        if (!manager.CanFit(vehicle.def, preParkCell, rot))
        {
            return false;
        }
        if (preParkCell != vehicle.Position && !manager.FindPath(vehicle.def, vehicle.Props, vehicle.Position, preParkCell, path))
        {
            return false;
        }

        if (preParkCell == vehicle.Position)
        {
            path.Clear();
        }
        // Drop the start cell so we don't turn back toward our own cell center.
        if (path.Count > 0 && path[0] == vehicle.Position)
        {
            path.RemoveAt(0);
        }

        prePark = preParkCell;
        parkGoal = goal;
        parkRot = rot;
        parkReverse = reverse;
        parking = true;
        parkFinal = false;
        pathIndex = 0;
        moving = path.Count > 0;
        reversing = false;
        return true;
    }

    private void TickParkFinal(int delta)
    {
        VehicleProperties props = vehicle.Props;
        float dt = delta / 60f;
        float maxTurn = props.turnSpeed * dt;
        float step = props.moveSpeed * dt;

        // First align to the final orientation (the pre-park cell is outside the spot, so the
        // pivot has room), then move straight in along that heading.
        float deltaAngle = Mathf.DeltaAngle(heading, parkRot.AsAngle);
        if (Mathf.Abs(deltaAngle) > 1f)
        {
            heading += Mathf.Clamp(deltaAngle, -maxTurn, maxTurn);
            heading = Mathf.Repeat(heading, 360f);
            UpdateCell();
            return;
        }
        heading = parkRot.AsAngle;

        if (prePark == parkGoal)
        {
            UpdateCell();
            FinishPark();
            return;
        }

        Vector3 target = parkGoal.ToVector3Shifted();
        if ((target - pos).sqrMagnitude < 0.0004f)
        {
            pos = new Vector3(target.x, 0f, target.z);
            UpdateCell();
            FinishPark();
            return;
        }

        Vector3 forward = new Vector3(Mathf.Sin(heading * Mathf.Deg2Rad), 0f, Mathf.Cos(heading * Mathf.Deg2Rad));
        pos += forward * (parkReverse ? -step : step);

        if ((pos - target).sqrMagnitude <= step * step)
        {
            pos = new Vector3(target.x, 0f, target.z);
        }
        UpdateCell();
    }

    private void FinishPark()
    {
        parking = false;
        parkFinal = false;
        path.Clear();
        pathIndex = 0;
        moving = false;
        reversing = false;
    }

    private void Advance()
    {
        pathIndex++;
        if (pathIndex >= path.Count)
        {
            moving = false;
        }
        UpdateCell();
    }

    private void UpdateCell()
    {
        if (vehicle == null || !vehicle.Spawned)
        {
            return;
        }
        IntVec3 cell = pos.ToIntVec3();
        if (!cell.InBounds(vehicle.Map))
        {
            return;
        }
        if (cell != vehicle.Position)
        {
            vehicle.Position = cell;
        }
    }

    public void ExposeData()
    {
        Scribe_Values.Look(ref pos.x, "posX", 0f);
        Scribe_Values.Look(ref pos.z, "posZ", 0f);
        Scribe_Values.Look(ref heading, "heading", 0f);

        if (Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            path.Clear();
            pathIndex = 0;
            moving = false;
            smoothedPos = pos;
            lastTweenFrame = -1;
        }
    }
}
