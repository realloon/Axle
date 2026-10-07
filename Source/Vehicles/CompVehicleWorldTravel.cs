using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.Sound;
using Axle.World;

namespace Axle.Vehicles;

/// <remarks>
/// Departure mirrors forming a caravan: the order names the world tile, the vehicle drives to the edge in
/// front of the player, and only leaves the map once it is standing there.
/// </remarks>
[StaticConstructorOnStartup]
[UsedImplicitly]
public class CompVehicleWorldTravel : ThingComp {
    /// <summary>Vanilla's icon for leaving a map and travelling the world.</summary>
    private static readonly Texture2D DepartTex = ContentFinder<Texture2D>.Get("UI/Commands/FormCaravan");

    private static readonly Texture2D CancelTex = ContentFinder<Texture2D>.Get("UI/Designators/Cancel");

    /// <summary>
    /// The world tile being left for. The waiting has to survive a save, because the vehicle only becomes a
    /// world object once it has driven to the edge.
    /// </summary>
    private PlanetTile pendingDeparture = PlanetTile.Invalid;

    private VehicleArrivalAction? pendingAction;

    public bool Departing => pendingDeparture.Valid;

    public override void PostExposeData() {
        Scribe_Values.Look(ref pendingDeparture, "pendingDeparture");
        Scribe_Deep.Look(ref pendingAction, "pendingAction");
    }

    public override void CompTick() {
        if (!pendingDeparture.Valid) return;

        var vehicle = (Vehicle)parent;
        if (!vehicle.Spawned || vehicle.follower.Moving || !VehicleWorldTravel.IsNearMapEdge(vehicle)) return;

        var destination = pendingDeparture;
        var action = pendingAction;
        pendingDeparture = PlanetTile.Invalid;
        pendingAction = null;
        VehicleWorldTravel.Depart(vehicle, destination, action);
    }

    public override string? CompInspectStringExtra() => pendingDeparture.Valid
        ? "Axle_LeavingForWorldMapInspect".Translate()
        : null;

    public override IEnumerable<Gizmo> CompGetGizmosExtra() {
        if (parent is not { Spawned: true }) yield break;

        var vehicle = (Vehicle)parent;

        // No second trip while one is already under way: the way out is Cancel trip.
        if (!Departing) {
            yield return new Command_Action {
                defaultLabel = "Axle_Depart".Translate(),
                defaultDesc = "Axle_DepartDesc".Translate(),
                icon = DepartTex,
                action = delegate { ChooseDestination(vehicle); },
            };
        } else {
            yield return new Command_Action {
                defaultLabel = "Axle_CancelTrip".Translate(),
                defaultDesc = "Axle_CancelTripDesc".Translate(),
                icon = CancelTex,
                action = delegate {
                    SoundDefOf.Designate_Cancel.PlayOneShotOnCamera();
                    CancelTrip(vehicle);
                },
            };
        }
    }

    /// <summary>
    /// Drops the trip and settles the vehicle: ordering it to its own cell is the existing way to say "stop
    /// here", which lets the parked layer notice it and block its footprint like any other stop.
    /// </summary>
    private void CancelTrip(Vehicle vehicle) {
        pendingDeparture = PlanetTile.Invalid;
        vehicle.follower.SetDestination(vehicle.Position);
    }

    /// <summary>
    /// Vanilla's launch shape (CompLaunchable.StartChoosingDestination): show the world, drop the selection,
    /// let the player point at a tile. Nothing is ordered until one is picked.
    /// </summary>
    private void ChooseDestination(Vehicle vehicle) {
        var origin = vehicle.Tile;
        CameraJumper.TryJump(CameraJumper.GetWorldTarget(new GlobalTargetInfo(origin)));
        Find.WorldSelector.ClearSelection();
        Find.WorldTargeter.BeginTargeting(
            target => ChoseTile(vehicle, target),
            canTargetTiles: true,
            // WorldTargeter's OnGUI returns early when this is null, which also skips the cancel button.
            extraLabelGetter: target => !target.Tile.Valid
                ? ""
                : Find.WorldReachability.CanReach(origin, target.Tile)
                    ? "Axle_DriveHere".Translate().RawText
                    : "Axle_CannotDriveHere".Translate().RawText,
            originForClosest: origin,
            showCancelButton: true);
    }

    private bool ChoseTile(Vehicle vehicle, GlobalTargetInfo target) {
        if (!target.Tile.Valid) {
            return false;
        }

        // A world object offers the same arrival actions as the world map's right-click, so a trip can be
        // aimed at a settlement and told what to do there in one go, as vanilla's shuttle does.
        if (Find.WorldObjects.MapParentAt(target.Tile) is not { } mapParent) {
            return SetOff(vehicle, target.Tile, null);
        }

        Find.WindowStack.Add(new FloatMenu(
            [
                .. VehicleArrivalAction.MenuOptionsFor(vehicle, mapParent,
                    action => SetOff(vehicle, target.Tile, action))
            ],
            vehicle.LabelCap));
        return true;
    }

    private bool SetOff(Vehicle vehicle, PlanetTile destination, VehicleArrivalAction? action) {
        if (!VehicleWorldTravel.TryFindExitCell(vehicle, vehicle.Map, out var edgeCell)) {
            Messages.Message("Axle_NoWayOffMap".Translate(), MessageTypeDefOf.RejectInput,
                historical: false);
            return false;
        }

        pendingDeparture = destination;
        pendingAction = action;

        // Park at the edge rather than simply driving there, facing the way out. Parking is what fixes the
        // final orientation, so the vehicle arrives pointing at the edge it is about to leave by.
        vehicle.follower.SetParkOrder(edgeCell, VehicleWorldTravel.OutwardBucket(vehicle, vehicle.Map, edgeCell));
        return true;
    }
}

[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class CompProperties_VehicleWorldTravel : CompProperties {
    public CompProperties_VehicleWorldTravel() {
        compClass = typeof(CompVehicleWorldTravel);
    }
}