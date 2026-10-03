using UnityEngine;
using RimWorld;
using Verse;
using Verse.Sound;

namespace Axle.Vehicles;

/// <summary>
/// Building-style placement for parking a vehicle: move the mouse to choose the spot, press
/// Q/E to rotate the footprint, left-click to commit. The vehicle then drives to a pre-park
/// cell and backs (or drives) into the spot along the chosen orientation.
/// </summary>
// ReSharper disable once InconsistentNaming
public class Designator_ParkVehicle : Designator {
    private readonly Vehicle vehicle;
    private Rot4 placingRot = Rot4.North;

    public Designator_ParkVehicle(Vehicle vehicle) {
        this.vehicle = vehicle;
        defaultLabel = "Park";
        defaultDesc = "Choose a parking spot and orientation. Q/E rotates the footprint.";
        icon = TexCommand.Install;
        soundSucceeded = SoundDefOf.Designate_PlaceBuilding;
        useMouseIcon = true;
    }

    public override AcceptanceReport CanDesignateCell(IntVec3 c) {
        if (vehicle is not { Spawned: true } || vehicle.Map != Map) {
            return "The vehicle is gone.";
        }

        if (!c.InBounds(Map)) {
            return "Out of bounds.";
        }

        if (!vehicle.CanParkAt(c, placingRot)) {
            return "The vehicle does not fit here.";
        }

        return AcceptanceReport.WasAccepted;
    }

    public override void DesignateSingleCell(IntVec3 c) {
        vehicle.follower.SetParkOrder(c, placingRot);
        Find.DesignatorManager.Deselect();
    }

    public override void Selected() {
        placingRot = vehicle.Rotation;
    }

    public override void SelectedProcessInput(Event ev) {
        base.SelectedProcessInput(ev);
        if (KeyBindingDefOf.Designator_RotateRight.KeyDownEvent) {
            placingRot = new Rot4(placingRot.AsInt + 1);
            SoundDefOf.DragSlider.PlayOneShotOnCamera();
        }

        // ReSharper disable once InvertIf
        if (KeyBindingDefOf.Designator_RotateLeft.KeyDownEvent) {
            placingRot = new Rot4(placingRot.AsInt - 1);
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
        GhostDrawer.DrawGhostThing(c, placingRot, vehicle.def, null, ghostCol, AltitudeLayer.Blueprint, vehicle,
            drawPlaceWorkers: false);
        GenDraw.DrawInteractionCells(vehicle.def, c, placingRot);
    }

    public override bool CanRemainSelected() {
        return vehicle is { Spawned: true } && vehicle.Map == Map;
    }
}