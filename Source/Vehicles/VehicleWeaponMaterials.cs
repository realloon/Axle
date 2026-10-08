using System.Collections.Generic;
using JetBrains.Annotations;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// The material for every weapon sprite any vehicle def declares.
/// </summary>
/// <remarks>
/// Loaded in a static constructor, which RimWorld calls on the main thread at startup, rather than when a vehicle
/// spawns: loading a texture or building a material anywhere else risks being off the main thread, which Unity
/// refuses outright and silently leaves nothing to draw.
/// </remarks>
[StaticConstructorOnStartup]
[UsedImplicitly]
public static class VehicleWeaponMaterials {
    private static readonly Dictionary<string, Material> Materials = [];

    static VehicleWeaponMaterials() {
        foreach (var def in DefDatabase<ThingDef>.AllDefsListForReading) {
            if (def.comps?.Find(c => c is CompProperties_VehicleWeapons) is not CompProperties_VehicleWeapons comp) {
                continue;
            }

            foreach (var turret in comp.turrets) {
                if (turret.texPath.NullOrEmpty() || Materials.ContainsKey(turret.texPath)) {
                    continue;
                }

                Materials[turret.texPath] = MaterialPool.MatFrom(ContentFinder<Texture2D>.Get(turret.texPath),
                    ShaderDatabase.Cutout, Color.white);
            }
        }
    }

    public static Material? For(string texPath) =>
        Materials.TryGetValue(texPath, out var material) ? material : null;
}
