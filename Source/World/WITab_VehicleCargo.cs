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

    public WITab_VehicleCargo() {
        labelKey = "Axle aboard";
    }

    /// <summary>The selected world object. This tab is only registered for a vehicle's own def.</summary>
    private VehicleWorldObject Vehicle => (VehicleWorldObject)SelObject;

    protected override void UpdateSize() {
        base.UpdateSize();
        size = new Vector2(460f, Mathf.Min(420f, PaneTopY - 30f));
    }

    protected override void FillTab() {
        var rect = new Rect(0f, 0f, size.x, size.y).ContractedBy(10f);
        var cargo = Vehicle.Cargo;
        var y = 0f;

        foreach (var bay in cargo.bays) {
            Widgets.Label(new Rect(0f, y, rect.width, 22f), bay.Props.label + ": " + bay.Usage);
            y += 22f;
        }

        var crew = cargo.Bay(CargoBayKind.Crew);
        var names = crew == null ? null : string.Join(", ", crew.Contents.Select(pawn => pawn.LabelShort));
        Widgets.Label(new Rect(0f, y, rect.width, 22f),
            names.NullOrEmpty() ? "Nobody aboard." : "Riding: " + names);
        y += 26f;
        Widgets.DrawLineHorizontal(0f, y, rect.width);
        y += 6f;

        var goods = cargo.Bay(CargoBayKind.Cargo);
        var items = goods == null ? new List<Thing>() : goods.Contents.ToList();
        var outRect = new Rect(0f, y, rect.width, rect.height - y);
        if (items.Count == 0) {
            Widgets.Label(outRect, "No cargo aboard.");
            return;
        }

        var viewRect = new Rect(0f, 0f, outRect.width - 16f, items.Count * 28f);
        Widgets.BeginScrollView(outRect, ref scrollPosition, viewRect);
        for (var i = 0; i < items.Count; i++) {
            var row = new Rect(0f, i * 28f, viewRect.width, 26f);
            Widgets.ThingIcon(new Rect(row.x, row.y, 24f, 24f), items[i]);
            Widgets.Label(new Rect(row.x + 30f, row.y, row.width - 30f, 24f),
                items[i].LabelCap + " x" + items[i].stackCount);
        }

        Widgets.EndScrollView();
    }
}