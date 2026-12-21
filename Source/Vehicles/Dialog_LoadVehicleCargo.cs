using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Axle.Vehicles;

/// <remarks>
/// The numbers mean "how much to have aboard", not "how much to fetch", so goods already in the bay are
/// listed alongside those on the ground.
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

        foreach (var transferable in transferables) {
            transferable.interactive = transferable.things.Any(thing =>
                thing.holdingOwner == cargo.hold || (thing.Spawned && cargo.CanLoad(thing)));
            var aboard = Aboard(transferable);
            if (aboard > 0) {
                transferable.AdjustTo(aboard);
            }
        }

        // Target = already aboard + still owed, so reopening keeps the existing order's choices.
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

    private int Aboard(TransferableOneWay transferable) {
        var sum = 0;
        foreach (var thing in transferable.things) {
            if (thing.holdingOwner == cargo.hold) {
                sum += thing.stackCount;
            }
        }

        return sum;
    }

    private float AddedMass() {
        var mass = 0f;
        foreach (var transferable in transferables) {
            if (transferable.AnyThing == null) continue;

            var delta = transferable.CountToTransfer - Aboard(transferable);
            if (delta != 0) {
                mass += delta * transferable.AnyThing.GetStatValue(StatDefOf.Mass);
            }
        }

        return mass;
    }

    public override void DoWindowContents(Rect inRect) {
        var title = new Rect(0f, 0f, inRect.width, 35f);
        Text.Font = GameFont.Medium;
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(title, "Axle_LoadTitle".Translate(cargo.parent.LabelShort.Named("VEHICLE")));
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;

        var listRect = new Rect(0f, 40f, inRect.width, inRect.height - 90f);
        itemsTransfer.OnGUI(listRect, out _);

        var buttons = new Rect(0f, inRect.height - 40f, inRect.width, 40f);
        if (Widgets.ButtonText(new Rect(buttons.center.x - 80f, buttons.y, 160f, 40f), "CancelButton".Translate())) {
            Close();
        }

        if (Widgets.ButtonText(new Rect(buttons.xMax - 160f, buttons.y, 160f, 40f), "AcceptButton".Translate())) {
            Apply();
            Close();
        }
    }

    private void Apply() {
        cargo.toLoad.Clear();

        foreach (var transferable in transferables) {
            var target = transferable.CountToTransfer;
            var aboard = Aboard(transferable);

            if (target > aboard) {
                cargo.AddToTheToLoadList(transferable, target - aboard);
                continue;
            }

            if (target >= aboard) continue;

            var excess = aboard - target;
            foreach (var held in transferable.things) {
                if (excess <= 0) break;
                if (held.holdingOwner != cargo.hold) continue;

                var take = Math.Min(excess, held.stackCount);
                cargo.Drop(held, take);
                excess -= take;
            }
        }
    }
}