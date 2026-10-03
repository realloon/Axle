using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle;

/// <summary>
/// A player-driven land vehicle. This is deliberately a thin <see cref="ThingWithComps"/>:
/// it owns only a continuous pose (via <see cref="VehiclePathFollower"/>) and rendering, and
/// delegates routing to <see cref="VehiclePathingManager"/>. No Pawn/Building semantics.
/// </summary>
public class Vehicle : ThingWithComps
{
    public VehicleProperties Props = null!;
    public VehiclePathFollower follower = null!;

    public override Vector3 DrawPos
    {
        get
        {
            if (follower == null)
            {
                return base.DrawPos;
            }
            Vector3 p = follower.DrawPosition;
            return new Vector3(p.x, Altitudes.AltitudeFor(AltitudeLayer.BuildingOnTop), p.z);
        }
    }

    public override void SpawnSetup(Map map, bool respawningAfterLoad)
    {
        base.SpawnSetup(map, respawningAfterLoad);

        Props = def.GetModExtension<VehicleProperties>() ?? new VehicleProperties();
        if (follower == null)
        {
            follower = new VehiclePathFollower(this);
        }
        follower.vehicle = this;

        if (!respawningAfterLoad)
        {
            follower.Init();
        }

        map.GetComponent<VehiclePathingManager>()?.Precache(def, Props);
    }

    protected override void Tick()
    {
        base.Tick();
        follower?.Tick(1);
    }

    public override void DynamicDrawPhaseAt(DrawPhase phase, Vector3 drawLoc, bool flip = false)
    {
        if (phase == DrawPhase.Draw)
        {
            // Pick the nearest directional sprite, then rotate it by the leftover angle so
            // the body still turns continuously instead of snapping between quadrants.
            float heading = follower?.Heading ?? 0f;
            Rot4 rot = Rot4.FromAngleFlat(heading);
            Graphic.Draw(drawLoc, rot, this, heading - rot.AsAngle);
        }
    }

    public override IEnumerable<Gizmo> GetGizmos()
    {
        foreach (Gizmo gizmo in base.GetGizmos())
        {
            yield return gizmo;
        }

        yield return new Command_Target
        {
            defaultLabel = "Move here",
            defaultDesc = "Drive the vehicle to the selected cell.",
            icon = TexCommand.Attack,
            targetingParams = TargetingParameters.ForCell(),
            action = delegate (LocalTargetInfo target)
            {
                follower?.SetDestination(target.Cell);
            },
        };

        if (follower != null && follower.Moving)
        {
            yield return new Command_Action
            {
                defaultLabel = "Stop",
                defaultDesc = "Stop the vehicle.",
                icon = TexCommand.ClearPrioritizedWork,
                action = delegate
                {
                    follower.Stop();
                },
            };
        }
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Deep.Look(ref follower, "follower", this);

        if (Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            Props = def.GetModExtension<VehicleProperties>() ?? new VehicleProperties();
            if (follower == null)
            {
                follower = new VehiclePathFollower(this);
            }
            follower.vehicle = this;
        }
    }
}
