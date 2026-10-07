using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Axle.World;

/// <summary>
/// What a vehicle does when it reaches the tile it was sent to, mirroring vanilla's CaravanArrivalAction.
/// </summary>
/// <remarks>
/// Vanilla's own arrival actions are all written against <see cref="Caravan"/>, so a vehicle cannot reuse
/// them; this is the same shape for our world object instead: still-valid query, an action, and a menu entry.
/// </remarks>
[UsedImplicitly]
public abstract class VehicleArrivalAction : IExposable {
    public abstract string Label { get; }

    public abstract string ReportString { get; }

    /// <summary>Whether this is still worth doing at the tile reached, with the reason when it is not.</summary>
    public virtual FloatMenuAcceptanceReport StillValid(VehicleWorldObject vehicle, PlanetTile destinationTile) =>
        true;

    public abstract void Arrived(VehicleWorldObject vehicle);

    public virtual void ExposeData() {
    }

    /// <summary>
    /// The options to offer when the player orders the vehicle to a world object, mirroring how vanilla offers
    /// a caravan's arrival actions: one entry per action, disabled with its reason when it cannot be done.
    /// </summary>
    public static IEnumerable<FloatMenuOption> MenuOptionsFor(VehicleWorldObject vehicle, MapParent mapParent) {
        var enter = new VehicleArrivalAction_Enter(mapParent);
        var report = enter.StillValid(vehicle, mapParent.Tile);
        yield return report.Accepted
            ? new FloatMenuOption(enter.Label,
                delegate { VehicleWorldTravel.OrderToTile(vehicle, mapParent.Tile, enter); })
            : new FloatMenuOption(enter.Label + " (" + report.FailMessage + ")", null);
    }
}
