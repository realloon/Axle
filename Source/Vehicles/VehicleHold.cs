using JetBrains.Annotations;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// Wires the vehicle's capacity rules into both <see cref="GetCountCanAccept"/> and both <c>TryAdd</c>
/// overloads (vanilla haulers transfer via the two-arg overload), and reports stack merges back to
/// <see cref="CompVehicleCargo"/> since <c>ThingOwner.NotifyAddedAndMergedWith</c> only special-cases transporters.
/// </summary>
[UsedImplicitly]
public class VehicleHold(CompVehicleCargo cargo) : ThingOwner<Thing>(cargo) {
    public override int GetCountCanAccept(Thing item, bool canMergeWithExistingStacks = true) {
        // Base first: it rejects null, empty stacks and foreign things, and must answer before the bays.
        var stackLimit = base.GetCountCanAccept(item, canMergeWithExistingStacks);
        return stackLimit <= 0 ? 0 : Math.Min(stackLimit, cargo.AcceptableCount(item));
    }

    public override bool TryAdd(Thing item, bool canMergeWithExistingStacks = true) {
        var allowed = GetCountCanAccept(item, canMergeWithExistingStacks);
        if (allowed <= 0) return false;

        if (allowed < item.stackCount) {
            // Leave the excess on item so ThingOwner.TryTransferToContainer returns it to the source container.
            var split = item.SplitOff(allowed);
            AddTracked(split, canMergeWithExistingStacks);
            return false;
        }

        return AddTracked(item, canMergeWithExistingStacks);
    }

    public override int TryAdd(Thing item, int count, bool canMergeWithExistingStacks = true) {
        var allowed = Math.Min(count, GetCountCanAccept(item, canMergeWithExistingStacks));
        if (allowed <= 0) return 0;

        if (allowed < item.stackCount) {
            var split = item.SplitOff(allowed);
            var added = AddTrackedCount(split, canMergeWithExistingStacks);
            if (!split.Destroyed && !Contains(split) && split.stackCount > 0) {
                item.TryAbsorbStack(split, respectStackLimit: false);
            }

            return added;
        }

        return AddTrackedCount(item, canMergeWithExistingStacks);
    }

    private bool AddTracked(Thing item, bool canMergeWithExistingStacks) {
        var before = item.stackCount;
        var added = base.TryAdd(item, canMergeWithExistingStacks);
        // Any units merged into an existing stack reduced item.stackCount (or destroyed item) without
        // firing IThingHolderEvents.Notify_ItemAdded; only the unmerged remainder fires Notify_ItemAdded.
        var remaining = item.Destroyed ? 0 : item.stackCount;
        var merged = before - remaining;
        if (merged > 0) {
            cargo.Notify_ItemMerged(item, merged);
        }

        return added;
    }

    private int AddTrackedCount(Thing item, bool canMergeWithExistingStacks) {
        var before = item.stackCount;
        var added = AddTracked(item, canMergeWithExistingStacks);
        if (added) return before;

        return before - (item.Destroyed ? 0 : item.stackCount);
    }
}