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
    /// <remarks>
    /// On the world map the vehicle is despawned inside VehicleWorldObject, so <c>t.SpawnedParentOrMe</c> and
    /// <c>t.MapHeld</c> are null; falling through into vanilla's room/fog checks would throw.
    /// </remarks>
    [HarmonyPrefix]
    [UsedImplicitly]
    public static bool Prefix(Thing t, out string? reason, ref bool __result) {
        if (t.ParentHolder is CompVehicleCargo { parent.Spawned: false }) {
            reason = null;
            __result = true;
            return false;
        }

        reason = null;
        return true;
    }

    /// <remarks>
    /// When the vehicle is spawned on a map, satisfy only the entry <c>t.Spawned</c> check so vanilla's own fog
    /// and <c>PreventPlayerSellingThingsNearby</c> checks still apply.
    /// </remarks>
    [HarmonyPostfix]
    [HarmonyInfix(typeof(Thing), nameof(Thing.Spawned), InnerTargetKind.Getter)]
    [UsedImplicitly]
    public static void AllowVehicleCargoWhenSpawned(Thing __instance, ref bool __result) {
        if (!__result && __instance.ParentHolder is CompVehicleCargo { parent.Spawned: true }) {
            __result = true;
        }
    }
}