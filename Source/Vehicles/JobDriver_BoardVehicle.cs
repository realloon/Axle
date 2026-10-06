using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>
/// Walks a pawn up to a vehicle and puts it in the crew bay, the same way vanilla's
/// JobDriver_EnterTransporter does.
/// </summary>
/// <remarks>
/// A vehicle - unlike a shuttle - can drive off mid-walk, and <see cref="Toils_Goto.GotoThing"/> still
/// fits: it hands the pather a thing target once, arrival means CanReachImmediate(Touch) so a pawn can
/// only ever climb in while it is actually touching, and Pawn_PathFollower re-tests NeedNewPath() on its
/// own 30-tick interval, re-pathing only when the target has moved away from where the path was computed.
/// That keeps chasing a moving vehicle bounded to the pather's own schedule, with no per-tick work here.
/// </remarks>
[UsedImplicitly]
public class JobDriver_BoardVehicle : JobDriver {
    private const TargetIndex VehicleInd = TargetIndex.A;

    private CompVehicleCargo? Cargo => (job.GetTarget(VehicleInd).Thing as Vehicle)?.GetComp<CompVehicleCargo>();

    public override bool TryMakePreToilReservations(bool errorOnFailed) {
        return true;
    }

    protected override IEnumerable<Toil> MakeNewToils() {
        this.FailOnDespawnedOrNull(VehicleInd);

        yield return Toils_Goto.GotoThing(VehicleInd, PathEndMode.Touch);

        var board = ToilMaker.MakeToil("BoardVehicle");
        board.initAction = delegate {
            // Whether a vehicle has a crew bay is a property of its def, so it is asked once here rather
            // than guarded on every tick of the walk.
            var crew = Cargo?.Bay(CargoBayKind.Crew);
            if (crew == null) {
                Messages.Message("Axle: the vehicle has no crew bay.", pawn, MessageTypeDefOf.RejectInput, historical: false);
                EndJobWith(JobCondition.Incompletable);
                return;
            }

            var report = crew.TryAdd(pawn);
            if (report.Accepted) {
                return;
            }

            // The seat can be taken while the pawn walks over, so say what actually went wrong.
            Messages.Message("Axle: cannot board: " + report.Reason, pawn, MessageTypeDefOf.RejectInput, historical: false);
            EndJobWith(JobCondition.Incompletable);
        };
        yield return board;
    }
}
