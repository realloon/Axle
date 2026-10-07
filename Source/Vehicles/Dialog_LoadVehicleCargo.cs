using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// Picks what to load into a vehicle's cargo bay. Modelled on vanilla's Dialog_LoadTransporters: the same
/// TransferableOneWayWidget, so counts, mass and the "space left" column behave the way a player already
/// expects from a transporter, minus the pawns - people walk in under their own orders.
/// </summary>
[UsedImplicitly]
public class Dialog_LoadVehicleCargo : Window {
    private readonly CompVehicleCargo cargo;
    private readonly Map map;

    private List<TransferableOneWay> transferables = new();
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
            sourceCountDesc: "Axle: what to load",
            drawMass: true,
            ignorePawnInventoryMass: IgnorePawnsInventoryMode.IgnoreIfAssignedToUnload,
            availableMassGetter: () => cargo.FreeCargoMass - SelectedMass());
    }

    public override Vector2 InitialSize => new(800f, 600f);

    /// <summary>
    /// Everything a bay would take: loose items and stockpiles, including things on shelves, but never
    /// something already locked inside a container or reserved by someone else. Forbidden items are listed
    /// too and then marked unselectable below, so a player looking at loot knows it is there and why it
    /// cannot be taken.
    /// </summary>
    private void CalculateTransferables() {
        transferables = new List<TransferableOneWay>();

        foreach (var thing in CaravanFormingUtility.AllReachableColonyItems(map, allowEvenIfOutsideHomeArea: !map.IsPlayerHome)) {
            if (!cargo.AcceptsForLoad(thing)) {
                continue;
            }

            var existing = TransferableUtility.TransferableMatching(thing, transferables, TransferAsOneMode.PodsOrCaravanPacking);
            if (existing == null) {
                existing = new TransferableOneWay();
                transferables.Add(existing);
            }

            existing.things.Add(thing);
        }

        // Interactive is per transferable, so a row is only shut off when nothing in it could be hauled at
        // all - which is the case the player needs explained. A row mixing forbidden and available units
        // stays selectable; the work giver skips the forbidden ones when it fetches.
        foreach (var transferable in transferables) {
            transferable.interactive = transferable.things.Any(cargo.CanLoad);
        }

        // Show what is already planned rather than resetting the player's choices on every open. A row that
        // is not selectable carries no count either, so reopening and accepting prunes a plan entry that has
        // become unloadable - the same rule that keeps the work giver from chasing it.
        foreach (var planned in cargo.toLoad) {
            if (planned.CountToTransfer <= 0 || planned.AnyThing == null) {
                continue;
            }

            var shown = TransferableUtility.TransferableMatching(planned.AnyThing, transferables, TransferAsOneMode.PodsOrCaravanPacking);
            if (shown is { interactive: true }) {
                shown.AdjustTo(planned.CountToTransfer);
            }
        }
    }

    /// <summary>What the dialog currently has picked, so the available-mass column counts it.</summary>
    private float SelectedMass() {
        var mass = 0f;
        foreach (var transferable in transferables) {
            if (transferable.CountToTransfer <= 0 || transferable.AnyThing == null) {
                continue;
            }

            mass += transferable.CountToTransfer * transferable.AnyThing.GetStatValue(StatDefOf.Mass);
        }

        return mass;
    }

    public override void DoWindowContents(Rect inRect) {
        var title = new Rect(0f, 0f, inRect.width, 35f);
        Text.Font = GameFont.Medium;
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(title, "Load " + cargo.parent.LabelShort);
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;

        var listRect = new Rect(0f, 40f, inRect.width, inRect.height - 90f);
        itemsTransfer.OnGUI(listRect, out _);

        var buttons = new Rect(0f, inRect.height - 40f, inRect.width, 40f);
        var clear = new Rect(buttons.x, buttons.y, 160f, 40f);
        var cancel = new Rect(buttons.center.x - 80f, buttons.y, 160f, 40f);
        var accept = new Rect(buttons.xMax - 160f, buttons.y, 160f, 40f);

        if (Widgets.ButtonText(clear, "Clear")) {
            foreach (var transferable in transferables) {
                transferable.AdjustTo(0);
            }
        }

        if (Widgets.ButtonText(cancel, "Cancel")) {
            Close();
        }

        if (Widgets.ButtonText(accept, "Accept")) {
            Apply();
            Close();
        }
    }

    /// <summary>Replaces the plan with what the dialog now shows, so clearing a row really cancels it.</summary>
    private void Apply() {
        cargo.toLoad.Clear();
        foreach (var transferable in transferables) {
            cargo.AddToTheToLoadList(transferable, transferable.CountToTransfer);
        }
    }
}
