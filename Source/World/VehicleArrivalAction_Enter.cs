using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <summary>
/// Drives into the map on the destination tile once the vehicle gets there - the vehicle's version of a
/// caravan's "Enter colony", and the reason arriving at your own colony needs no second order.
/// </summary>
// ReSharper disable once InconsistentNaming
public class VehicleArrivalAction_Enter : VehicleArrivalAction {
    /// <summary>Assigned by the scribe on load, which is what the parameterless constructor is for.</summary>
    private MapParent mapParent = null!;

    public VehicleArrivalAction_Enter() { }

    public VehicleArrivalAction_Enter(MapParent mapParent) {
        this.mapParent = mapParent;
    }

    /// <summary>Vanilla's wording for this action, so it reads the same as a caravan's.</summary>
    protected override string Label => "EnterMap".Translate(mapParent.Label);

    public override string ReportString => "Axle_DrivingInto".Translate(mapParent.Label);

    public override FloatMenuAcceptanceReport StillValid(Vehicle vehicle, PlanetTile destinationTile) {
        var report = base.StillValid(vehicle, destinationTile);
        if (!report.Accepted) {
            return report;
        }

        if (mapParent.Tile != destinationTile) {
            return false;
        }

        return CanEnter(mapParent);
    }

    public override Texture2D Icon => EnterIcon;

    public override void Arrived(VehicleWorldObject vehicle) {
        VehicleWorldTravel.Enter(vehicle, mapParent.Map);
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_References.Look(ref mapParent, "mapParent");
    }

    /// <summary>The same conditions vanilla requires before entering: a real map, and no enter cooldown.</summary>
    private static FloatMenuAcceptanceReport CanEnter(MapParent mapParent) {
        if (!mapParent.Spawned || !mapParent.HasMap) {
            return false;
        }

        if (mapParent.EnterCooldownBlocksEntering()) {
            return FloatMenuAcceptanceReport.WithFailMessage(
                "MessageEnterCooldownBlocksEntering".Translate(mapParent.EnterCooldownTicksLeft()
                    .ToStringTicksToPeriod()));
        }

        return true;
    }
}