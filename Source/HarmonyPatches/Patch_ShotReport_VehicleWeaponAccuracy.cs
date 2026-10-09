using JetBrains.Annotations;
using HarmonyLib;
using Verse;
using Axle.Vehicles;

namespace Axle.HarmonyPatches;

/// <remarks>
/// Vanilla takes a single accuracy stat off the caster - a building's, which a vehicle has only one of - and there
/// is no way to give it a per-shot value: the stat is read through an extension method and the verb's
/// GetHitChanceFactor is not virtual. HitFactorFromShooter, however, takes an optional accuracy of its own, which
/// is exactly this hook: the firing weapon puts its value there, and vanilla does the rest - the falloff with
/// distance included.
/// </remarks>
[HarmonyPatch(typeof(ShotReport), nameof(ShotReport.HitFactorFromShooter))]
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public static class Patch_ShotReport_VehicleWeaponAccuracy {
    [HarmonyPrefix]
    [UsedImplicitly]
    public static void UseWeaponAccuracy(Thing caster, ref float? acc) {
        if (caster is Vehicle { pendingAccuracy: >= 0f } vehicle) {
            acc = vehicle.pendingAccuracy;
        }
    }
}