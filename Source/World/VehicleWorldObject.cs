using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <remarks>
/// Holds the vehicle itself, despawned with DestroyMode.WillReplace - the mode CompVehicleCargo reads as
/// "moving house, keep what is aboard" - so crew and cargo never have to be unpacked and repacked.
/// </remarks>
[UsedImplicitly]
public class VehicleWorldObject : WorldObject, IThingHolder {
    private ThingOwner<Thing> contents;

    public VehicleWorldPathFollower follower;

    /// <summary>The vehicle. This object is only ever added to the world with its vehicle already aboard.</summary>
    public Vehicle Vehicle => (Vehicle)contents[0];

    public CompVehicleCargo Cargo => Vehicle.GetComp<CompVehicleCargo>();

    public override Vector3 DrawPos => follower.TweenedPos;

    public override string Label => Vehicle.Label;

    public override string LabelShort => Vehicle.LabelShort;

    public VehicleWorldObject() {
        contents = new ThingOwner<Thing>(this);
        follower = new VehicleWorldPathFollower(this);
    }

    public ThingOwner GetDirectlyHeldThings() => contents;

    public void GetChildHolders(List<IThingHolder> outChildren) =>
        ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, contents);

    public void TakeVehicle(Vehicle vehicle) {
        vehicle.DeSpawn(DestroyMode.WillReplace);
        contents.TryAdd(vehicle);
    }

    public void ReleaseVehicle() => contents.Remove(Vehicle);

    public override void ExposeData() {
        base.ExposeData();
        Scribe_Deep.Look(ref follower, "follower", this);
        Scribe_Deep.Look(ref contents, "contents", this);
    }

    protected override void TickInterval(int delta) {
        base.TickInterval(delta);
        follower.PatherTickInterval(delta);
    }

    public override string GetInspectString() {
        var lines = new List<string>();
        var fromBase = base.GetInspectString();
        if (!fromBase.NullOrEmpty()) {
            lines.Add(fromBase);
        }

        lines.Add(follower.Moving
            ? follower.ArrivalReport ?? "Axle_UnderWay".Translate(follower.TilesToGo)
            : "Axle_ParkedOnWorldMap".Translate());

        lines.Add(string.Join("  ",
            Cargo.bays.Select(bay => "Axle_BayLine".Translate(bay.Props.label, bay.Usage))));
        return string.Join("\n", lines);
    }

    /// <remarks>
    /// Entering a map is not offered here: the world map's right-click carries the arrival actions, including
    /// one for the tile the vehicle is already standing on.
    /// </remarks>
    public override IEnumerable<Gizmo> GetGizmos() {
        foreach (var gizmo in base.GetGizmos()) {
            yield return gizmo;
        }

        // Standing on a world object, offer what can be done there, as vanilla does for a caravan that has
        // reached a settlement. Only actions with command art appear; the rest live in the menu.
        if (Find.WorldObjects.MapParentAt(Tile) is { } mapParent) {
            foreach (var action in VehicleArrivalAction.ActionsFor(mapParent).Where(action => action.Icon != null)) {
                yield return action.CommandFor(this);
            }
        }

        if (follower.Moving) {
            yield return new Command_Toggle {
                defaultLabel = "Axle_Halt".Translate(),
                defaultDesc = "Axle_HaltDesc".Translate(),
                icon = TexCommand.PauseCaravan,
                isActive = () => follower.paused,
                toggleAction = () => follower.paused = !follower.paused,
            };
        }
    }

    public override void DrawExtraSelectionOverlays() {
        base.DrawExtraSelectionOverlays();
        follower.DrawPath();
    }
}