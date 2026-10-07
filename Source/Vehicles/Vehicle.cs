using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using Verse;
using Axle.Pathing;

namespace Axle.Vehicles;

/// <summary>
/// A player-driven land vehicle: a thin <see cref="ThingWithComps"/> owning a continuous pose and rendering,
/// with routing delegated to <see cref="VehiclePathingManager"/>. No Pawn or Building semantics.
/// </summary>
[UsedImplicitly]
public class Vehicle : ThingWithComps, IRenameable {
    public VehicleProperties props = new();
    public VehiclePathFollower follower;

    /// <summary>The player's name for this vehicle, absent until they give it one.</summary>
    private string? vehicleName;

    /// <summary>Named as vanilla's shuttle is, so the name follows the vehicle onto the world map and back.</summary>
    public string RenamableLabel {
        get => vehicleName ?? BaseLabel;
        set => vehicleName = value;
    }

    public string BaseLabel => def.LabelCap;

    public string InspectLabel => RenamableLabel;

    public override string Label => RenamableLabel;

    /// <summary>Invisible blockers over this vehicle's footprint while it is stopped.</summary>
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

        // Not Thing.SetFaction: that refuses unless def.CanHaveFaction, true only for Pawns and Buildings.
        // factionInt is what Thing.Faction reads and what Thing.ExposeData saves.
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
        // The dynamic drawer only ever asks for the draw phase, so a realtime thing draws its own shadow here.
        if (phase != DrawPhase.Draw) return;

        var heading = follower.Heading;
        var rot = Rotation;

        // The body's own footprint, not the sprite's square canvas, so the shadow is as long as the vehicle is.
        VehicleShadow.Draw(drawLoc, heading, def.size);

        // Pass the leftover angle so the body keeps turning between the four sprites.
        Graphic.Draw(drawLoc, rot, this, heading - rot.AsAngle);

        if (VehicleTurrets.For(def) is not { } turret) {
            return;
        }

        // The body's own frame, so that between a pair of mirrored sprites the same offset means the same place on
        // the vehicle. Turning right round is what puts it on screen.
        var offset = rot.IsHorizontal ? props.turretOffsetHorizontal : props.turretOffsetVertical;
        var local = new Vector3(rot == Rot4.West ? -offset.x : offset.x, 0f, offset.y);

        // The turret's own centre goes on the body's ring, so that turning the turret - now or later, by its own
        // aim - turns it about its mount instead of swinging the mount around the ring.
        // A hair above the body: both are coplanar quads, and the turret has to win the depth test.
        var turretPos = drawLoc + Quaternion.Euler(0f, heading, 0f) * local;
        turretPos.y += 0.01f;
        var matrix = Matrix4x4.TRS(turretPos, Quaternion.Euler(0f, heading, 0f),
            new Vector3(props.turretDrawSize.x, 1f, props.turretDrawSize.y));
        Graphics.DrawMesh(MeshPool.plane10, matrix, turret, 0);
    }

    /// <summary>
    /// Snaps <see cref="Thing.Rotation"/> to the nearest cardinal, with a dead-band against sprite flicker at
    /// the 45 degree boundaries. Setting Rotation is also what re-registers the 3x5 or 5x3 footprint.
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
        // First, before everything the comps contribute: parking is what a vehicle is asked to do most.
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