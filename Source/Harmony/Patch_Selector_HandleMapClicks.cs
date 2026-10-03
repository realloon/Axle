using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle;

/// <summary>
/// Gives selected vehicles the drafted-pawn style order: right-click a cell to drive there.
/// Vanilla's <see cref="Selector"/> only builds a float menu when pawns are selected
/// (<c>button == 1 &amp;&amp; SelectedPawns.Any()</c>), so we intercept that specific case and
/// issue the move directly, then consume the event.
/// </summary>
[HarmonyPatch(typeof(Selector), "HandleMapClicks")]
public static class Patch_Selector_HandleMapClicks
{
    private static readonly List<Vehicle> tmpVehicles = new List<Vehicle>();

    [HarmonyPrefix]
    public static bool Prefix()
    {
        if (Event.current.type != EventType.MouseDown || Event.current.button != 1)
        {
            return true;
        }

        // If any pawn is selected, let vanilla handle the right-click as usual.
        if (Find.Selector.SelectedPawns.Count > 0)
        {
            return true;
        }

        tmpVehicles.Clear();
        List<object> selected = Find.Selector.SelectedObjects;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] is Vehicle vehicle)
            {
                tmpVehicles.Add(vehicle);
            }
        }
        if (tmpVehicles.Count == 0)
        {
            return true;
        }

        Map map = Find.CurrentMap;
        if (map == null)
        {
            return true;
        }

        IntVec3 cell = UI.MouseCell();
        if (!cell.InBounds(map))
        {
            return true;
        }

        for (int i = 0; i < tmpVehicles.Count; i++)
        {
            tmpVehicles[i].follower?.SetDestination(cell);
        }

        Event.current.Use();
        return false;
    }
}
