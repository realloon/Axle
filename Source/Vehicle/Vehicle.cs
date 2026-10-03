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

    private const float RotSwitchHysteresis = 6f;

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
        UpdateRotation();
    }

    public override void DynamicDrawPhaseAt(DrawPhase phase, Vector3 drawLoc, bool flip = false)
    {
        if (phase == DrawPhase.Draw)
        {
            // The directional sprite is chosen from Thing.Rotation; the leftover angle is
            // passed as extraRotation so the body still turns continuously.
            float heading = follower?.Heading ?? 0f;
            Rot4 rot = Rotation;
            Graphic.Draw(drawLoc, rot, this, heading - rot.AsAngle);
        }
    }

    /// <summary>
    /// Snaps <see cref="Thing.Rotation"/> to the nearest cardinal for the current heading, with
    /// a small dead-band so jitter near the 45 degree boundaries cannot flicker the sprite.
    /// Setting Rotation re-registers the multi-cell footprint (3x5 N/S, 5x3 E/W) in the grids,
    /// so the occupied rect always matches the direction the vehicle is actually facing.
    /// </summary>
    private void UpdateRotation()
    {
        float heading = follower?.Heading ?? 0f;
        Rot4 rot = Rotation;
        float diff = Mathf.DeltaAngle(rot.AsAngle, heading);
        while (diff > 45f + RotSwitchHysteresis)
        {
            rot = new Rot4(rot.AsInt + 1);
            diff -= 90f;
        }
        while (diff < -(45f + RotSwitchHysteresis))
        {
            rot = new Rot4(rot.AsInt - 1);
            diff += 90f;
        }
        if (rot != Rotation)
        {
            Rotation = rot;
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
