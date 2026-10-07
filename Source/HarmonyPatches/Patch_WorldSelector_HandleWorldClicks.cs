using JetBrains.Annotations;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Axle.World;

namespace Axle.HarmonyPatches;

/// <summary>
/// Gives a vehicle the same right-click on the world map that a caravan has.
/// </summary>
/// <remarks>
/// Vanilla's world right-click lives in WorldSelector.HandleWorldClicks and is written entirely in terms of
/// Caravan: it builds a float menu for one, and failing that orders it straight to the clicked tile. A
/// vehicle is not a caravan, so the only way to inherit that interaction is to take the click first and do
/// the same thing for our object - which today is the same fallback, because there are no arrival actions
/// to offer yet.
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

        // Vanilla's own split: at a world object it offers that object's arrival actions, and on empty ground
        // it just orders the traveller there.
        if (Find.WorldObjects.MapParentAt(tile) is not { } mapParent) {
            VehicleWorldTravel.OrderToTile(vehicle, tile);
            return false;
        }

        // A plain FloatMenu, not FloatMenuWorld: the latter removes itself on sight unless the single selected
        // object is a Caravan, which a vehicle never is. What it would add - revalidating the options every
        // few frames against the world click target - is not needed, because the option that matters is
        // re-checked when the vehicle actually arrives.
        Find.WindowStack.Add(new FloatMenu(
            [
                .. VehicleArrivalAction.MenuOptionsFor(vehicle.Vehicle, mapParent,
                    action => VehicleWorldTravel.OrderToTile(vehicle, tile, action))
            ],
            vehicle.LabelCap));
        return false;
    }
}