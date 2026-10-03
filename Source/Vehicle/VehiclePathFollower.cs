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
            pathIndex = 0;
            moving = path.Count > 1;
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
            Messages.Message("Axle: no path to target.", MessageTypeDefOf.RejectInput, historical: false);
        }
    }

    public void Stop()
    {
        path.Clear();
        pathIndex = 0;
        moving = false;
    }

    public void Tick(int delta)
    {
        if (!moving || pathIndex >= path.Count)
        {
            moving = false;
            return;
        }

        VehicleProperties props = vehicle.Props;
        float dt = delta / 60f;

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
        float maxTurn = props.turnSpeed * dt;
        heading += Mathf.Clamp(Mathf.DeltaAngle(heading, desired), -maxTurn, maxTurn);
        heading = Mathf.Repeat(heading, 360f);

        // Pivot in place until roughly facing the waypoint, then steer straight at it.
        // Translating while badly misaligned makes the vehicle orbit the waypoint.
        if (Mathf.Abs(Mathf.DeltaAngle(heading, desired)) <= 15f)
        {
            float step = props.moveSpeed * dt;
            Vector3 dir = new Vector3(to.x, 0f, to.z);
            if (dir.sqrMagnitude > 1e-6f)
            {
                dir.Normalize();
            }
            pos += dir * step;

            if ((pos - target).sqrMagnitude <= step * step)
            {
                pos = new Vector3(target.x, 0f, target.z);
                Advance();
                return;
            }
        }

        UpdateCell();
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
