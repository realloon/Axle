using JetBrains.Annotations;
using UnityEngine;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <remarks>
/// A WITab, not the local map's ITab_VehicleCargo: a world selection is a WorldObject, not a Thing, so the
/// two inspect panes are separate systems. Read-only, because there is nowhere on the world map to put goods.
/// </remarks>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class WITab_VehicleCargo : WITab {
    private Vector2 scrollPosition;
    private float lastDrawnHeight;

    public WITab_VehicleCargo() {
        labelKey = "Axle_ContentsTab";
    }

    private VehicleWorldObject Vehicle => (VehicleWorldObject)SelObject;

    protected override void UpdateSize() {
        base.UpdateSize();
        size = new Vector2(460f, Mathf.Min(420f, PaneTopY - 30f));
    }

    /// <summary>Same panel as the local map, but with nothing removable: there is nowhere to put goods down.</summary>
    protected override void FillTab() =>
        VehicleContentsPanel.Draw(size, Vehicle.Cargo, allowRemove: false, ref scrollPosition, ref lastDrawnHeight);
}
