using JetBrains.Annotations;
using RimWorld;
using Verse;

namespace Axle;

/// <summary>
/// Bound by name after all defs load.
/// </summary>
[DefOf]
[UsedImplicitly]
public static class AxleDamageDefOf {
    /// <summary>Filled in by the DefOf binding pass; the null suppression tells the analyzer.</summary>
    // ReSharper disable once InconsistentNaming
    public static readonly DamageDef Axle_VehicleImpact = null!;

    static AxleDamageDefOf() {
        DefOfHelper.EnsureInitializedInCtor(typeof(AxleDamageDefOf));
    }
}