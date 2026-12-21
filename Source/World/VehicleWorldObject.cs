using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <remarks>
/// Holds the vehicle itself, despawned with DestroyMode.WillReplace - the mode CompVehicleCargo reads as
/// "keep what is aboard" - so crew and cargo need no unpacking and repacking.
/// </remarks>
[UsedImplicitly]
public class VehicleWorldObject : WorldObject, IThingHolderTickable {
    private ThingOwner<Thing> contents;

    public VehicleWorldPathFollower follower;

    public Vehicle Vehicle => (Vehicle)contents[0];

    public CompVehicleCargo Cargo => Vehicle.GetComp<CompVehicleCargo>();

    // WorldObject.DoTick otherwise ticks both contents and every child holder (CompVehicleCargo.hold),
    // double-ticking riders and perishables; ticking only contents once drives the whole vehicle tree.
    public bool ShouldTickContents => false;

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

    protected override void Tick() {
        base.Tick();
        contents.DoTick();
    }

    protected override void TickInterval(int delta) {
        base.TickInterval(delta);
        follower.PatherTickInterval(delta);
    }

    public override string GetInspectString() {
        List<string> lines = [];
        var fromBase = base.GetInspectString();
        if (!fromBase.NullOrEmpty()) {
            lines.Add(fromBase);
        }

        lines.Add(follower.Moving
            ? follower.ArrivalReport ?? "Axle_UnderWay".Translate(follower.TilesToGo.Named("TILES"))
            : "Axle_ParkedOnWorldMap".Translate());

        lines.Add(string.Join("  ",
            Cargo.bays.Select(bay =>
                "Axle_BayLine".Translate(bay.Label.CapitalizeFirst().Named("BAY"), bay.Usage.Named("USAGE")))));
        return string.Join("\n", lines);
    }

    public override IEnumerable<Gizmo> GetGizmos() {
        foreach (var gizmo in base.GetGizmos()) {
            yield return gizmo;
        }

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