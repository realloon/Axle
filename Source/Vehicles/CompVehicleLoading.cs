using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using Verse;
using Verse.Sound;

namespace Axle.Vehicles;

/// <summary>The loading order surface: one gizmo that opens the load dialog.</summary>
/// <remarks>
/// StaticConstructorOnStartup because of the static textures below: assets cannot be loaded off the main thread.
/// </remarks>
[StaticConstructorOnStartup]
public class CompVehicleLoading : ThingComp {
    private static readonly Texture2D LoadCommandTex = ContentFinder<Texture2D>.Get("UI/Commands/LoadTransporter");

    /// <summary>Stops the load and leaves everything already aboard in place; not reused for unloading.</summary>
    private static readonly Texture2D CancelLoadTex = ContentFinder<Texture2D>.Get("UI/Designators/Cancel");

    /// <summary>Deliberately not the cancel texture above: a cancel glyph says "stop", not "take the goods out".</summary>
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
            action = delegate { Find.WindowStack.Add(new Dialog_LoadVehicleCargo(cargo)); },
        };

        if (cargo.HasLoadOrder) {
            yield return new Command_Action {
                defaultLabel = "Axle_CancelLoad".Translate(),
                defaultDesc = "Axle_CancelLoadDesc".Translate(),
                icon = CancelLoadTex,
                action = delegate {
                    SoundDefOf.Designate_Cancel.PlayOneShotOnCamera();
                    cargo.CancelLoad();
                },
            };
        }

        // Vanilla's atomizer equivalent: eject beside the vehicle via the bay's own ejection.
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
               + (pending.NullOrEmpty() ? "" : "\n\n" + "Axle_StillToLoad".Translate(pending));
    }

    /// <summary>What the plan still owes: kg once weighed, else a stack count.</summary>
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
            ? "Axle_PendingMass".Translate(stacks, mass.ToString("F0"))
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