using System.Runtime.InteropServices;
using UnityEngine;
using RimWorld;
using Verse;
using Axle.Pathing;

namespace Axle.Vehicles;

public class VehiclePathFollower : IExposable {
    public readonly record struct Hold(Vehicle Other, Vector3 Crossing);

    private readonly List<VehicleStep> steps = [];
    private readonly Vehicle vehicle = null!;
    private Vector3 pos;
    private float heading;
    private float actionStartHeading;
    private float arcProgress;
    private bool parking;
    private IntVec3 parkGoal = IntVec3.Invalid;
    private int parkBucket;
    private bool hasPending;
    private bool pendingParking;
    private int pendingParkBucket;
    private bool waitingForReplan;
    private IntVec3 pendingGoal;
    private IntVec3 moveGoal = IntVec3.Invalid;
    private long plannedTerrainRevision;
    private int plannedParkedRevision;
    private readonly List<Hold> holds = [];
    private Vector3 lastTickPos;
    private Vector3 smoothedPos;
    private int lastTweenFrame = -1;

    public bool Moving { get; private set; }
    public bool HasPending => hasPending;
    public int PathIndex { get; private set; }

    public Vector3 Position => pos;

    public float Heading => heading;

    /// <summary>
    /// Cells per second covered over the previous tick. Measured rather than read from the vehicle's move
    /// speed, because turning on the spot and sharp arcs move at different linear speeds.
    /// </summary>
    public float Speed { get; private set; }

    public IReadOnlyList<VehicleStep> Steps => steps;

    public bool MatchesPending(IntVec3 goal) => hasPending && goal == pendingGoal;

    public bool TryGetActiveArc(out VehicleStep arc, out float progress) {
        if (Moving && PathIndex < steps.Count && steps[PathIndex].Kind == VehicleStepKind.ArcTo) {
            arc = steps[PathIndex];
            progress = arcProgress;
            return true;
        }

        arc = default;
        progress = 0f;
        return false;
    }

    public void AddHold(Hold hold) => holds.Add(hold);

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

            if (!Moving && (smoothedPos - pos).sqrMagnitude < 0.0004f) {
                smoothedPos = pos;
                return smoothedPos;
            }

            var tickMult = Find.TickManager != null ? Find.TickManager.TickRateMultiplier : 1f;
            var factor = 0.2f * RealTime.deltaTime * 60f * tickMult;
            smoothedPos += (pos - smoothedPos) * Math.Clamp(factor, 0f, 1f);
            return smoothedPos;
        }
    }

    public VehiclePathFollower() {
    }

    public VehiclePathFollower(Vehicle vehicle) {
        this.vehicle = vehicle;
    }

    public void Init() {
        pos = vehicle.Position.ToVector3Shifted();
        heading = 0f;
        actionStartHeading = 0f;
        arcProgress = 0f;
        steps.Clear();
        PathIndex = 0;
        Moving = false;
        parking = false;
        hasPending = false;
        moveGoal = IntVec3.Invalid;
        holds.Clear();
        smoothedPos = pos;
        lastTickPos = pos;
        Speed = 0f;
        lastTweenFrame = -1;
    }

    /// <summary>
    /// Points a standing vehicle at an absolute heading. Only for posing it as it appears - driving sets its
    /// own heading - and it must be called after spawning, because <see cref="Init"/> faces north.
    /// </summary>
    public void SetHeading(float angle) => heading = angle;

    public void SetDestination(IntVec3 goal) {
        var manager = vehicle.Map?.GetComponent<VehiclePathingManager>();
        if (manager == null) return;

        holds.Clear();
        hasPending = true;
        pendingGoal = goal;
        moveGoal = goal;
        pendingParking = false;
        waitingForReplan = false;
        parking = false;
        manager.ReleasePark(vehicle);
        manager.RequestPath(this, vehicle, goal);

        // Deliberately keep replaying the current plan until the new one arrives. A re-issued order
        // must not read as "stopped" for a tick: that would grow walls under a moving vehicle and make
        // rapid order spam (MOBA-style) thrash the parked layer.
    }

    public bool SetParkOrder(IntVec3 goal, int bucket) {
        var map = vehicle.Map;
        if (map == null) return false;

        var manager = map.GetComponent<VehiclePathingManager>();
        if (manager == null) {
            SetDestination(goal);
            return true;
        }

        bucket = VehicleNavigationGrid.NormalizeBucket(bucket);
        if (!manager.CanPark(vehicle, goal, bucket)) {
            Messages.Message("Axle_DoesNotFit".Translate(), MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }

        holds.Clear();
        hasPending = true;
        pendingGoal = goal;
        pendingParking = true;
        pendingParkBucket = bucket;
        waitingForReplan = false;
        manager.ClaimPark(vehicle, goal, bucket);
        manager.RequestPath(this, vehicle, goal, bucket);
        return true;
    }

    public void OnPlanFound(IntVec3 goal, List<VehicleStep> plan, bool found, long terrainRevision,
        int parkedRevision) {
        if (!hasPending || goal != pendingGoal) return;

        var wasReplan = waitingForReplan;
        var wasPendingPark = pendingParking;
        var requestedParkBucket = pendingParkBucket;
        hasPending = false;
        pendingParking = false;
        waitingForReplan = false;

        if (!found) {
            if (wasPendingPark) {
                parking = false;
                vehicle.Map?.GetComponent<VehiclePathingManager>()?.ReleasePark(vehicle);
                vehicle.GetComp<CompVehicleWorldTravel>()?.AbortDeparture();
            }

            if (wasReplan) {
                steps.Clear();
                PathIndex = 0;
                Moving = false;
                holds.Clear();
            }

            // Keep any already-running move order intact when a new click is unreachable (e.g. a wall),
            // instead of slamming on the brakes sideways mid-corner.
            Messages.Message("Axle_NoPath".Translate(), MessageTypeDefOf.RejectInput, historical: false);
            return;
        }

        plannedTerrainRevision = terrainRevision;
        plannedParkedRevision = parkedRevision;

        parking = wasPendingPark;
        if (parking) {
            parkGoal = goal;
            parkBucket = requestedParkBucket;
            moveGoal = IntVec3.Invalid;
        }

        steps.Clear();
        PathIndex = 0;
        Moving = false;
        holds.Clear();

        steps.AddRange(plan);
        Moving = steps.Count > 0;
        if (Moving) {
            Latch();
            return;
        }

        if (parking) {
            FinishPark();
        }
    }

    public void Tick(int delta) {
        Speed = (pos - lastTickPos).magnitude * GenTicks.TicksPerRealSecond / Math.Max(1, delta);
        lastTickPos = pos;

        if (!Moving || waitingForReplan || IsHeld() || ReplanIfBlocked()) return;

        var dt = delta / 60f;
        switch (steps[PathIndex].Kind) {
            case VehicleStepKind.DriveTo or VehicleStepKind.ReverseTo:
                Drive(dt);
                break;
            case VehicleStepKind.ArcTo:
                DriveArc(dt);
                break;
            case VehicleStepKind.RotateTo:
                Rotate(dt);
                break;
        }

        UpdateCell();
    }

    private void Rotate(float dt) {
        var target = steps[PathIndex].Heading;
        var delta = Mathf.DeltaAngle(heading, target);
        var maxTurn = vehicle.props.turnSpeed * dt;
        if (MathF.Abs(delta) <= MathF.Max(maxTurn, 0.01f)) {
            heading = Mathf.Repeat(target, 360f);
            Advance();
            return;
        }

        heading = Mathf.Repeat(heading + Math.Clamp(delta, -maxTurn, maxTurn), 360f);
    }

    private void Drive(float dt) {
        var step = steps[PathIndex];
        var target = new Vector3(step.Target.x, 0f, step.Target.y);
        var move = vehicle.props.moveSpeed * dt;
        var to = target - pos;
        to.y = 0f;
        var dist = to.magnitude;

        if (dist <= move || dist < 0.0001f) {
            pos = target;
            Advance();
            return;
        }

        pos += to / dist * move;
    }

    private void DriveArc(float dt) {
        var step = steps[PathIndex];
        var arcLen = step.ArcLength;
        if (arcLen < 0.0001f) {
            pos = new Vector3(step.Target.x, 0f, step.Target.y);
            heading = Mathf.Repeat(step.Heading, 360f);
            Advance();
            return;
        }

        // Respect both linear speed and angular turn rate so tight arcs never spin faster than turnSpeed.
        var arcSpeed = MathF.Min(vehicle.props.moveSpeed,
            float.DegreesToRadians(vehicle.props.turnSpeed) * step.ArcRadius);
        arcProgress += arcSpeed * dt / arcLen;
        if (arcProgress >= 1f) {
            pos = new Vector3(step.Target.x, 0f, step.Target.y);
            heading = Mathf.Repeat(step.Heading, 360f);
            Advance();
            return;
        }

        step.EvaluateArc(arcProgress, out var p, out var h);
        pos = new Vector3(p.x, 0f, p.y);
        heading = Mathf.Repeat(h, 360f);
    }

    private void Latch() {
        actionStartHeading = heading;
        arcProgress = 0f;
    }

    private void Advance() {
        PathIndex += 1;
        if (PathIndex >= steps.Count) {
            Moving = false;
            if (parking) {
                FinishPark();
            }

            return;
        }

        Latch();
    }

    private void FinishPark() {
        parking = false;
        steps.Clear();
        PathIndex = 0;
        Moving = false;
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
        if (manager == null || !Moving || PathIndex >= steps.Count) return false;

        if (manager.TerrainRevision == plannedTerrainRevision && manager.ParkedRevision == plannedParkedRevision) {
            return false;
        }

        if (!NextActionValid(manager)) return Replan(manager);

        plannedTerrainRevision = manager.TerrainRevision;
        plannedParkedRevision = manager.ParkedRevision;
        return false;
    }

    private bool NextActionValid(VehiclePathingManager manager) {
        var step = steps[PathIndex];
        return step.Kind switch {
            VehicleStepKind.DriveTo or VehicleStepKind.ReverseTo =>
                manager.ValidateDrive(vehicle, new Vector2(pos.x, pos.z), step.Target, step.Heading),
            VehicleStepKind.ArcTo =>
                manager.ValidateArc(vehicle, step, arcProgress),
            VehicleStepKind.RotateTo =>
                manager.ValidateRotate(vehicle, vehicle.Position, actionStartHeading, step.Heading),
            _ => true,
        };
    }

    private bool Replan(VehiclePathingManager manager) {
        if (hasPending) return false;

        if (parking) {
            if (!manager.CanPark(vehicle, parkGoal, parkBucket)) {
                parking = false;
                steps.Clear();
                PathIndex = 0;
                Moving = false;
                holds.Clear();
                manager.ReleasePark(vehicle);
                vehicle.GetComp<CompVehicleWorldTravel>()?.AbortDeparture();
                Messages.Message("Axle_DoesNotFit".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return true;
            }

            hasPending = true;
            pendingGoal = parkGoal;
            pendingParking = true;
            pendingParkBucket = parkBucket;
            waitingForReplan = true;
            manager.RequestPath(this, vehicle, parkGoal, parkBucket);
            return true;
        }

        hasPending = true;
        pendingGoal = moveGoal;
        pendingParking = false;
        waitingForReplan = true;
        manager.RequestPath(this, vehicle, moveGoal);
        return true;
    }

    private bool IsHeld() {
        var mine = new Vector2(pos.x, pos.z);
        var myReach = Math.Max(vehicle.def.size.x, vehicle.def.size.z) / 2f;

        foreach (var hold in CollectionsMarshal.AsSpan(holds)) {
            var other = hold.Other;
            if (other is not { Spawned: true }) continue;

            var reach = myReach + Math.Max(other.def.size.x, other.def.size.z) / 2f;
            if ((pos - hold.Crossing).sqrMagnitude > reach * reach) continue;

            var theirs = new Vector2(other.follower.Position.x, other.follower.Position.z);
            if (BodyOverlap.Overlap(mine, heading, vehicle.def.size, theirs, other.follower.Heading, other.def.size)) {
                return true;
            }
        }

        return false;
    }

    private void UpdateCell() {
        if (vehicle is not { Spawned: true }) return;

        var cell = pos.ToIntVec3();
        if (!cell.InBounds(vehicle.Map)) return;

        if (cell != vehicle.Position) {
            vehicle.Position = cell;
        }
    }

    public void ExposeData() {
        Scribe_Values.Look(ref pos.x, "posX");
        Scribe_Values.Look(ref pos.z, "posZ");
        Scribe_Values.Look(ref heading, "heading");

        if (Scribe.mode != LoadSaveMode.PostLoadInit) return;

        steps.Clear();
        PathIndex = 0;
        Moving = false;
        hasPending = false;
        pendingParking = false;
        waitingForReplan = false;
        parking = false;
        arcProgress = 0f;
        smoothedPos = pos;
        lastTickPos = pos;
        Speed = 0f;
        lastTweenFrame = -1;
    }
}