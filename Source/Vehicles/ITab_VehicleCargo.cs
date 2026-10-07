using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>What is aboard a vehicle on a map. Both this and the world map's tab draw the same panel.</summary>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class ITab_VehicleCargo : ITab {
    private Vector2 scrollPosition;
    private float lastDrawnHeight;

    public ITab_VehicleCargo() {
        labelKey = "Axle_ContentsTab";
    }

    private CompVehicleCargo Cargo => ((Vehicle)SelThing).GetComp<CompVehicleCargo>();

    public override bool IsVisible => Cargo is { bays.Count: > 0 };

    protected override void UpdateSize() {
        base.UpdateSize();
        size = new Vector2(460f, Mathf.Min(420f, PaneTopY - 30f));
    }

    protected override void FillTab() =>
        VehicleContentsPanel.Draw(size, Cargo, allowRemove: true, ref scrollPosition, ref lastDrawnHeight);
}
