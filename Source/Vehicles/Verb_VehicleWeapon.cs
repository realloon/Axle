using JetBrains.Annotations;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// Links a vehicle weapon's verb back to its <see cref="CompVehicleWeapons.WeaponStation"/> so muzzle origin,
/// accuracy and burst cancellation can operate per weapon.
/// </summary>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class Verb_VehicleWeapon : Verb_Shoot {
    public CompVehicleWeapons.WeaponStation? station;

    /// <summary>
    /// Drops the rounds still queued from a burst, so a weapon told to engage something else stops sending its
    /// old target's shots; vanilla otherwise fires the burst out at whatever it started on.
    /// </summary>
    public void CancelBurst() {
        burstShotsLeft = 0;
        ticksToNextBurstShot = 0;
        state = VerbState.Idle;
    }
}