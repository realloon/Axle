using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <remarks>
/// Not CaravanArrivalAction: vanilla's are all written against Caravan. StillValid takes the vehicle, not its
/// world object, because the same menu is offered before departure, while the vehicle is still on a map.
/// A chosen action is scribed, because a journey can be saved and loaded mid-flight, and Scribe_Deep rebuilds it
/// with no arguments: every subclass needs a parameterless constructor for that, even though nothing calls it.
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

    public virtual FloatMenuAcceptanceReport StillValid(Vehicle vehicle, PlanetTile destinationTile) => true;

    public abstract void Arrived(VehicleWorldObject vehicle);

    public virtual void ExposeData() { }

    /// <summary>
    /// The actions offered for a world object, in order: what kind of place it is, not whether the action can
    /// be done this instant.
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

        // Trade and gifts are world-map actions in vanilla: for a settlement with no map that is not the player's.
        // ReSharper disable once InvertIf
        if (!settlement.HasMap && settlement.Faction != Faction.OfPlayer && !settlement.Faction.def.permanentEnemy) {
            yield return new VehicleArrivalAction_Trade(settlement);
            yield return new VehicleArrivalAction_OfferGifts(settlement);
        }
    }

    public static IEnumerable<FloatMenuOption> MenuOptionsFor(Vehicle vehicle, MapParent mapParent,
        Action<VehicleArrivalAction> chosen) {
        return ActionsFor(mapParent).Select(action => Option(vehicle, action, mapParent.Tile, chosen));
    }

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