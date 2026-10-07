using JetBrains.Annotations;
using HarmonyLib;
using RimWorld;
using Verse;
using Axle.Vehicles;

// ReSharper disable InconsistentNaming

namespace Axle.HarmonyPatches;

/// <remarks>
/// TradeDeal only asks this of a negotiator who is not a world pawn, and the answer decides whether the
/// player's goods reach the deal. Vanilla counts a bank's gene packs or a shelf's books; a hold is another.
/// </remarks>
[HarmonyPatch(typeof(TradeDeal), "InSellablePosition")]
public static class Patch_TradeDeal_InSellablePosition {
    [HarmonyPrefix]
    [UsedImplicitly]
    public static bool Prefix(Thing t, out string? reason, ref bool __result) {
        if (t.ParentHolder is not CompVehicleCargo) {
            reason = null;
            return true;
        }

        reason = null;
        __result = true;
        return false;
    }
}