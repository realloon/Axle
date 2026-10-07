using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// What is aboard a vehicle on a map, drawn by <see cref="VehicleContentsPanel"/> so that the world map's tab
/// of the same name is the same panel.
/// </summary>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class ITab_VehicleCargo : ITab {
    private Vector2 scrollPosition;
    private float lastDrawnHeight;

    public ITab_VehicleCargo() {
        labelKey = "Axle_ContentsTab";
    }

    /// <summary>
    /// The selected vehicle's cargo. Its def is the only one this tab is listed on, and IsVisible keeps the tab
    /// out of the pane when a vehicle has no bays to show.
    /// </summary>
    private CompVehicleCargo Cargo => ((Vehicle)SelThing).GetComp<CompVehicleCargo>();

    public override bool IsVisible => Cargo is { bays.Count: > 0 };

    /// <summary>The same shape the world map's copy of this panel takes, so the two read as one panel.</summary>
    protected override void UpdateSize() {
        base.UpdateSize();
        size = new Vector2(460f, Mathf.Min(420f, PaneTopY - 30f));
    }

    protected override void FillTab() =>
        VehicleContentsPanel.Draw(size, Cargo, allowRemove: true, ref scrollPosition, ref lastDrawnHeight);
}
