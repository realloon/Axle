using JetBrains.Annotations;
using HarmonyLib;
using UnityEngine;
using Verse;
using Axle.Vehicles;

// ReSharper disable InconsistentNaming

namespace Axle.HarmonyPatches;

/// <remarks>
/// Vanilla launches every projectile from caster.DrawPos (the hull centre for a vehicle) and spawns the
/// projectile thing on the caster's cell. Patching the inner DrawPos read and Launch calls inside
/// Verb_LaunchProjectile.TryCastShot lets any vanilla or modded projectile leave from the weapon's own barrel
/// without custom Projectile subclasses or transient fields on Vehicle.
/// </remarks>
[HarmonyPatch(typeof(Verb_LaunchProjectile), "TryCastShot")]
[UsedImplicitly]
public static class Patch_VerbLaunchProjectile_VehicleMuzzle {
    [HarmonyPostfix]
    [HarmonyInfix(typeof(Thing), nameof(Thing.DrawPos), InnerTargetKind.Getter)]
    [UsedImplicitly]
    public static void UseMuzzleOrigin([HarmonyOuter] Verb_LaunchProjectile __instance, ref Vector3 __result) {
        if (__instance is Verb_VehicleWeapon { station: { } station, caster: Vehicle vehicle }) {
            __result = station.MuzzleFrom(vehicle);
        }
    }

    [HarmonyPostfix]
    [HarmonyInfix(typeof(Projectile), nameof(Projectile.Launch),
        new[] {
            typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo), typeof(LocalTargetInfo),
            typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef)
        })]
    [UsedImplicitly]
    public static void PlaceAtMuzzle(Projectile __instance, Thing launcher, Vector3 origin) {
        if (launcher is not Vehicle || !__instance.Spawned) return;

        var cell = origin.ToIntVec3();
        if (cell.InBounds(__instance.Map)) {
            __instance.Position = cell;
        }
    }
}