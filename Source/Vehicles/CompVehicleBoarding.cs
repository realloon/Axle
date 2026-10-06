using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>
/// Orders for the crew bay: send a pawn aboard, or turn the crew out. It owns no storage - it reads
/// the crew bay off <see cref="CompVehicleCargo"/> and turns the decision into a job.
/// </summary>
[UsedImplicitly]
public class CompVehicleBoarding : ThingComp {
    private CompVehicleCargo? Cargo => parent.GetComp<CompVehicleCargo>();

    private CargoBay? Crew => Cargo?.Bay(CargoBayKind.Crew);

    public override IEnumerable<FloatMenuOption> CompFloatMenuOptions(Pawn selPawn) {
        var report = CanBoard(selPawn);
        yield return report.Accepted
            ? new FloatMenuOption("Board", delegate { Board(selPawn); })
            : new FloatMenuOption("Board (" + report.Reason + ")", null);
    }

    public override IEnumerable<FloatMenuOption> CompMultiSelectFloatMenuOptions(IEnumerable<Pawn> selPawns) {
        var boarders = new List<Pawn>();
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
            yield return new FloatMenuOption("Board (" + (refused ?? "no path") + ")", null);
            yield break;
        }

        yield return new FloatMenuOption("Board", delegate {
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

        // Copied out non-nullable so the closure below does not carry a maybe-null bay.
        CargoBay bay = crew;
        yield return new Command_Action {
            defaultLabel = "Disembark crew",
            defaultDesc = "Order everyone in the crew bay to get out.",
            icon = TexCommand.ReleaseAnimals,
            action = delegate { bay.EjectAll(); },
        };
    }

    private AcceptanceReport CanBoard(Pawn pawn) {
        if (parent is not Vehicle { Spawned: true }) {
            return "the vehicle is gone";
        }

        var crew = Crew;
        if (crew == null) {
            return "it has no crew bay";
        }

        var report = crew.CanAccept(pawn);
        if (!report.Accepted) {
            return report.Reason;
        }

        return pawn.CanReach(parent, PathEndMode.Touch, Danger.Deadly) ? AcceptanceReport.WasAccepted : "no path";
    }

    private void Board(Pawn pawn) {
        pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(AxleJobDefOf.Axle_BoardVehicle, parent), JobTag.Misc);
    }
}

[UsedImplicitly]
public class CompProperties_VehicleBoarding : CompProperties {
    public CompProperties_VehicleBoarding() {
        compClass = typeof(CompVehicleBoarding);
    }
}
