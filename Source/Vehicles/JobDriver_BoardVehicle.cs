using JetBrains.Annotations;
using RimWorld;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <remarks>
/// A vehicle, unlike a shuttle, can drive off mid-walk. Toils_Goto.GotoThing still fits: arrival means
/// CanReachImmediate(Touch), so a pawn only climbs in while touching, and Pawn_PathFollower re-tests
/// NeedNewPath() on its own 30-tick interval, so chasing a moving vehicle costs no per-tick work here.
/// </remarks>
[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class JobDriver_BoardVehicle : JobDriver {
    private const TargetIndex VehicleInd = TargetIndex.A;

    private CompVehicleCargo? Cargo => (job.GetTarget(VehicleInd).Thing as Vehicle)?.GetComp<CompVehicleCargo>();

    public override bool TryMakePreToilReservations(bool errorOnFailed) => true;

    protected override IEnumerable<Toil> MakeNewToils() {
        this.FailOnDespawnedOrNull(VehicleInd);

        yield return Toils_Goto.GotoThing(VehicleInd, PathEndMode.Touch);

        var board = ToilMaker.MakeToil();
        board.initAction = delegate {
            // The crew bay is a property of the def, so it is asked once rather than on every tick of the walk.
            var crew = Cargo?.Bay(CargoBayKind.Crew);
            if (crew == null) {
                Messages.Message("Axle_NoCrewBay".Translate(), pawn, MessageTypeDefOf.RejectInput,
                    historical: false);
                EndJobWith(JobCondition.Incompletable);
                return;
            }

            var report = crew.TryAdd(pawn);
            if (report.Accepted) return;

            // The seat can be taken while the pawn walks over, so say what actually went wrong.
            Messages.Message("Axle_CannotBoard".Translate(report.Reason), pawn, MessageTypeDefOf.RejectInput,
                historical: false);
            EndJobWith(JobCondition.Incompletable);
        };
        yield return board;
    }
}