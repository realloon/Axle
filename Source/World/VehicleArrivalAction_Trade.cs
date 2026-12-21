using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <remarks>
/// Vanilla only offers world-map trade with a settlement that has no map, which is the same case here; the
/// conditions are vanilla's own, with our crew's best speaker standing in for a caravan's negotiator.
/// </remarks>
// ReSharper disable once InconsistentNaming
public class VehicleArrivalAction_Trade : VehicleArrivalAction {
    private Settlement? settlement;

    [UsedImplicitly]
    public VehicleArrivalAction_Trade() {
    }

    public VehicleArrivalAction_Trade(Settlement settlement) {
        this.settlement = settlement;
    }

    protected override string Label => "TradeWithSettlement".Translate(settlement?.Label ?? "");

    public override string ReportString => "Axle_DrivingToTrade".Translate((settlement?.Label ?? "").Named("TARGET"));

    public override FloatMenuAcceptanceReport StillValid(Vehicle vehicle, PlanetTile destinationTile) {
        var report = base.StillValid(vehicle, destinationTile);
        if (!report.Accepted) {
            return report;
        }

        if (settlement == null || settlement.Tile != destinationTile) {
            return false;
        }

        return CanTradeWith(vehicle, settlement);
    }

    protected override string Description => "CommandTradeDesc".Translate();

    public override Texture2D Icon => TradeIcon;

    public override void Arrived(VehicleWorldObject vehicle) {
        if (settlement == null) return;

        CameraJumper.TryJumpAndSelect(vehicle);
        Find.WindowStack.Add(new Dialog_Trade(VehicleTradeUtility.FindNegotiator(vehicle.Vehicle), settlement));
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_References.Look(ref settlement, "settlement");
    }

    private static FloatMenuAcceptanceReport CanTradeWith(Vehicle vehicle, Settlement settlement) {
        if (!settlement.Spawned || settlement.HasMap || settlement.Faction == null ||
            settlement.Faction == Faction.OfPlayer || settlement.Faction.def.permanentEnemy ||
            settlement.Faction.HostileTo(Faction.OfPlayer) || !settlement.CanTradeNow) {
            return false;
        }

        return VehicleTradeUtility.HasNegotiator(vehicle)
            ? true
            : FloatMenuAcceptanceReport.WithFailMessage("CommandTradeFailNoNegotiator".Translate());
    }
}