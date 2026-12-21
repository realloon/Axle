using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using Verse;
using Axle.Pathing;

namespace Axle.Vehicles;

[UsedImplicitly]
public class Vehicle : ThingWithComps, IRenameable {
    public VehicleProperties props = new();
    public VehiclePathFollower follower;

    private string? vehicleName;

    public string RenamableLabel {
        get => vehicleName ?? BaseLabel;
        set => vehicleName = value;
    }

    public string BaseLabel => def.LabelCap;

    public string InspectLabel => RenamableLabel;

    public override string Label => RenamableLabel;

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
            // Above Item, ItemImportant (corpses) and LayingPawn, while staying below Projectile and standing Pawn.
            return new Vector3(p.x, AltitudeLayer.PawnRope.AltitudeFor(1f), p.z);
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

        VehicleShadow.Draw(drawLoc, heading, def.size);
        Graphic.Draw(drawLoc, rot, this, heading - rot.AsAngle);
        GetComp<CompVehicleWeapons>()?.DrawTurrets(drawLoc, heading, rot);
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
            // Thing.Rotation only refreshes thingGrid, not coverGrid.
            var map = Spawned ? Map : null;
            map?.coverGrid.DeRegister(this);
            Rotation = rot;
            map?.coverGrid.Register(this);
        }
    }

    public override IEnumerable<Gizmo> GetGizmos() {
        yield return new Command_Action {
            defaultLabel = "Axle_Park".Translate(),
            defaultDesc = "Axle_ParkDesc".Translate(),
            icon = TexCommand.Install,
            hotKey = KeyBindingDefOf.Misc1,
            Disabled = GetComp<CompVehicleWorldTravel>()?.Departing == true,
            disabledReason = "Axle_DepartDisabled".Translate(),
            action = () => {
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