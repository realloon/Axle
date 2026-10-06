using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// Shows each hold in its own unit. Built on <see cref="ITab_ContentsBase"/> so the rows keep vanilla's
/// contents behaviour for free - item card, click a row to select it, the remove button and the count
/// slider beside it. Only the sectioning is ours, because a vehicle names its holds separately and each
/// measures its load in its own unit (heads for the crew, kilograms for cargo).
/// </summary>
[UsedImplicitly]
public class ITab_VehicleCargo : ITab_ContentsBase {
    public ITab_VehicleCargo() {
        labelKey = "Axle cargo";
        containedItemsKey = "Contents";
        size = new Vector2(460f, 300f);
    }

    private CompVehicleCargo? Cargo => (SelThing as Vehicle)?.GetComp<CompVehicleCargo>();

    /// <summary>A vehicle belongs to no faction, so the base test (faction is the player's) hides it.</summary>
    public override bool IsVisible => Cargo is { bays.Count: > 0 };

    /// <summary>Unused: the base consumes this only in its own layout, which a vehicle does not want.</summary>
    public override IList<Thing> container => Cargo?.hold ?? (IList<Thing>)new List<Thing>();

    public override bool UseDiscardMessage => false;

    protected override void DoItemsLists(Rect inRect, ref float curY) {
        var cargo = Cargo;
        if (cargo == null) {
            return;
        }

        Widgets.BeginGroup(inRect);
        foreach (var bay in cargo.bays) {
            Widgets.ListSeparator(ref curY, inRect.width, bay.Label.CapitalizeFirst() + "   " + bay.Usage);
            if (bay.Count == 0) {
                Widgets.NoneLabel(ref curY, inRect.width);
                continue;
            }

            // Snapshot: the remove button mutates the hold while these rows are drawn.
            foreach (var thing in new List<Thing>(bay.Contents)) {
                tmpSingleThing.Clear();
                tmpSingleThing.Add(thing);
                DoThingRow(thing.def, thing.stackCount, tmpSingleThing, inRect.width, ref curY,
                    count => cargo.Drop(thing, count));
                tmpSingleThing.Clear();
            }
        }

        Widgets.EndGroup();
    }
}
