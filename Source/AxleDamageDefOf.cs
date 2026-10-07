using JetBrains.Annotations;
using RimWorld;
using Verse;

namespace Axle;

/// <summary>
/// Typed handles for Axle's own damage, resolved by name right after all defs load.
/// </summary>
[DefOf]
[UsedImplicitly]
public static class AxleDamageDefOf {
    /// <summary>Filled in by the DefOf binding pass; the null suppression states that to the analyzer.</summary>
    public static DamageDef Axle_VehicleImpact = null!;

    static AxleDamageDefOf() {
        DefOfHelper.EnsureInitializedInCtor(typeof(AxleDamageDefOf));
    }
}
