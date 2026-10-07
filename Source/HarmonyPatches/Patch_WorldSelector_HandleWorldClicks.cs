using JetBrains.Annotations;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.World;

namespace Axle.HarmonyPatches;

/// <remarks>
/// Not Caravan: vanilla's WorldSelector.HandleWorldClicks is written entirely in terms of one, so a vehicle
/// can only inherit that interaction by taking the click first.
/// </remarks>
[HarmonyPatch(typeof(WorldSelector), "HandleWorldClicks")]
// ReSharper disable once InconsistentNaming
public static class Patch_WorldSelector_HandleWorldClicks {
    [HarmonyPrefix]
    [UsedImplicitly]
    public static bool Prefix() {
        if (Event.current.type != EventType.MouseDown || Event.current.button != 1) {
            return true;
        }

        var selected = Find.WorldSelector.SelectedObjects;
        if (selected.Count != 1 || selected[0] is not VehicleWorldObject vehicle) {
            return true;
        }

        var tile = GenWorld.MouseTile();
        if (!tile.Valid) {
            return true;
        }

        Event.current.Use();

        // Vanilla's own split: at a world object, offer its arrival actions; on empty ground, just drive there.
        if (Find.WorldObjects.MapParentAt(tile) is not { } mapParent) {
            VehicleWorldTravel.OrderToTile(vehicle, tile);
            return false;
        }

        // Not FloatMenuWorld: it removes itself on sight unless the single selected object is a Caravan. Its
        // revalidation is unneeded anyway, because the option is re-checked when the vehicle arrives.
        Find.WindowStack.Add(new FloatMenu(
            [
                .. VehicleArrivalAction.MenuOptionsFor(vehicle.Vehicle, mapParent,
                    action => VehicleWorldTravel.OrderToTile(vehicle, tile, action))
            ],
            vehicle.LabelCap));
        return false;
    }
}