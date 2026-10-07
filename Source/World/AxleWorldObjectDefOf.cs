using RimWorld;

namespace Axle.World;

[DefOf]
public static class AxleWorldObjectDefOf {
    // ReSharper disable once InconsistentNaming
    public static readonly WorldObjectDef Axle_VehicleWorldObject = null!;

    static AxleWorldObjectDefOf() => DefOfHelper.EnsureInitializedInCtor(typeof(AxleWorldObjectDefOf));
}