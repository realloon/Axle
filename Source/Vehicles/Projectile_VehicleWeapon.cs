using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// The part of a vehicle weapon's shot that is ours: it starts at the barrel, not the middle of the vehicle.
/// </summary>
[UsedImplicitly]
public static class VehicleWeaponShot {
    /// <summary>
    /// Replaces the launch point with the barrel the shot left. Called from a launching projectile, so the
    /// muzzle only ever belongs to one shot.
    /// </summary>
    public static bool TakeMuzzle(Thing launcher, ref Vector3 origin) {
        if (launcher is not Vehicle { pendingMuzzle: { } muzzle } vehicle) {
            return false;
        }

        vehicle.pendingMuzzle = null;
        origin = muzzle;
        return true;
    }
}

[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class Projectile_VehicleWeapon : Bullet {
    public override void Launch(Thing launcher, Vector3 origin, LocalTargetInfo usedTarget,
        LocalTargetInfo intendedTarget, ProjectileHitFlags hitFlags, bool preventFriendlyFire = false,
        Thing? equipment = null, ThingDef? targetCoverDef = null) {
        var fromBarrel = VehicleWeaponShot.TakeMuzzle(launcher, ref origin);

        base.Launch(launcher, origin, usedTarget, intendedTarget, hitFlags, preventFriendlyFire, equipment,
            targetCoverDef);

        // Vanilla spawns the projectile on the caster's cell (the hull middle for a vehicle) though it flies
        // from the barrel: put the thing itself where the shot came from.
        if (fromBarrel) {
            Position = origin.ToIntVec3();
        }
    }
}

[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class Projectile_VehicleExplosive : Projectile_Explosive {
    public override void Launch(Thing launcher, Vector3 origin, LocalTargetInfo usedTarget,
        LocalTargetInfo intendedTarget, ProjectileHitFlags hitFlags, bool preventFriendlyFire = false,
        Thing? equipment = null, ThingDef? targetCoverDef = null) {
        var fromBarrel = VehicleWeaponShot.TakeMuzzle(launcher, ref origin);

        base.Launch(launcher, origin, usedTarget, intendedTarget, hitFlags, preventFriendlyFire, equipment,
            targetCoverDef);

        if (fromBarrel) {
            Position = origin.ToIntVec3();
        }
    }
}