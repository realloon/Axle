using JetBrains.Annotations;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// Tells the vehicle where the shot leaves from, a moment before vanilla fires, so a multi-barrelled weapon
/// alternates between its muzzles; everything else is left to the base class.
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

    protected override bool TryCastShot() {
        var vehicle = caster as Vehicle;
        if (station != null && vehicle != null) {
            vehicle.pendingMuzzle = station.MuzzleFrom(vehicle);
            vehicle.pendingAccuracy = station.props.accuracy;
        }

        var fired = base.TryCastShot();

        vehicle?.pendingAccuracy = -1f;

        return fired;
    }
}