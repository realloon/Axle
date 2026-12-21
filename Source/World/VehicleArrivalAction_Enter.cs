using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

// ReSharper disable once InconsistentNaming
public class VehicleArrivalAction_Enter : VehicleArrivalAction {
    private MapParent? mapParent;

    [UsedImplicitly]
    public VehicleArrivalAction_Enter() {
    }

    public VehicleArrivalAction_Enter(MapParent mapParent) {
        this.mapParent = mapParent;
    }

    protected override string Label => "EnterMap".Translate(mapParent?.Label ?? "");

    public override string ReportString => "Axle_DrivingInto".Translate((mapParent?.Label ?? "").Named("TARGET"));

    public override FloatMenuAcceptanceReport StillValid(Vehicle vehicle, PlanetTile destinationTile) {
        var report = base.StillValid(vehicle, destinationTile);
        if (!report.Accepted) {
            return report;
        }

        if (mapParent == null || mapParent.Tile != destinationTile) {
            return false;
        }

        return CanEnter(mapParent);
    }

    public override Texture2D Icon => EnterIcon;

    public override void Arrived(VehicleWorldObject vehicle) {
        if (mapParent?.Map != null) {
            VehicleWorldTravel.Enter(vehicle, mapParent.Map);
        }
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_References.Look(ref mapParent, "mapParent");
    }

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