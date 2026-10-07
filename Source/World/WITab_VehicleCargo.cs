using JetBrains.Annotations;
using UnityEngine;
using RimWorld.Planet;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <summary>
/// What is aboard a vehicle while it is out on the world map: the bays, who is riding, and the goods.
/// </summary>
/// <remarks>
/// A WITab rather than the local map's ITab_VehicleCargo, because a world selection is a WorldObject and not a
/// Thing - the two inspect panes are separate systems. Read-only on purpose: unloading is a local map command,
/// and there is nowhere on the world map for goods to be put down.
/// </remarks>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class WITab_VehicleCargo : WITab {
    private Vector2 scrollPosition;
    private float lastDrawnHeight;

    public WITab_VehicleCargo() {
        labelKey = "Axle_ContentsTab";
    }

    /// <summary>The selected world object. This tab is only registered for a vehicle's own def.</summary>
    private VehicleWorldObject Vehicle => (VehicleWorldObject)SelObject;

    protected override void UpdateSize() {
        base.UpdateSize();
        size = new Vector2(460f, Mathf.Min(420f, PaneTopY - 30f));
    }

    /// <summary>
    /// The same panel as the local map shows, except that nothing can be taken out here: there is nowhere on
    /// the world map for goods to be put down, so the rows carry no abandon buttons.
    /// </summary>
    protected override void FillTab() =>
        VehicleContentsPanel.Draw(size, Vehicle.Cargo, allowRemove: false, ref scrollPosition, ref lastDrawnHeight);
}
