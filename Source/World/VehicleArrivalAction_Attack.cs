using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <summary>
/// Drives to a settlement and comes in at its edge to attack it.
/// </summary>
/// <remarks>
/// Vanilla's AttackNow is a caravan-shaped method, but everything in it except "put the travellers on the
/// map" turns out to be caravan-free: the map generation, the goodwill change, the potentially-hostile notice
/// and the letter are all reusable. Only entering is ours, and that is VehicleWorldTravel.Enter.
/// </remarks>
// ReSharper disable once InconsistentNaming
public class VehicleArrivalAction_Attack : VehicleArrivalAction {
    /// <summary>Assigned by the scribe on load, which is what the parameterless constructor is for.</summary>
    private Settlement settlement = null!;

    public VehicleArrivalAction_Attack() { }

    public VehicleArrivalAction_Attack(Settlement settlement) {
        this.settlement = settlement;
    }

    protected override string Label => "AttackSettlement".Translate(settlement.Label);

    public override string ReportString => "Axle_DrivingToAttack".Translate(settlement.Label);

    public override FloatMenuAcceptanceReport StillValid(Vehicle vehicle, PlanetTile destinationTile) {
        var report = base.StillValid(vehicle, destinationTile);
        if (!report.Accepted) {
            return report;
        }

        if (settlement.Tile != destinationTile) {
            return false;
        }

        return CanAttack(settlement);
    }

    public override Texture2D Icon => AttackIcon;

    public override void Arrived(VehicleWorldObject vehicle) {
        if (!settlement.HasMap) {
            LongEventHandler.QueueLongEvent(delegate { AttackNow(vehicle, settlement); },
                "GeneratingMapForNewEncounter", doAsynchronously: false, null);
            return;
        }

        AttackNow(vehicle, settlement);
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_References.Look(ref settlement, "settlement");
    }

    private static FloatMenuAcceptanceReport CanAttack(Settlement settlement) {
        if (!settlement.Spawned || !settlement.Attackable) {
            return false;
        }

        if (settlement.EnterCooldownBlocksEntering()) {
            return FloatMenuAcceptanceReport.WithFailMessage(
                "MessageEnterCooldownBlocksEntering".Translate(settlement.EnterCooldownTicksLeft()
                    .ToStringTicksToPeriod()));
        }

        return true;
    }

    private static void AttackNow(VehicleWorldObject vehicle, Settlement settlement) {
        var generated = !settlement.HasMap;
        var map = GetOrGenerateMapUtility.GetOrGenerateMap(settlement.Tile, null);

        TaggedString letterText = "Axle_ReachedSettlement".Translate(vehicle.Label, settlement.Label).CapitalizeFirst();
        SettlementUtility.AffectRelationsOnAttacked(settlement, ref letterText);
        if (generated) {
            Find.TickManager.Notify_GeneratedPotentiallyHostileMap();
        }

        Find.LetterStack.ReceiveLetter("Axle_ArrivedToAttack".Translate(), letterText, LetterDefOf.NeutralEvent, vehicle,
            settlement.Faction);
        Find.GoodwillSituationManager.RecalculateAll(canSendHostilityChangedLetter: true);

        VehicleWorldTravel.Enter(vehicle, map);
    }
}