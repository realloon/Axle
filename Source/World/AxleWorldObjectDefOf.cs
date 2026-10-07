using RimWorld;
using Verse;

namespace Axle.World;

/// <summary>World-layer defs this mod needs by name.</summary>
[DefOf]
public static class AxleWorldObjectDefOf {
    /// <summary>Assigned by DefOfHelper during startup, so the def has to exist by then.</summary>
    public static WorldObjectDef Axle_VehicleWorldObject = null!;

    static AxleWorldObjectDefOf() => DefOfHelper.EnsureInitializedInCtor(typeof(AxleWorldObjectDefOf));
}
