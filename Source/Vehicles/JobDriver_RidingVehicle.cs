using JetBrains.Annotations;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>
/// What a pawn does while riding inside a vehicle.
/// </summary>
/// <remarks>
/// Vanilla's think tree hands every despawned pawn JobDefOf.IdleWhileDespawned, whose driver logs an error as
/// soon as its job string is asked for - and a rider stays on the colonist bar, so it is asked. The error says
/// what to do about it: an inspectible despawned pawn should have a different job, and this is that job.
/// It ends by itself the moment the pawn is back on a map.
/// </remarks>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class JobDriver_RidingVehicle : JobDriver {
    public override bool TryMakePreToilReservations(bool errorOnFailed) => true;

    protected override IEnumerable<Toil> MakeNewToils() {
        AddEndCondition(() => pawn.Spawned ? JobCondition.Succeeded : JobCondition.Ongoing);

        var toil = ToilMaker.MakeToil();
        toil.defaultCompleteMode = ToilCompleteMode.Never;
        yield return toil;
    }
}