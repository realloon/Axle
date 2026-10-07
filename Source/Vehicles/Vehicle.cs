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
public class Vehicle : ThingWithComps, IRenameable {
    public VehicleProperties props = new();
    public VehiclePathFollower follower;

    /// <summary>The player's own name for this vehicle, absent until they give it one.</summary>
    private string? vehicleName;

    /// <summary>
    /// Same shape as vanilla's shuttle: a vehicle may be named, and every display asks this, so the name
    /// follows it onto the world map and back.
    /// </summary>
    public string RenamableLabel {
        get => vehicleName ?? BaseLabel;
        set => vehicleName = value;
    }

    /// <summary>What it is called before anyone names it, as the shuttle reports its def label.</summary>
    public string BaseLabel => def.LabelCap;

    public string InspectLabel => RenamableLabel;

    public override string Label => RenamableLabel;

    /// <summary>Invisible blockers spawned on this vehicle's footprint while it is stopped.</summary>
    public List<Thing> parkedBlockers = [];

    private const float RotSwitchHysteresis = 6f;

    public Vehicle() {
        follower = new VehiclePathFollower(this);
    }

    public bool CanParkAt(IntVec3 cell, int bucket) {
        var map = Map;
        if (map == null) {
            return false;
        }

        var manager = map.GetComponent<VehiclePathingManager>();
        return manager == null || manager.CanPark(this, cell, bucket);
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

        // A vehicle belongs to the player, the way a shuttle does. Not Thing.SetFaction: that refuses unless
        // def.CanHaveFaction, which is true only for Pawns and Buildings, and a vehicle is neither. factionInt
        // is what Thing.Faction reads and what Thing.ExposeData saves.
        factionInt = Faction.OfPlayer;

        var manager = map.GetComponent<VehiclePathingManager>();
        manager?.Precache(def, props);
        manager?.Register(this);
    }

    public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish) {
        Map?.GetComponent<VehiclePathingManager>()?.Unregister(this);
        base.DeSpawn(mode);
    }

    protected override void Tick() {
        base.Tick();
        follower.Tick(1);
        UpdateRotation();
    }

    public override void DynamicDrawPhaseAt(DrawPhase phase, Vector3 drawLoc, bool flip = false) {
        if (phase != DrawPhase.Draw) return;

        // Pass the leftover angle so the body keeps turning between the four sprites.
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
        // First, before everything the comps contribute: a vehicle is parked far more often than anything else
        // is done with it, and a command that moves around is a command the player has to hunt for.
        yield return new Command_Action {
            defaultLabel = "Axle_Park".Translate(),
            defaultDesc = "Axle_ParkDesc".Translate(),
            icon = TexCommand.Install,
            hotKey = KeyBindingDefOf.Misc1,
            // A vehicle on its way out of the map must not be re-parked: the trip owns its pathing.
            Disabled = this.GetComp<CompVehicleWorldTravel>()?.Departing == true,
            disabledReason = "Axle_DepartDisabled".Translate(),
            action = delegate {
                if (Spawned) {
                    Find.DesignatorManager.Select(new Designator_ParkVehicle(this));
                }
            },
        };

        foreach (var gizmo in base.GetGizmos()) {
            yield return gizmo;
        }
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_Values.Look(ref vehicleName, "vehicleName");
        Scribe_Deep.Look(ref follower, "follower", this);
        Scribe_Collections.Look(ref parkedBlockers, "parkedBlockers", LookMode.Reference);

        if (Scribe.mode != LoadSaveMode.PostLoadInit) return;

        parkedBlockers ??= [];
        props = def.GetModExtension<VehicleProperties>() ?? new VehicleProperties();
    }
}