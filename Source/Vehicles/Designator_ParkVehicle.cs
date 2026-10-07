using UnityEngine;
using RimWorld;
using Verse;
using Verse.Sound;
using Verse.Steam;

namespace Axle.Vehicles;

/// <summary>
/// Building-style placement for parking a vehicle, rotated one orientation bucket (45 degrees) at a time - a
/// bucket matches the headings a stopped vehicle can keep.
/// </summary>
// ReSharper disable once InconsistentNaming
public class Designator_ParkVehicle : Designator {
    // Own window id: vanilla's rotation controls use 73095, and sharing the slot would make the two fight.
    private const int RotationControlsWindowId = 73096;

    private readonly Vehicle vehicle;
    private int placingBucket;

    public Designator_ParkVehicle(Vehicle vehicle) {
        this.vehicle = vehicle;
        defaultLabel = "Axle_Park".Translate();
        defaultDesc = "Axle_ParkDesc".Translate();
        icon = TexCommand.Install;
        soundSucceeded = SoundDefOf.Designate_PlaceBuilding;
        useMouseIcon = true;
    }

    private int Buckets => Mathf.Max(1, vehicle.props.orientationBuckets);

    /// <summary>
    /// Draws the two-arrow rotation panel vanilla shows for building placement. Not
    /// DesignatorUtility.GUIDoRotationControls: that helper is Rot4-only (90 degree steps).
    /// </summary>
    public override void DoExtraGuiControls(float leftX, float bottomY) {
        var winRect = new Rect(leftX, bottomY - 90f, 200f, 90f);
        Find.WindowStack.ImmediateWindow(RotationControlsWindowId, winRect, WindowLayer.GameUI, delegate {
            Text.Anchor = TextAnchor.MiddleCenter;
            Text.Font = GameFont.Medium;

            var left = new Rect(winRect.width / 2f - 64f - 5f, 15f, 64f, 64f);
            if (Widgets.ButtonImage(left, TexUI.RotLeftTex)) {
                Rotate(-1);
                Event.current.Use();
            }

            if (!SteamDeck.IsSteamDeck) {
                Widgets.Label(left, KeyBindingDefOf.Designator_RotateLeft.MainKeyLabel);
            }

            var right = new Rect(winRect.width / 2f + 5f, 15f, 64f, 64f);
            if (Widgets.ButtonImage(right, TexUI.RotRightTex)) {
                Rotate(1);
                Event.current.Use();
            }

            if (!SteamDeck.IsSteamDeck) {
                Widgets.Label(right, KeyBindingDefOf.Designator_RotateRight.MainKeyLabel);
            }

            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;
        });
    }

    public override AcceptanceReport CanDesignateCell(IntVec3 c) {
        if (vehicle is not { Spawned: true } || vehicle.Map != Map) {
            return "Axle_VehicleGone".Translate();
        }

        if (!c.InBounds(Map)) {
            return "Axle_OutOfBounds".Translate();
        }

        if (!vehicle.CanParkAt(c, placingBucket)) {
            return "Axle_DoesNotFitHere".Translate();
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
            Rotate(1);
        }

        // ReSharper disable once InvertIf
        if (KeyBindingDefOf.Designator_RotateLeft.KeyDownEvent) {
            Rotate(-1);
        }
    }

    private void Rotate(int steps) {
        placingBucket = (placingBucket + steps + Buckets) % Buckets;
        SoundDefOf.DragSlider.PlayOneShotOnCamera();
    }

    public override void SelectedUpdate() {
        base.SelectedUpdate();
        var c = UI.MouseCell();
        if (!c.InBounds(Map)) return;

        var ok = CanDesignateCell(c).Accepted;
        var ghostCol = ok ? Designator_Place.CanPlaceColor : Designator_Place.CannotPlaceColor;

        // Draw the vehicle's own sprite at the exact placement heading: the sprite is four-way, so pick the
        // nearest cardinal and pass the leftover angle.
        var angle = placingBucket * (360f / Buckets);
        var cardinal = new Rot4(Mathf.RoundToInt(Mathf.Repeat(angle, 360f) / 90f) % 4);
        var ghost = GhostUtility.GhostGraphicFor(vehicle.def.graphic, vehicle.def, ghostCol);
        var loc = GenThing.TrueCenter(c, cardinal, vehicle.def.size, AltitudeLayer.Blueprint.AltitudeFor());
        ghost.DrawFromDef(loc, cardinal, vehicle.def, angle - cardinal.AsAngle);
        GenDraw.DrawInteractionCells(vehicle.def, c, cardinal);
    }

    public override bool CanRemainSelected() => vehicle is { Spawned: true } && vehicle.Map == Map;
}