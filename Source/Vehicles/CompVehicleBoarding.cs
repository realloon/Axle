using JetBrains.Annotations;
using RimWorld;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

[UsedImplicitly]
public class CompVehicleBoarding : ThingComp {
    private CompVehicleCargo? Cargo => parent.GetComp<CompVehicleCargo>();

    private CargoBay? Crew => Cargo?.Bay(CargoBayKind.Crew);

    public override IEnumerable<FloatMenuOption> CompFloatMenuOptions(Pawn selPawn) {
        var report = CanBoard(selPawn);
        yield return report.Accepted
            ? new FloatMenuOption("Axle_Board".Translate(parent.Label.Named("VEHICLE")), () => Board(selPawn))
            : new FloatMenuOption(
                "Axle_BoardRefused".Translate(parent.Label.Named("VEHICLE"), report.Reason.Named("REASON")), null);
    }

    public override IEnumerable<FloatMenuOption> CompMultiSelectFloatMenuOptions(IEnumerable<Pawn> selPawns) {
        List<Pawn> boarders = [];
        string? refused = null;
        foreach (var pawn in selPawns) {
            var report = CanBoard(pawn);
            if (report.Accepted) {
                boarders.Add(pawn);
            } else {
                refused ??= report.Reason;
            }
        }

        if (boarders.Count == 0) {
            yield return new FloatMenuOption(
                "Axle_BoardRefused".Translate(parent.Label.Named("VEHICLE"),
                    (refused ?? "Axle_BoardNoPath".Translate()).Named("REASON")), null);
            yield break;
        }

        yield return new FloatMenuOption("Axle_Board".Translate(parent.Label.Named("VEHICLE")), () => {
            foreach (var pawn in boarders) {
                // The menu is built now and clicked later, so the seat may be gone by now.
                if (CanBoard(pawn).Accepted) {
                    Board(pawn);
                }
            }
        });
    }

    public override IEnumerable<Gizmo> CompGetGizmosExtra() {
        var crew = Crew;
        if (crew == null || crew.Count == 0 || parent is not { Spawned: true }) {
            yield break;
        }

        yield return new Command_Action {
            defaultLabel = "Axle_Disembark".Translate(),
            defaultDesc = "Axle_DisembarkDesc".Translate(),
            icon = TexCommand.ReleaseAnimals,
            action = crew.EjectAll,
        };
    }

    private AcceptanceReport CanBoard(Pawn pawn) {
        if (parent is not Vehicle { Spawned: true }) {
            return "Axle_BoardVehicleGone".Translate();
        }

        var crew = Crew;
        if (crew == null) {
            return "Axle_BoardNoCrewBay".Translate();
        }

        var report = crew.CanAccept(pawn);
        if (!report.Accepted) {
            return report.Reason;
        }

        return pawn.CanReach(parent, PathEndMode.Touch, Danger.Deadly)
            ? AcceptanceReport.WasAccepted
            : "Axle_BoardNoPath".Translate();
    }

    private void Board(Pawn pawn) {
        pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(AxleJobDefOf.Axle_BoardVehicle, parent), JobTag.Misc);
    }
}

[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class CompProperties_VehicleBoarding : CompProperties {
    public CompProperties_VehicleBoarding() {
        compClass = typeof(CompVehicleBoarding);
    }
}