using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.Sound;
using Axle.World;

namespace Axle.Vehicles;

/// <summary>
/// The vehicle's local-map face of world travel: choosing where to go, driving out to the map edge, and only
/// then leaving the map.
/// </summary>
/// <remarks>
/// Departure deliberately mirrors forming a caravan: the order names the world tile, the vehicle drives to
/// the edge in front of the player, and it leaves the map once it is actually standing there. Everything
/// past the edge - being ordered around the world, arriving at another faction's settlement - belongs to the
/// world object.
/// </remarks>
[StaticConstructorOnStartup]
[UsedImplicitly]
public class CompVehicleWorldTravel : ThingComp {
    /// <summary>Vanilla's own icon for leaving a map and travelling the world.</summary>
    private static readonly Texture2D DepartTex = ContentFinder<Texture2D>.Get("UI/Commands/FormCaravan");

    private static readonly Texture2D CancelTex = ContentFinder<Texture2D>.Get("UI/Designators/Cancel");

    /// <summary>
    /// The world tile being left for. Waiting here is the whole point: the vehicle only becomes a world
    /// object once it has driven to the edge, so the waiting has to survive a save.
    /// </summary>
    private PlanetTile pendingDeparture = PlanetTile.Invalid;

    /// <summary>The arrival action chosen along with the trip, run once the world object reaches the tile.</summary>
    private VehicleArrivalAction? pendingAction;

    /// <summary>Whether a trip is under way, i.e. the vehicle is driving out to the map edge.</summary>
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

    /// <summary>So a player whose vehicle cannot reach the edge can see that the order is still standing.</summary>
    public override string? CompInspectStringExtra() => pendingDeparture.Valid
        ? "Leaving for the world map, driving to the map edge first."
        : null;

    public override IEnumerable<Gizmo> CompGetGizmosExtra() {
        if (parent is not { Spawned: true }) yield break;

        var vehicle = (Vehicle)parent;

        // No second trip while one is already under way: the way out is Cancel trip.
        if (!Departing) {
            yield return new Command_Action {
                defaultLabel = "Depart to world map",
                defaultDesc = "Choose a tile on the world map. The vehicle drives to the map edge first, then leaves.",
                icon = DepartTex,
                action = delegate { ChooseDestination(vehicle); },
            };
        } else {
            yield return new Command_Action {
                defaultLabel = "Cancel trip",
                defaultDesc = "Stay on this map and settle where the vehicle is.",
                // A cancel icon for a cancel, as in vanilla's own cancel commands.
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
    /// here", and it leaves the parked layer to notice a stationary vehicle and block its footprint, exactly
    /// as it does for any other stop.
    /// </summary>
    private void CancelTrip(Vehicle vehicle) {
        pendingDeparture = PlanetTile.Invalid;
        vehicle.follower.SetDestination(vehicle.Position);
    }

    /// <summary>
    /// Vanilla's own launch shape (CompLaunchable.StartChoosingDestination): show the world, drop the
    /// selection, and let the player point at the destination. Nothing is ordered until a tile has been
    /// picked, so cancelling leaves the vehicle standing on its map.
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
                    ? "Drive here"
                    : "Cannot drive there",
            originForClosest: origin,
            showCancelButton: true);
    }

    private bool ChoseTile(Vehicle vehicle, GlobalTargetInfo target) {
        if (!target.Tile.Valid) {
            return false;
        }

        // A world object offers its arrival actions, the same ones the world map's right-click offers - so a
        // trip can be aimed at a settlement and told what to do there in one go, the way vanilla's shuttle
        // does it. Empty ground is simply driven to.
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

    /// <summary>Orders the drive out of the map, remembering what to do at the far end.</summary>
    private bool SetOff(Vehicle vehicle, PlanetTile destination, VehicleArrivalAction? action) {
        if (!VehicleWorldTravel.TryFindExitCell(vehicle, vehicle.Map, out var edgeCell)) {
            Messages.Message("Axle: there is no way off this map for the vehicle.", MessageTypeDefOf.RejectInput,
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

/// <summary>Marker only: everything this comp needs comes from the vehicle itself.</summary>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class CompProperties_VehicleWorldTravel : CompProperties {
    public CompProperties_VehicleWorldTravel() {
        compClass = typeof(CompVehicleWorldTravel);
    }
}