using JetBrains.Annotations;
using HarmonyLib;
using Verse;
using Axle.Vehicles;

namespace Axle.HarmonyPatches;

/// <remarks>
/// Vanilla reads a single accuracy stat off the caster - a building's, which a vehicle has only one of - and
/// HitFactorFromShooter does not take the firing verb. Intercepting its call inside HitReportFor lets us read
/// the weapon's own accuracy directly from the outer verb for both live shots and UI hit-chance previews.
/// </remarks>
[HarmonyPatch(typeof(ShotReport), nameof(ShotReport.HitReportFor))]
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public static class Patch_ShotReport_VehicleWeaponAccuracy {
    [HarmonyPrefix]
    [HarmonyInfix(typeof(ShotReport), nameof(ShotReport.HitFactorFromShooter))]
    [UsedImplicitly]
    public static void UseWeaponAccuracy([HarmonyOuter] Verb verb, ref float? acc) {
        if (verb is Verb_VehicleWeapon { station.props.accuracy: >= 0f } weapon) {
            acc = weapon.station.props.accuracy;
        }
    }
}