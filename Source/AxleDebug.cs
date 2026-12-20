using JetBrains.Annotations;
using LudeonTK;
using Verse;

namespace Axle;

public static class AxleDebug {
    [DebugAction("Axle", "Spawn test vehicle", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    [UsedImplicitly]
    public static void SpawnTestVehicle() {
        var map = Find.CurrentMap;
        if (map == null) return;

        var cell = UI.MouseCell();
        if (!cell.InBounds(map)) {
            cell = map.Center;
        }

        // Keep the whole 3x5 body on the map.
        cell = new IntVec3(Math.Clamp(cell.x, 1, map.Size.x - 2), 0, Math.Clamp(cell.z, 2, map.Size.z - 3));

        var def = DefDatabase<ThingDef>.GetNamed("Axle_TestVehicle", errorOnFail: false);
        if (def == null) {
            Log.Error("Axle: ThingDef 'Axle_TestVehicle' not found.");
            return;
        }

        var thing = ThingMaker.MakeThing(def);
        GenSpawn.Spawn(thing, cell, map);
    }
}