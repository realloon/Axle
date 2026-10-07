using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <summary>
/// What a vehicle does when it reaches the tile it was sent to, mirroring vanilla's CaravanArrivalAction.
/// </summary>
/// <remarks>
/// Vanilla's own arrival actions are all written against <see cref="Caravan"/>, so a vehicle cannot reuse
/// them; this is the same shape for our vehicle instead: still-valid query, an action, and both surfaces
/// vanilla gives a caravan - a menu entry for a trip aimed somewhere, and a command while standing there.
/// The query is asked of the vehicle rather than of its world object, because the same menu is offered before
/// departure, while the vehicle is still standing on a map.
/// </remarks>
[StaticConstructorOnStartup]
public abstract class VehicleArrivalAction : IExposable {
    /// <summary>Vanilla's own command art, for the actions it also offers as commands.</summary>
    protected static readonly Texture2D TradeIcon = ContentFinder<Texture2D>.Get("UI/Commands/Trade");
    protected static readonly Texture2D AttackIcon = ContentFinder<Texture2D>.Get("UI/Commands/AttackSettlement");
    protected static readonly Texture2D GiftsIcon = ContentFinder<Texture2D>.Get("UI/Commands/OfferGifts");
    protected static readonly Texture2D EnterIcon = ContentFinder<Texture2D>.Get("UI/Commands/EnterCave");

    protected abstract string Label { get; }

    public abstract string ReportString { get; }

    /// <summary>Shown on the command; actions vanilla only offers in a menu leave this as the label.</summary>
    protected virtual string Description => Label;

    /// <summary>The command art, or null for an action vanilla has no command for.</summary>
    public virtual Texture2D? Icon => null;

    /// <summary>Whether this is still worth doing at the tile reached, with the reason when it is not.</summary>
    public virtual FloatMenuAcceptanceReport StillValid(Vehicle vehicle, PlanetTile destinationTile) => true;

    public abstract void Arrived(VehicleWorldObject vehicle);

    public virtual void ExposeData() { }

    /// <summary>
    /// The actions that suit a world object at all, in the order they are offered: a question about the kind
    /// of place it is, not about whether the action can be done this instant.
    /// </summary>
    public static IEnumerable<VehicleArrivalAction> ActionsFor(MapParent mapParent) {
        yield return new VehicleArrivalAction_Enter(mapParent);

        if (mapParent is not Settlement settlement) yield break;

        if (settlement.Visitable) {
            yield return new VehicleArrivalAction_Visit(settlement);
        }

        if (settlement.Attackable) {
            yield return new VehicleArrivalAction_Attack(settlement);
        }

        // Trade and gifts are world-map actions in vanilla: offered for a settlement that has no map and is
        // not the player's, either of which can then be refused for its own reasons - hostility for trade, the
        // lack of a hostile faction for gifts, no stock, or nobody able to negotiate.
        if (!settlement.HasMap && settlement.Faction != Faction.OfPlayer && !settlement.Faction.def.permanentEnemy) {
            yield return new VehicleArrivalAction_Trade(settlement);
            yield return new VehicleArrivalAction_OfferGifts(settlement);
        }
    }

    /// <summary>The menu entries for a trip aimed at a world object, mirroring vanilla's arrival menus.</summary>
    public static IEnumerable<FloatMenuOption> MenuOptionsFor(Vehicle vehicle, MapParent mapParent,
        Action<VehicleArrivalAction> chosen) =>
        ActionsFor(mapParent).Select(action => Option(vehicle, action, mapParent.Tile, chosen));

    /// <summary>
    /// The command for an action while the vehicle is standing on the place - the gizmo vanilla gives a caravan
    /// that has reached a settlement.
    /// </summary>
    public Command CommandFor(VehicleWorldObject vehicle) {
        var report = StillValid(vehicle.Vehicle, vehicle.Tile);
        var command = new Command_Action {
            defaultLabel = Label,
            defaultDesc = Description,
            icon = Icon,
            action = delegate { Arrived(vehicle); },
        };

        if (!report.Accepted) {
            command.Disable(report.FailMessage.NullOrEmpty() ? "Axle_NotAvailableNow".Translate() : report.FailMessage);
        }

        return command;
    }

    private static FloatMenuOption Option(Vehicle vehicle, VehicleArrivalAction action, PlanetTile tile,
        Action<VehicleArrivalAction> chosen) {
        var report = action.StillValid(vehicle, tile);
        if (report.Accepted) {
            return new FloatMenuOption(action.Label, delegate { chosen(action); });
        }

        // Not every refusal carries a reason with it, and an empty bracket would read as a bug.
        var reason = report.FailMessage.NullOrEmpty()
            ? "Axle_NotAvailableNow".Translate().RawText
            : report.FailMessage;
        return new FloatMenuOption("Axle_ActionRefused".Translate(action.Label, reason), null);
    }
}