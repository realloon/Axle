using JetBrains.Annotations;
using RimWorld;
using Verse;

namespace Axle;

/// <summary>
/// Typed handles for Axle's own jobs, resolved by name right after all defs load so no code has to
/// carry a def name as a string.
/// </summary>
[DefOf]
[UsedImplicitly]
public static class AxleJobDefOf {
    /// <summary>Filled in by the DefOf binding pass; the null suppression states that to the analyzer.</summary>
    public static JobDef Axle_BoardVehicle = null!;

    static AxleJobDefOf() {
        DefOfHelper.EnsureInitializedInCtor(typeof(AxleJobDefOf));
    }
}
