using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace Axle.Vehicles;

/// <summary>
/// The loading order surface: one gizmo that opens the load dialog. It owns no storage and no plan - it
/// reads the cargo comp and hands the player a window to fill the plan in.
/// </summary>
/// <remarks>
/// <see cref="StaticConstructorOnStartup"/> because of the two static textures below, exactly as vanilla's
/// CompTransporter declares it: the type initializer must run on the main thread, since assets cannot be
/// loaded anywhere else.
/// </remarks>
[StaticConstructorOnStartup]
[UsedImplicitly]
public class CompVehicleLoading : ThingComp {
    /// <summary>Vanilla's own "load" command icon, so the gizmo reads the same as a transporter's.</summary>
    private static readonly Texture2D LoadCommandTex = ContentFinder<Texture2D>.Get("UI/Commands/LoadTransporter");

    /// <summary>
    /// Vanilla's cancel texture, which fits here because this really is a cancel: it stops the loading and
    /// leaves everything already aboard in place. It is deliberately not reused for unloading, which is what
    /// the contents tab's own remove buttons are for.
    /// </summary>
    private static readonly Texture2D CancelLoadTex = ContentFinder<Texture2D>.Get("UI/Designators/Cancel");

    /// <summary>
    /// Vanilla's own "eject the contents" icon. Deliberately not the cancel texture above, which vanilla
    /// reuses for unloading a transporter: a cancel glyph says "stop", not "take the goods out".
    /// </summary>
    private static readonly Texture2D UnloadCommandTex = ContentFinder<Texture2D>.Get("UI/Icons/EjectContentFromAtomizer");

    private CompVehicleCargo? Cargo => parent.GetComp<CompVehicleCargo>();

    public override IEnumerable<Gizmo> CompGetGizmosExtra() {
        var cargo = Cargo;
        if (cargo == null || parent is not { Spawned: true }) {
            yield break;
        }

        yield return new Command_Action {
            defaultLabel = "Load cargo",
            defaultDesc = LoadDesc(cargo),
            icon = LoadCommandTex,
            action = delegate { Find.WindowStack.Add(new Dialog_LoadVehicleCargo(cargo)); },
        };

        if (cargo.HasLoadOrder) {
            yield return new Command_Action {
                defaultLabel = "Cancel load",
                defaultDesc = "Stop loading. Anything already aboard stays aboard.",
                icon = CancelLoadTex,
                action = delegate {
                    SoundDefOf.Designate_Cancel.PlayOneShotOnCamera();
                    cargo.CancelLoad();
                },
            };
        }

        // Same offer vanilla's atomizer makes, and the same one-click effect: put the goods on the ground
        // beside the vehicle. Uses the bay's own ejection so it shares the crew's exit path.
        var cargoBay = cargo.Bay(CargoBayKind.Cargo);
        if (cargoBay is { Count: > 0 }) {
            var bay = cargoBay;
            yield return new Command_Action {
                defaultLabel = "Unload cargo",
                defaultDesc = "Take everything out of the cargo bay.",
                icon = UnloadCommandTex,
                action = delegate { bay.EjectAll(); },
            };
        }
    }

    private static string LoadDesc(CompVehicleCargo cargo) {
        var pending = PendingLabel(cargo);
        return "Choose what to load into the cargo bay. Haulers will bring it over."
               + (pending.NullOrEmpty() ? "" : "\n\nStill to load: " + pending);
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
