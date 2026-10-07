using HarmonyLib;
using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using Verse;
using Axle.Vehicles;

namespace Axle.HarmonyPatches;

/// <summary>
/// Gives selected vehicles the drafted-pawn style order: right-click a cell to drive there.
/// Vanilla's <see cref="Selector"/> only builds a float menu when pawns are selected
/// (<c>button == 1 &amp;&amp; SelectedPawns.Any()</c>), so we intercept that specific case and
/// issue the move directly, then consume the event.
/// </summary>
[HarmonyPatch(typeof(Selector), "HandleMapClicks")]
// ReSharper disable once InconsistentNaming
public static class Patch_Selector_HandleMapClicks {
    private static readonly List<Vehicle> TMPVehicles = [];

    [HarmonyPrefix]
    [UsedImplicitly]
    public static bool Prefix() {
        if (Event.current.type != EventType.MouseDown || Event.current.button != 1) {
            return true;
        }

        if (Find.Selector.SelectedPawns.Count > 0) {
            return true;
        }

        TMPVehicles.Clear();
        var refused = false;
        List<object> selected = Find.Selector.SelectedObjects;
        for (var i = 0; i < selected.Count; i++) {
            if (selected[i] is not Vehicle vehicle) {
                continue;
            }

            // A vehicle on its way out of the map ignores move orders. Say so rather than swallowing the
            // click, the same way the follower reports a destination it cannot path to.
            if (vehicle.GetComp<CompVehicleWorldTravel>()?.Departing == true) {
                refused = true;
                Messages.Message("Axle: " + vehicle.LabelShort + " is leaving for the world map.", vehicle,
                    MessageTypeDefOf.RejectInput, historical: false);
                continue;
            }

            TMPVehicles.Add(vehicle);
        }

        if (TMPVehicles.Count == 0) {
            if (!refused) {
                // Nothing selected that we handle: let vanilla keep the click.
                return true;
            }

            Event.current.Use();
            return false;
        }

        var map = Find.CurrentMap;
        if (map == null) {
            return true;
        }

        var cell = UI.MouseCell();
        if (!cell.InBounds(map)) {
            return true;
        }

        foreach (var t in TMPVehicles) {
            t.follower.SetDestination(cell);
        }

        Event.current.Use();
        return false;
    }
}