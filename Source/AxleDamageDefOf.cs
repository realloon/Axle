using JetBrains.Annotations;
using RimWorld;
using Verse;

namespace Axle;

[DefOf]
[UsedImplicitly]
public static class AxleDamageDefOf {
    // ReSharper disable once InconsistentNaming
    public static readonly DamageDef Axle_VehicleImpact = null!;

    static AxleDamageDefOf() {
        DefOfHelper.EnsureInitializedInCtor(typeof(AxleDamageDefOf));
    }
}