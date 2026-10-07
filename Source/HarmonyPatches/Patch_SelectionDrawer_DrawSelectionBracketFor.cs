using HarmonyLib;
using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using Verse;
using Axle.Vehicles;

namespace Axle.HarmonyPatches;

/// <summary>
/// Vanilla draws the selection bracket as an axis-aligned rectangle. A vehicle is drawn at a
/// continuous heading, so for a vehicle we place the four corner quads on its oriented footprint
/// and turn each quad by the heading. At a cardinal heading this is identical to vanilla.
/// </summary>
[HarmonyPatch(typeof(SelectionDrawer), nameof(SelectionDrawer.DrawSelectionBracketFor))]
// The static Material has to be built on the main thread; without this the type's initializer can run
// wherever it is first touched.
[StaticConstructorOnStartup]
// ReSharper disable once InconsistentNaming
public static class Patch_SelectionDrawer_DrawSelectionBracketFor {
    private static readonly Material BracketMat =
        MaterialPool.MatFrom("UI/Overlays/SelectionBracket", ShaderDatabase.MetaOverlay);

    [HarmonyPrefix]
    [UsedImplicitly]
    public static bool Prefix(object obj, Material overrideMat) {
        if (obj is not Vehicle vehicle) {
            return true;
        }

        DrawOriented(vehicle, overrideMat);
        return false;
    }

    private static void DrawOriented(Vehicle vehicle, Material overrideMat) {
        var center = vehicle.DrawPos;

        // The same short "jump" vanilla applies when a thing is selected.
        var jump = SelectionDrawer.SelectTimes.TryGetValue(vehicle, out var selectedAt)
            ? Mathf.Max(0f, 1f - (Time.realtimeSinceStartup - selectedAt) / 0.07f)
            : vehicle.def.deselectedSelectionBracketFactor;
        var halfX = 0.5f * (vehicle.def.size.x - 1f) + jump * 0.2f;
        var halfZ = 0.5f * (vehicle.def.size.z - 1f) + jump * 0.2f;

        var heading = vehicle.follower.Heading;
        var rad = heading * Mathf.Deg2Rad;
        var cos = Mathf.Cos(rad);
        var sin = Mathf.Sin(rad);
        var y = AltitudeLayer.MetaOverlays.AltitudeFor();
        var material = overrideMat ?? BracketMat;

        var cornerRotation = 0f;
        for (var i = 0; i < 4; i++) {
            // Corner order matches vanilla: (-x,-z), (+x,-z), (+x,+z), (-x,+z).
            var localX = i == 0 || i == 3 ? -halfX : halfX;
            var localZ = i == 0 || i == 1 ? -halfZ : halfZ;

            // Rotate the corner offset into world space (+z is forward, +x is right).
            var worldX = localX * cos + localZ * sin;
            var worldZ = -localX * sin + localZ * cos;

            var pos = new Vector3(center.x + worldX, y, center.z + worldZ);
            var rot = Quaternion.AngleAxis(heading + cornerRotation, Vector3.up);
            Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(pos, rot, Vector3.one), material, 0);
            cornerRotation -= 90f;
        }
    }
}
