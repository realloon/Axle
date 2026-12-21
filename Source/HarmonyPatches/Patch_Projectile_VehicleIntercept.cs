using JetBrains.Annotations;
using HarmonyLib;
using Verse;

// ReSharper disable InconsistentNaming

namespace Axle.HarmonyPatches;

/// <remarks>
/// Vehicles stay at <see cref="FillCategory.Partial"/> to avoid edifice and fog-grid assumptions in vanilla.
/// Promoting <see cref="VehicleProperties.blocksSight"/> hulls to <see cref="FillCategory.Full"/> inside
/// <c>CheckForFreeIntercept</c> makes passing projectiles (beyond vanilla's 5-cell shooter grace range)
/// 100% collide with the vehicle instead of slipping through at partial cover rates.
/// </remarks>
[HarmonyPatch(typeof(Projectile), "CheckForFreeIntercept")]
[UsedImplicitly]
public static class Patch_Projectile_VehicleIntercept {
    [HarmonyPostfix]
    [HarmonyInfix(typeof(ThingDef), nameof(ThingDef.Fillage), InnerTargetKind.Getter)]
    [UsedImplicitly]
    public static void InterceptPassingShots(ThingDef __instance, ref FillCategory __result) {
        if (__result == FillCategory.Partial &&
            __instance.GetModExtension<VehicleProperties>() is { blocksSight: true }) {
            __result = FillCategory.Full;
        }
    }
}