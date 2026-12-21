using JetBrains.Annotations;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using Verse;
using Axle.Vehicles;

namespace Axle.HarmonyPatches;

/// <summary>
/// Vanilla's <see cref="Selector"/> only handles right-click when pawns are selected, so intercept that
/// case to give selected vehicles the same right-click-to-drive order.
/// </summary>
[HarmonyPatch(typeof(Selector), "HandleMapClicks")]
// ReSharper disable once InconsistentNaming
public static class Patch_Selector_HandleMapClicks {
    private static readonly List<Vehicle> TMPVehicles = [];

    [HarmonyPrefix]
    [UsedImplicitly]
    public static bool Prefix() {
        if (Event.current.type != EventType.MouseDown ||
            Event.current.button != 1 ||
            Find.Selector.SelectedPawns.Count > 0) {
            return true;
        }

        TMPVehicles.Clear();
        var refused = false;
        var selected = Find.Selector.SelectedObjects;
        foreach (var obj in selected) {
            if (obj is not Vehicle vehicle) continue;

            // A departing vehicle ignores move orders; report it rather than swallowing the click.
            if (vehicle.GetComp<CompVehicleWorldTravel>()?.Departing == true) {
                refused = true;
                Messages.Message("Axle_LeavingForWorldMap".Translate(vehicle.LabelShort.Named("VEHICLE")), vehicle,
                    MessageTypeDefOf.RejectInput, historical: false);
                continue;
            }

            TMPVehicles.Add(vehicle);
        }

        if (TMPVehicles.Count == 0) {
            if (!refused) {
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