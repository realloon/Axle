using JetBrains.Annotations;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// A vehicle weapon's verb. It does nothing but tell the vehicle where the shot leaves from, a moment before
/// vanilla fires it, so that a multi-barrelled weapon alternates between its muzzles; range, accuracy, cover,
/// sounds and explosions are all left to the base class.
/// </summary>
[UsedImplicitly]
public class Verb_VehicleWeapon : Verb_Shoot {
    public CompVehicleWeapons.WeaponStation? station;

    /// <summary>
    /// Drops the rounds still queued from a burst, so a weapon told to engage something else stops sending its
    /// old target's shots. A burst otherwise commits: vanilla fires it out at whatever it started on.
    /// </summary>
    public void CancelBurst() {
        burstShotsLeft = 0;
        ticksToNextBurstShot = 0;
        state = VerbState.Idle;
    }

    protected override bool TryCastShot() {
        var vehicle = caster as Vehicle;
        if (station != null && vehicle != null) {
            vehicle.pendingMuzzle = station.MuzzleFrom(vehicle);
            vehicle.pendingAccuracy = station.props.accuracy;
        }

        var fired = base.TryCastShot();

        if (vehicle != null) {
            vehicle.pendingAccuracy = -1f;
        }

        return fired;
    }
}
