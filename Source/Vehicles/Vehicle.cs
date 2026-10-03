using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using Verse;
using Axle.Pathing;

namespace Axle.Vehicles;

/// <summary>
/// A player-driven land vehicle. This is deliberately a thin <see cref="ThingWithComps"/>:
/// it owns only a continuous pose (via <see cref="VehiclePathFollower"/>) and rendering, and
/// delegates routing to <see cref="VehiclePathingManager"/>. No Pawn/Building semantics.
/// </summary>
[UsedImplicitly]
public class Vehicle : ThingWithComps {
    public VehicleProperties props = new();
    public VehiclePathFollower follower;

    private const float RotSwitchHysteresis = 6f;

    public Vehicle() {
        follower = new VehiclePathFollower(this);
    }

    public bool CanParkAt(IntVec3 cell, Rot4 rot) {
        var map = Map;
        if (map == null) {
            return false;
        }

        var manager = map.GetComponent<VehiclePathingManager>();
        return manager == null || manager.CanFit(def, cell, rot);
    }

    public override Vector3 DrawPos {
        get {
            var p = follower.DrawPosition;
            return new Vector3(p.x, AltitudeLayer.BuildingOnTop.AltitudeFor(), p.z);
        }
    }

    public override void SpawnSetup(Map map, bool respawningAfterLoad) {
        base.SpawnSetup(map, respawningAfterLoad);

        props = def.GetModExtension<VehicleProperties>() ?? new VehicleProperties();

        if (!respawningAfterLoad) {
            follower.Init();
        }

        map.GetComponent<VehiclePathingManager>()?.Precache(def, props);
    }

    protected override void Tick() {
        base.Tick();
        follower.Tick(1);
        UpdateRotation();
    }

    public override void DynamicDrawPhaseAt(DrawPhase phase, Vector3 drawLoc, bool flip = false) {
        if (phase != DrawPhase.Draw) return;

        // The directional sprite is chosen from Thing.Rotation; the leftover angle is
        // passed as extraRotation so the body still turns continuously.
        var heading = follower.Heading;
        var rot = Rotation;
        Graphic.Draw(drawLoc, rot, this, heading - rot.AsAngle);
    }

    /// <summary>
    /// Snaps <see cref="Thing.Rotation"/> to the nearest cardinal for the current heading, with
    /// a small dead-band so jitter near the 45 degree boundaries cannot flicker the sprite.
    /// Setting Rotation re-registers the multi-cell footprint (3x5 N/S, 5x3 E/W) in the grids,
    /// so the occupied rect always matches the direction the vehicle is actually facing.
    /// </summary>
    private void UpdateRotation() {
        var heading = follower.Heading;
        var rot = Rotation;
        var diff = Mathf.DeltaAngle(rot.AsAngle, heading);
        while (diff > 45f + RotSwitchHysteresis) {
            rot = new Rot4(rot.AsInt + 1);
            diff -= 90f;
        }

        while (diff < -(45f + RotSwitchHysteresis)) {
            rot = new Rot4(rot.AsInt - 1);
            diff += 90f;
        }

        if (rot != Rotation) {
            Rotation = rot;
        }
    }

    public override IEnumerable<Gizmo> GetGizmos() {
        foreach (var gizmo in base.GetGizmos()) {
            yield return gizmo;
        }

        yield return new Command_Action {
            defaultLabel = "Park",
            defaultDesc = "Choose a parking spot and orientation. Q/E rotates the footprint.",
            icon = TexCommand.Install,
            action = delegate {
                if (Spawned) {
                    Find.DesignatorManager.Select(new Designator_ParkVehicle(this));
                }
            },
        };

        if (follower.Moving) {
            yield return new Command_Action {
                defaultLabel = "Stop",
                defaultDesc = "Stop the vehicle.",
                icon = TexCommand.ClearPrioritizedWork,
                action = delegate { follower.Stop(); },
            };
        }
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_Deep.Look(ref follower, "follower", this);

        if (Scribe.mode != LoadSaveMode.PostLoadInit) return;

        props = def.GetModExtension<VehicleProperties>() ?? new VehicleProperties();
    }
}
