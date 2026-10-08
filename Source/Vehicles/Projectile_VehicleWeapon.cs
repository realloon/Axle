using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// The part of a vehicle weapon's shot that is ours: it starts where the barrel is, not at the middle of the
/// vehicle. Everything else - where it goes, what it hits, whether it explodes - is vanilla's.
/// </summary>
[UsedImplicitly]
public static class VehicleWeaponShot {
    /// <summary>
    /// Replaces the launch point with the barrel the shot left, if a vehicle fired it, and reports whether it did.
    /// Called from a launching projectile, which is why the muzzle only ever belongs to one shot.
    /// </summary>
    public static bool TakeMuzzle(Thing launcher, ref Vector3 origin) {
        if (launcher is not Vehicle vehicle || vehicle.pendingMuzzle is not { } muzzle) {
            return false;
        }

        vehicle.pendingMuzzle = null;
        origin = muzzle;
        return true;
    }
}

[UsedImplicitly]
public class Projectile_VehicleWeapon : Bullet {
    public override void Launch(Thing launcher, Vector3 origin, LocalTargetInfo usedTarget,
        LocalTargetInfo intendedTarget, ProjectileHitFlags hitFlags, bool preventFriendlyFire = false,
        Thing? equipment = null, ThingDef? targetCoverDef = null) {
        var fromBarrel = VehicleWeaponShot.TakeMuzzle(launcher, ref origin);

        base.Launch(launcher, origin, usedTarget, intendedTarget, hitFlags, preventFriendlyFire, equipment,
            targetCoverDef);

        // Vanilla spawns the projectile on the caster's own cell, which for a vehicle is the middle of the hull,
        // while it flies from the barrel: put the thing itself where the shot came from.
        if (fromBarrel) {
            Position = origin.ToIntVec3();
        }
    }
}

/// <summary>A vehicle weapon's explosive shot, which is a missile or a grenade rather than a bullet.</summary>
[UsedImplicitly]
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
