using JetBrains.Annotations;
using HarmonyLib;
using RimWorld;
using Verse;
using Axle.Vehicles;

// ReSharper disable InconsistentNaming

namespace Axle.HarmonyPatches;

/// <summary>
/// Counts goods inside a vehicle as being in a sellable position.
/// </summary>
/// <remarks>
/// TradeDeal only asks this of a negotiator who is not a world pawn, and its answer decides whether the
/// player's goods reach the deal at all. Vanilla spells out the containers that count - gene packs in a bank,
/// books on a shelf - and a vehicle's hold is another one: the goods are somewhere the player controls, not
/// lying fogged on a map.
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