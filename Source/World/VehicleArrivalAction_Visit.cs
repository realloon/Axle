using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <summary>
/// Visits a settlement: arriving is the whole action, exactly as it is for a caravan, which only announces
/// itself. The map is generated later, if the player chooses to drive in.
/// </summary>
// ReSharper disable once InconsistentNaming
public class VehicleArrivalAction_Visit : VehicleArrivalAction {
    /// <summary>Assigned by the scribe on load, which is what the parameterless constructor is for.</summary>
    private Settlement settlement = null!;

    public VehicleArrivalAction_Visit() { }

    public VehicleArrivalAction_Visit(Settlement settlement) {
        this.settlement = settlement;
    }

    protected override string Label => "VisitSettlement".Translate(settlement.Label);

    public override string ReportString => "Axle_DrivingToVisit".Translate(settlement.Label);

    public override FloatMenuAcceptanceReport StillValid(Vehicle vehicle, PlanetTile destinationTile) {
        var report = base.StillValid(vehicle, destinationTile);
        if (!report.Accepted) {
            return report;
        }

        if (settlement.Tile != destinationTile) {
            return false;
        }

        return CanVisit(settlement);
    }

    public override void Arrived(VehicleWorldObject vehicle) {
        Find.LetterStack.ReceiveLetter("Axle_ArrivedLetter".Translate(),
            "Axle_ReachedSettlement".Translate(vehicle.Label, settlement.Label).CapitalizeFirst(),
            LetterDefOf.NeutralEvent, vehicle, settlement.Faction);
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_References.Look(ref settlement, "settlement");
    }

    private static FloatMenuAcceptanceReport CanVisit(Settlement settlement) =>
        settlement.Spawned && settlement.Visitable;
}