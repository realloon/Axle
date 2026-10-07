using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// Picks what a vehicle's cargo bay should hold. Modelled on vanilla's Dialog_LoadTransporters: the same
/// TransferableOneWayWidget, so counts, mass and the "space left" column behave the way a player already
/// expects from a transporter, minus the pawns - people walk in under their own orders.
/// </summary>
/// <remarks>
/// The numbers mean "how much to have aboard", not "how much to fetch", which is why goods already in the
/// bay are listed alongside the ones on the ground: raising a row brings more over, lowering it takes the
/// difference back out. That is also why there is no Clear button - clearing a row would mean "unload all of
/// this", which is exactly what the Cancel load command is for, and having both would be ambiguous.
/// </remarks>
// ReSharper disable once InconsistentNaming
public class Dialog_LoadVehicleCargo : Window {
    private readonly CompVehicleCargo cargo;
    private readonly Map map;
    private List<TransferableOneWay> transferables = [];
    private readonly TransferableOneWayWidget itemsTransfer;

    public Dialog_LoadVehicleCargo(CompVehicleCargo cargo) {
        this.cargo = cargo;
        map = cargo.parent.Map;

        forcePause = true;
        absorbInputAroundWindow = true;
        closeOnCancel = true;

        CalculateTransferables();
        itemsTransfer = new TransferableOneWayWidget(
            transferables,
            sourceLabel: null,
            destinationLabel: null,
            sourceCountDesc: "Axle_HowMuchAboard".Translate(),
            drawMass: true,
            ignorePawnInventoryMass: IgnorePawnsInventoryMode.IgnoreIfAssignedToUnload,
            availableMassGetter: () => cargo.FreeCargoMass - AddedMass());
    }

    public override Vector2 InitialSize => new(800f, 600f);

    /// <summary>
    /// Every row the player could want: what a bay would take from the map - loose items and stockpiles,
    /// including shelves, but never something locked inside another container or reserved by someone else -
    /// plus what is already in the bay, so a loaded row can be brought back down again. Forbidden items are
    /// listed too and then marked unselectable, so a player looking at loot sees it and why it cannot be taken.
    /// </summary>
    private void CalculateTransferables() {
        transferables = [];

        var bay = cargo.Bay(CargoBayKind.Cargo);
        if (bay != null) {
            foreach (var held in bay.Contents) {
                Add(held);
            }
        }

        foreach (var thing in CaravanFormingUtility.AllReachableColonyItems(map,
                     allowEvenIfOutsideHomeArea: !map.IsPlayerHome)) {
            if (cargo.AcceptsForLoad(thing)) {
                Add(thing);
            }
        }

        // Interactive is per transferable, so a row is shut off only when nothing in it could move at all:
        // nothing aboard to take out, and nothing on the ground this vehicle may haul.
        foreach (var transferable in transferables) {
            transferable.interactive = transferable.things.Any(thing =>
                thing.Spawned ? cargo.CanLoad(thing) : cargo.Accepts(thing));
        }

        // Open on what is wanted rather than resetting the player's choices: the target for a row is what is
        // already aboard plus what the existing order still owes it.
        foreach (var planned in cargo.toLoad) {
            if (planned.CountToTransfer <= 0 || planned.AnyThing == null) {
                continue;
            }

            var shown = TransferableUtility.TransferableMatching(planned.AnyThing, transferables,
                TransferAsOneMode.PodsOrCaravanPacking);
            if (shown is { interactive: true }) {
                shown.AdjustTo(Aboard(shown) + planned.CountToTransfer);
            }
        }
    }

    private void Add(Thing thing) {
        var existing =
            TransferableUtility.TransferableMatching(thing, transferables, TransferAsOneMode.PodsOrCaravanPacking);
        if (existing == null) {
            existing = new TransferableOneWay();
            transferables.Add(existing);
        }

        existing.things.Add(thing);
    }

    /// <summary>How much of a row's def is already in the bay.</summary>
    private int Aboard(TransferableOneWay transferable) {
        var bay = cargo.Bay(CargoBayKind.Cargo);
        return bay == null
            ? 0
            : bay.Contents.Where(thing => thing.def == transferable.ThingDef).Sum(thing => thing.stackCount);
    }

    /// <summary>The mass the dialog would add to the bay, which is the part the available-mass column cares about.</summary>
    private float AddedMass() {
        var mass = 0f;
        foreach (var transferable in transferables) {
            if (transferable.CountToTransfer <= 0 || transferable.AnyThing == null) continue;

            var added = transferable.CountToTransfer - Aboard(transferable);
            if (added > 0) {
                mass += added * transferable.AnyThing.GetStatValue(StatDefOf.Mass);
            }
        }

        return mass;
    }

    public override void DoWindowContents(Rect inRect) {
        var title = new Rect(0f, 0f, inRect.width, 35f);
        Text.Font = GameFont.Medium;
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(title, "Axle_LoadTitle".Translate(cargo.parent.LabelShort));
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;

        var listRect = new Rect(0f, 40f, inRect.width, inRect.height - 90f);
        itemsTransfer.OnGUI(listRect, out _);

        var buttons = new Rect(0f, inRect.height - 40f, inRect.width, 40f);
        if (Widgets.ButtonText(new Rect(buttons.center.x - 80f, buttons.y, 160f, 40f), "Cancel")) {
            Close();
        }

        if (Widgets.ButtonText(new Rect(buttons.xMax - 160f, buttons.y, 160f, 40f), "Accept")) {
            Apply();
            Close();
        }
    }

    /// <summary>
    /// Makes the bay match the dialog: rows above what is aboard become hauling orders, rows below it are
    /// partly put back on the ground.
    /// </summary>
    private void Apply() {
        cargo.toLoad.Clear();

        var bay = cargo.Bay(CargoBayKind.Cargo);
        foreach (var transferable in transferables) {
            var target = transferable.CountToTransfer;
            var aboard = Aboard(transferable);

            if (target > aboard) {
                cargo.AddToTheToLoadList(transferable, target - aboard);
                continue;
            }

            if (target >= aboard || bay == null) continue;

            // Snapshot: dropping mutates the hold this walks. Matching by def is right here because a cargo
            // row is one def.
            var excess = aboard - target;
            foreach (var held in bay.Contents.ToList()) {
                if (excess <= 0) break;

                if (held.def != transferable.ThingDef) continue;

                var take = Mathf.Min(excess, held.stackCount);
                cargo.Drop(held, take);
                excess -= take;
            }
        }
    }
}