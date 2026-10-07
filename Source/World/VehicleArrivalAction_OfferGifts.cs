using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <summary>
/// Offers the cargo bay's goods to a settlement as a gift. Vanilla only allows this towards a faction that is
/// hostile, which is the point of it: giving things away to buy goodwill.
/// </summary>
// ReSharper disable once InconsistentNaming
public class VehicleArrivalAction_OfferGifts : VehicleArrivalAction {
    /// <summary>Assigned by the scribe on load, which is what the parameterless constructor is for.</summary>
    private Settlement settlement = null!;

    public VehicleArrivalAction_OfferGifts() { }

    public VehicleArrivalAction_OfferGifts(Settlement settlement) {
        this.settlement = settlement;
    }

    protected override string Label => "OfferGifts".Translate();

    public override string ReportString => "Axle_DrivingToOfferGifts".Translate(settlement.Label);

    public override FloatMenuAcceptanceReport StillValid(Vehicle vehicle, PlanetTile destinationTile) {
        var report = base.StillValid(vehicle, destinationTile);
        if (!report.Accepted) {
            return report;
        }

        if (settlement.Tile != destinationTile) {
            return false;
        }

        return CanOfferGiftsTo(vehicle, settlement);
    }

    public override Texture2D Icon => GiftsIcon;

    public override void Arrived(VehicleWorldObject vehicle) {
        CameraJumper.TryJumpAndSelect(vehicle);
        Find.WindowStack.Add(new Dialog_Trade(VehicleTradeUtility.FindNegotiator(vehicle.Vehicle), settlement,
            giftsOnly: true));
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_References.Look(ref settlement, "settlement");
    }

    private static FloatMenuAcceptanceReport CanOfferGiftsTo(Vehicle vehicle, Settlement settlement) {
        if (!settlement.Spawned || settlement.HasMap || settlement.Faction == null
            || settlement.Faction == Faction.OfPlayer || settlement.Faction.def.permanentEnemy
            || !settlement.Faction.HostileTo(Faction.OfPlayer) || !settlement.CanTradeNow) {
            return false;
        }

        // Vanilla's own reason for saying no, so the two read the same.
        return VehicleTradeUtility.HasNegotiator(vehicle)
            ? true
            : FloatMenuAcceptanceReport.WithFailMessage("CommandTradeFailNoNegotiator".Translate());
    }
}