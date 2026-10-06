using JetBrains.Annotations;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// The hold's owner, with the vehicle's capacity rules wired into the two places vanilla consults.
/// <see cref="GetCountCanAccept"/> is what <c>HaulAIUtility.HaulToContainerJob</c> asks before it sends a
/// hauler, so it decides how much a pawn is told to bring; <see cref="TryAdd"/> otherwise takes a whole
/// stack the moment any space is left, so it is clamped too. Without both, a cargo bay's mass limit
/// would be advisory only and haulers could overshoot it.
/// </summary>
[UsedImplicitly]
public class VehicleHold : ThingOwner<Thing> {
    private readonly CompVehicleCargo cargo;

    public VehicleHold(CompVehicleCargo cargo) : base(cargo) {
        this.cargo = cargo;
    }

    public override int GetCountCanAccept(Thing item, bool canMergeWithExistingStacks = true) {
        // Ask the base first: it is what rejects null, an empty stack and anything not held here, and it
        // must answer before the bays are consulted at all.
        var stackLimit = base.GetCountCanAccept(item, canMergeWithExistingStacks);
        return stackLimit <= 0 ? 0 : Mathf.Min(stackLimit, cargo.AcceptableCount(item));
    }

    public override int TryAdd(Thing item, int count, bool canMergeWithExistingStacks = true) {
        var allowed = Mathf.Min(count, GetCountCanAccept(item, canMergeWithExistingStacks));
        return allowed <= 0 ? 0 : base.TryAdd(item, allowed, canMergeWithExistingStacks);
    }
}
