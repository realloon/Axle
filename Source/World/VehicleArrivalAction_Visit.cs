using JetBrains.Annotations;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <summary>Arriving only announces the visit; the map is generated later if the player drives in.</summary>
// ReSharper disable once InconsistentNaming
public class VehicleArrivalAction_Visit : VehicleArrivalAction {
    private Settlement? settlement;

    [UsedImplicitly]
    public VehicleArrivalAction_Visit() {
    }

    public VehicleArrivalAction_Visit(Settlement settlement) {
        this.settlement = settlement;
    }

    protected override string Label => "VisitSettlement".Translate(settlement?.Label ?? "");

    public override string ReportString => "Axle_DrivingToVisit".Translate((settlement?.Label ?? "").Named("TARGET"));

    public override FloatMenuAcceptanceReport StillValid(Vehicle vehicle, PlanetTile destinationTile) {
        var report = base.StillValid(vehicle, destinationTile);
        if (!report.Accepted) {
            return report;
        }

        if (settlement == null || settlement.Tile != destinationTile) {
            return false;
        }

        return CanVisit(settlement);
    }

    public override void Arrived(VehicleWorldObject vehicle) {
        if (settlement == null) return;

        Find.LetterStack.ReceiveLetter("Axle_ArrivedLetter".Translate(),
            "Axle_ReachedSettlement".Translate(vehicle.Label.Named("VEHICLE"), settlement.Label.Named("TARGET"))
                .CapitalizeFirst(),
            LetterDefOf.NeutralEvent, vehicle, settlement.Faction);
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_References.Look(ref settlement, "settlement");
    }

    private static FloatMenuAcceptanceReport CanVisit(Settlement settlement) =>
        settlement is { Spawned: true, Visitable: true };
}