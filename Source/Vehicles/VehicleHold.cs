using JetBrains.Annotations;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// Wires the vehicle's capacity rules into the two places vanilla consults: <see cref="GetCountCanAccept"/>
/// decides how much a <c>HaulAIUtility.HaulToContainerJob</c> hauler is told to bring, and <see cref="TryAdd"/>
/// is clamped because it otherwise takes a whole stack the moment any space is left.
/// </summary>
[UsedImplicitly]
public class VehicleHold(CompVehicleCargo cargo) : ThingOwner<Thing>(cargo) {
    public override int GetCountCanAccept(Thing item, bool canMergeWithExistingStacks = true) {
        // Base first: it rejects null, empty stacks and foreign things, and must answer before the bays.
        var stackLimit = base.GetCountCanAccept(item, canMergeWithExistingStacks);
        return stackLimit <= 0 ? 0 : Mathf.Min(stackLimit, cargo.AcceptableCount(item));
    }

    public override int TryAdd(Thing item, int count, bool canMergeWithExistingStacks = true) {
        var allowed = Mathf.Min(count, GetCountCanAccept(item, canMergeWithExistingStacks));
        return allowed <= 0 ? 0 : base.TryAdd(item, allowed, canMergeWithExistingStacks);
    }
}