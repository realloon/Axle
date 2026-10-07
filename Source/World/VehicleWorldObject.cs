using System.Collections.Generic;
using Axle.Vehicles;
using JetBrains.Annotations;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Axle.World;

/// <summary>
/// A vehicle that has driven off a local map and lives on the world map until it drives back in.
/// </summary>
/// <remarks>
/// It holds the vehicle itself, despawned. That is what makes travelling safe rather than clever: the crew
/// and the cargo stay inside the vehicle's own comps, so a trip never has to unpack, re-parent and repack
/// them, and the two ends cannot disagree about what is aboard. The vehicle is despawned with
/// DestroyMode.WillReplace, which is the mode CompVehicleCargo already reads as "this thing is moving house,
/// keep what is aboard".
/// </remarks>
[UsedImplicitly]
public class VehicleWorldObject : WorldObject, IThingHolder {
    private ThingOwner<Thing> contents;

    /// <summary>Crosses the world map one tile at a time. Same shape as a caravan's, without the caravan.</summary>
    public VehicleWorldPathFollower follower;

    /// <summary>
    /// The vehicle itself. A world object is only ever added to the world with its vehicle already aboard,
    /// so there is never one of these without a vehicle for the cast to find.
    /// </summary>
    public Vehicle Vehicle => (Vehicle)contents[0];

    public CompVehicleCargo Cargo => Vehicle.GetComp<CompVehicleCargo>();

    /// <summary>Drawn mid-leg rather than tile by tile, so it reads as a moving vehicle.</summary>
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

    /// <summary>Takes the vehicle off its map and aboard. The caller adds this object to the world after.</summary>
    public void TakeVehicle(Vehicle vehicle) {
        vehicle.DeSpawn(DestroyMode.WillReplace);
        contents.TryAdd(vehicle);
    }

    /// <summary>Hands the vehicle back for spawning on a map.</summary>
    public Vehicle ReleaseVehicle() {
        var vehicle = Vehicle;
        contents.Remove(vehicle);
        return vehicle;
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_Deep.Look(ref follower, "follower", this);
        Scribe_Deep.Look(ref contents, "contents", this);
    }

    /// <summary>
    /// The world ticker only ticks world objects at their update rate, and hands the interval in as a delta
    /// (15 while the world view is not selected), so the mover needs the delta and not a plain tick count.
    /// </summary>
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
            ? follower.ArrivalReport ?? "Under way: " + follower.TilesToGo + " tiles to go"
            : "Parked on the world map");

        lines.Add(string.Join("  ", Cargo.bays.Select(bay => bay.Props.label + ": " + bay.Usage)));
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Entering a map is not offered here: the world map's right-click carries the arrival actions, including
    /// re-issuing one for the tile the vehicle is already standing on.
    /// </summary>
    public override IEnumerable<Gizmo> GetGizmos() {
        foreach (var gizmo in base.GetGizmos()) {
            yield return gizmo;
        }

        if (follower.Moving) {
            yield return new Command_Toggle {
                defaultLabel = "Halt",
                defaultDesc = "Hold position without losing the route. Click again to carry on.",
                icon = TexCommand.PauseCaravan,
                isActive = () => follower.paused,
                toggleAction = () => follower.paused = !follower.paused,
            };
        }
    }

    /// <summary>Shows the planned route while the vehicle is selected, as a selected caravan shows its own.</summary>
    public override void DrawExtraSelectionOverlays() {
        base.DrawExtraSelectionOverlays();
        follower.DrawPath();
    }
}
