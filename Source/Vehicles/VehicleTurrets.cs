using System.Collections.Generic;
using JetBrains.Annotations;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// The turret sprite each vehicle def draws over its body.
/// </summary>
/// <remarks>
/// Loaded here, in a static constructor that RimWorld calls on the main thread at startup, rather than where a
/// vehicle is spawned: loading a texture or building a material anywhere else risks being off the main thread,
/// which Unity refuses outright and silently leaves nothing to draw.
/// </remarks>
[StaticConstructorOnStartup]
[UsedImplicitly]
public static class VehicleTurrets {
    private static readonly Dictionary<ThingDef, Material> Materials = [];

    static VehicleTurrets() {
        foreach (var def in DefDatabase<ThingDef>.AllDefsListForReading) {
            var props = def.GetModExtension<VehicleProperties>();
            if (props == null || props.turretTexPath.NullOrEmpty()) {
                continue;
            }

            Materials[def] = MaterialPool.MatFrom(ContentFinder<Texture2D>.Get(props.turretTexPath),
                ShaderDatabase.Cutout, Color.white);
        }
    }

    public static Material? For(ThingDef def) => Materials.TryGetValue(def, out var material) ? material : null;
}
