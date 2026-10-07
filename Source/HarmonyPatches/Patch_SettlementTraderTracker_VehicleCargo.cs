using JetBrains.Annotations;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.World;

// ReSharper disable InconsistentNaming

namespace Axle.HarmonyPatches;

/// <remarks>
/// Both patched methods begin with playerNegotiator.GetCaravan() and use it unguarded, so a negotiator
/// riding in a vehicle would crash them. Supplying the cargo bay as the player's side is the whole change.
/// </remarks>
[HarmonyPatch(typeof(Settlement_TraderTracker))]
public static class Patch_SettlementTraderTracker_VehicleCargo {
    [HarmonyPrefix]
    [HarmonyPatch(nameof(Settlement_TraderTracker.ColonyThingsWillingToBuy))]
    [UsedImplicitly]
    public static bool ColonyThingsWillingToBuy(Pawn playerNegotiator, ref IEnumerable<Thing> __result) {
        var bay = VehicleTradeUtility.BayCarrying(playerNegotiator);
        if (bay == null) {
            return true;
        }

        // A copy: this list is read while the player adjusts the deal. Whether a thing may be sold at all is
        // the deal's own question, so it is not repeated here.
        __result = new List<Thing>(bay.Contents);
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(nameof(Settlement_TraderTracker.GiveSoldThingToPlayer))]
    [UsedImplicitly]
    public static bool GiveSoldThingToPlayer(Thing toGive, int countToGive, Pawn playerNegotiator,
        Settlement ___settlement) {
        var vehicle = VehicleTradeUtility.VehicleCarrying(playerNegotiator);
        if (vehicle == null) {
            return true;
        }

        var thing = toGive.SplitOff(countToGive);
        thing.PreTraded(TradeAction.PlayerBuys, playerNegotiator, ___settlement);

        // Ask how much the bay can take before splitting anything off: the part that went in cannot be told
        // apart from the part that did not.
        var fits = Mathf.Min(thing.stackCount, vehicle.Cargo.hold.GetCountCanAccept(thing));
        var all = fits == thing.stackCount;
        if (fits > 0) {
            vehicle.Cargo.hold.TryAdd(all ? thing : thing.SplitOff(fits));
        }

        if (all || playerNegotiator.inventory.innerContainer.TryAdd(thing)) {
            return false;
        }

        Log.Error("Axle: nowhere to put bought " + thing + ".");
        thing.Destroy();

        return false;
    }
}