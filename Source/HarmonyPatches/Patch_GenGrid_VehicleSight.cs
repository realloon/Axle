using JetBrains.Annotations;
using HarmonyLib;
using Verse;
using Axle.Vehicles;

// ReSharper disable InconsistentNaming

namespace Axle.HarmonyPatches;

/// <remarks>
/// Vanilla sight checks only consult <see cref="EdificeGrid"/>, which a non-building vehicle never enters.
/// Checking <see cref="CoverGrid"/> lets <see cref="VehicleProperties.blocksSight"/> vehicles block line of sight
/// and trigger vanilla corner leaning while moving or parked, without entering <see cref="EdificeGrid"/>.
/// </remarks>
[HarmonyPatch(typeof(GenGrid))]
public static class Patch_GenGrid_VehicleSight {
    [HarmonyPostfix]
    [HarmonyPatch(nameof(GenGrid.CanBeSeenOver), typeof(IntVec3), typeof(Map))]
    [UsedImplicitly]
    public static void CanBeSeenOver(IntVec3 c, Map map, ref bool __result) {
        if (__result && map.coverGrid[c] is Vehicle { props.blocksSight: true }) {
            __result = false;
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(GenGrid.CanBeSeenOverFast), typeof(IntVec3), typeof(Map))]
    [UsedImplicitly]
    public static void CanBeSeenOverFast(IntVec3 c, Map map, ref bool __result) {
        if (__result && map.coverGrid[c] is Vehicle { props.blocksSight: true }) {
            __result = false;
        }
    }
}