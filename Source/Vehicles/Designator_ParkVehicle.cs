using UnityEngine;
using RimWorld;
using Verse;
using Verse.Sound;

namespace Axle.Vehicles;

/// <summary>
/// Building-style placement for parking a vehicle: move the mouse to choose the spot, press
/// Q/E to rotate the footprint one orientation step (45 degrees), left-click to commit. The
/// orientation is a motion bucket, matching the headings a stopped vehicle can actually keep.
/// </summary>
// ReSharper disable once InconsistentNaming
public class Designator_ParkVehicle : Designator {
    private readonly Vehicle vehicle;
    private int placingBucket;

    public Designator_ParkVehicle(Vehicle vehicle) {
        this.vehicle = vehicle;
        defaultLabel = "Park";
        defaultDesc = "Choose a parking spot and orientation. Q/E rotates the footprint.";
        icon = TexCommand.Install;
        soundSucceeded = SoundDefOf.Designate_PlaceBuilding;
        useMouseIcon = true;
    }

    private int Buckets => Mathf.Max(1, vehicle.props.orientationBuckets);

    public override AcceptanceReport CanDesignateCell(IntVec3 c) {
        if (vehicle is not { Spawned: true } || vehicle.Map != Map) {
            return "The vehicle is gone.";
        }

        if (!c.InBounds(Map)) {
            return "Out of bounds.";
        }

        if (!vehicle.CanParkAt(c, placingBucket)) {
            return "The vehicle does not fit here.";
        }

        return AcceptanceReport.WasAccepted;
    }

    public override void DesignateSingleCell(IntVec3 c) {
        vehicle.follower.SetParkOrder(c, placingBucket);
        Find.DesignatorManager.Deselect();
    }

    public override void Selected() {
        placingBucket = Mathf.RoundToInt(Mathf.Repeat(vehicle.follower.Heading, 360f) / (360f / Buckets)) % Buckets;
    }

    public override void SelectedProcessInput(Event ev) {
        base.SelectedProcessInput(ev);
        if (KeyBindingDefOf.Designator_RotateRight.KeyDownEvent) {
            placingBucket = (placingBucket + 1) % Buckets;
            SoundDefOf.DragSlider.PlayOneShotOnCamera();
        }

        // ReSharper disable once InvertIf
        if (KeyBindingDefOf.Designator_RotateLeft.KeyDownEvent) {
            placingBucket = (placingBucket + Buckets - 1) % Buckets;
            SoundDefOf.DragSlider.PlayOneShotOnCamera();
        }
    }

    public override void SelectedUpdate() {
        base.SelectedUpdate();
        var c = UI.MouseCell();
        if (!c.InBounds(Map)) {
            return;
        }

        var ok = CanDesignateCell(c).Accepted;
        var ghostCol = ok ? Designator_Place.CanPlaceColor : Designator_Place.CannotPlaceColor;

        // Draw the vehicle's own sprite turned to the exact placement heading: the sprite is four-way,
        // so pick the nearest cardinal and pass the leftover angle, the same way the vehicle draws.
        var angle = placingBucket * (360f / Buckets);
        var cardinal = new Rot4(Mathf.RoundToInt(Mathf.Repeat(angle, 360f) / 90f) % 4);
        var ghost = GhostUtility.GhostGraphicFor(vehicle.def.graphic, vehicle.def, ghostCol);
        var loc = GenThing.TrueCenter(c, cardinal, vehicle.def.size, AltitudeLayer.Blueprint.AltitudeFor());
        ghost.DrawFromDef(loc, cardinal, vehicle.def, angle - cardinal.AsAngle);
        GenDraw.DrawInteractionCells(vehicle.def, c, cardinal);
    }

    public override bool CanRemainSelected() {
        return vehicle is { Spawned: true } && vehicle.Map == Map;
    }
}
