using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using Verse;
using Verse.Sound;

namespace Axle.Vehicles;

[StaticConstructorOnStartup]
public class CompVehicleLoading : ThingComp {
    private static readonly Texture2D LoadCommandTex = ContentFinder<Texture2D>.Get("UI/Commands/LoadTransporter");
    private static readonly Texture2D CancelLoadTex = ContentFinder<Texture2D>.Get("UI/Designators/Cancel");

    private static readonly Texture2D UnloadCommandTex =
        ContentFinder<Texture2D>.Get("UI/Icons/EjectContentFromAtomizer");

    private CompVehicleCargo? Cargo => parent.GetComp<CompVehicleCargo>();

    public override IEnumerable<Gizmo> CompGetGizmosExtra() {
        var cargo = Cargo;
        if (cargo == null || parent is not { Spawned: true }) yield break;

        yield return new Command_Action {
            defaultLabel = "Axle_LoadCargo".Translate(),
            defaultDesc = LoadDesc(cargo),
            icon = LoadCommandTex,
            action = () => Find.WindowStack.Add(new Dialog_LoadVehicleCargo(cargo)),
        };

        if (cargo.HasLoadOrder) {
            yield return new Command_Action {
                defaultLabel = "Axle_CancelLoad".Translate(),
                defaultDesc = "Axle_CancelLoadDesc".Translate(),
                icon = CancelLoadTex,
                action = () => {
                    SoundDefOf.Designate_Cancel.PlayOneShotOnCamera();
                    cargo.CancelLoad();
                },
            };
        }

        var cargoBay = cargo.Bay(CargoBayKind.Cargo);
        if (cargoBay is not { Count: > 0 }) yield break;

        yield return new Command_Action {
            defaultLabel = "Axle_UnloadCargo".Translate(),
            defaultDesc = "Axle_UnloadCargoDesc".Translate(),
            icon = UnloadCommandTex,
            action = cargoBay.EjectAll,
        };
    }

    private static string LoadDesc(CompVehicleCargo cargo) {
        var pending = PendingLabel(cargo);
        return "Axle_LoadCargoDesc".Translate().RawText
               + (pending.NullOrEmpty() ? "" : "\n\n" + "Axle_StillToLoad".Translate(pending.Named("PENDING")));
    }

    private static string? PendingLabel(CompVehicleCargo cargo) {
        var mass = 0f;
        var stacks = 0;
        foreach (var transferable in cargo.toLoad) {
            if (transferable.CountToTransfer <= 0) {
                continue;
            }

            stacks += transferable.CountToTransfer;
            if (transferable.AnyThing != null && transferable.AnyThing.def.category != ThingCategory.Pawn) {
                mass += transferable.CountToTransfer * transferable.AnyThing.GetStatValue(StatDefOf.Mass);
            }
        }

        if (stacks == 0) {
            return null;
        }

        return mass > 0f
            ? "Axle_PendingMass".Translate(stacks.Named("COUNT"), mass.ToString("F0").Named("MASS"))
            : stacks.ToString();
    }
}

[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class CompProperties_VehicleLoading : CompProperties {
    public CompProperties_VehicleLoading() {
        compClass = typeof(CompVehicleLoading);
    }
}