using RimWorld;
using Verse;

// ReSharper disable InconsistentNaming

namespace Axle;

[DefOf]
public static class AxleJobDefOf {
    public static readonly JobDef Axle_BoardVehicle = null!;
    public static readonly JobDef Axle_RidingVehicle = null!;

    static AxleJobDefOf() {
        DefOfHelper.EnsureInitializedInCtor(typeof(AxleJobDefOf));
    }
}