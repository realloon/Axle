using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// The loading order surface: one gizmo that opens the load dialog. It owns no storage and no plan - it
/// reads the cargo comp and hands the player a window to fill the plan in.
/// </summary>
[UsedImplicitly]
public class CompVehicleLoading : ThingComp {
    /// <summary>Vanilla's own "load" command icon, so the gizmo reads the same as a transporter's.</summary>
    private static readonly Texture2D LoadCommandTex = ContentFinder<Texture2D>.Get("UI/Commands/LoadTransporter");

    private CompVehicleCargo? Cargo => parent.GetComp<CompVehicleCargo>();

    public override IEnumerable<Gizmo> CompGetGizmosExtra() {
        var cargo = Cargo;
        if (cargo == null || parent is not { Spawned: true }) {
            yield break;
        }

        var pending = PendingLabel(cargo);
        yield return new Command_Action {
            defaultLabel = "Load cargo",
            defaultDesc = "Choose what to load into the cargo bay. Haulers will bring it over."
                          + (pending.NullOrEmpty() ? "" : "\n\nStill to load: " + pending),
            icon = LoadCommandTex,
            action = delegate { Find.WindowStack.Add(new Dialog_LoadVehicleCargo(cargo)); },
        };
    }

    /// <summary>What the plan still owes, in the cargo bay's own unit: kg once weighed, else a stack count.</summary>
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
            ? stacks + " (" + mass.ToString("F0") + " kg)"
            : stacks.ToString();
    }
}

[UsedImplicitly]
public class CompProperties_VehicleLoading : CompProperties {
    public CompProperties_VehicleLoading() {
        compClass = typeof(CompVehicleLoading);
    }
}
