using JetBrains.Annotations;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.World;

// ReSharper disable InconsistentNaming

namespace Axle.HarmonyPatches;

/// <remarks>
/// Both patched methods call playerNegotiator.GetCaravan() unguarded and would crash for a negotiator riding
/// in a vehicle; supplying the cargo bay as the player's side is the whole change.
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

        // A copy: this list is read while the player adjusts the deal.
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

        // Compute the bay's capacity before splitting, or the part that went in can't be told from the rest.
        var fits = Math.Min(thing.stackCount, vehicle.Cargo.hold.GetCountCanAccept(thing));
        var all = fits == thing.stackCount;
        if (fits > 0) {
            vehicle.Cargo.hold.TryAdd(all ? thing : thing.SplitOff(fits));
        }

        if (all) {
            return false;
        }

        if (thing is Pawn pawn) {
            Log.Warning("Axle: crew bay full, moving traded pawn " + pawn + " to world pawns.");
            Find.WorldPawns.PassToWorld(pawn);
            return false;
        }

        if (playerNegotiator.inventory.innerContainer.TryAdd(thing)) {
            return false;
        }

        Log.Error("Axle: nowhere to put bought " + thing + ".");
        thing.Destroy();

        return false;
    }
}