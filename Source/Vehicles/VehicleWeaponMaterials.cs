using JetBrains.Annotations;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// The material for every weapon sprite any vehicle def declares.
/// </summary>
/// <remarks>
/// Built in a static constructor, which RimWorld runs on the main thread at startup: loading a texture off the
/// main thread risks Unity refusing the call and leaving nothing to draw.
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

    public static Material? For(string texPath) => Materials.GetValueOrDefault(texPath);
}