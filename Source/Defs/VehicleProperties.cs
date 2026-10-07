using JetBrains.Annotations;
using Verse;

namespace Axle;

/// <summary>
/// Per-ThingDef vehicle tuning, attached through &lt;modExtensions&gt;.
/// Kept as a DefModExtension so content defs can stay plain ThingDefs.
/// </summary>
public class VehicleProperties : DefModExtension {
    /// <summary>Forward speed, in cells per second.</summary>
    [UsedImplicitly]
    public readonly float moveSpeed = 4f;

    /// <summary>
    /// Ticks to cross one world-map tile, in the same unit vanilla uses for caravans: a walking caravan's
    /// pace is 3300 (about 18 tiles a day), so half that is twice as fast. Terrain, roads and season
    /// multiply it, exactly as they do for a caravan.
    /// </summary>
    [UsedImplicitly]
    public readonly int worldTicksPerTile = 1650;

    /// <summary>
    /// Below this speed, measured in cells per second, a vehicle shoves people out of its way instead of
    /// running into them. Well under a driving speed, so it is really "a vehicle slow enough to be walked
    /// around" against "a vehicle coming at you".
    /// </summary>
    [UsedImplicitly]
    public readonly float impactSpeed = 2f;

    /// <summary>
    /// Damage dealt to whoever the vehicle runs into, mirroring how vanilla crushes someone with a collapsed
    /// roof: the same DamageDefOf.Crush, and the same 15-30 that a thin roof deals.
    /// </summary>
    [UsedImplicitly]
    public readonly IntRange impactDamage = new(15, 30);

    /// <summary>Turn rate, in degrees per second.</summary>
    [UsedImplicitly]
    public readonly float turnSpeed = 120f;

    /// <summary>Base A* cost for one cardinal cell, before terrain cost is added.</summary>
    [UsedImplicitly]
    public readonly int baseMoveCost = 13;

    /// <summary>
    /// Number of collision orientation buckets. 8 means collision is baked in 45 degree
    /// steps; rendering still uses a continuous heading.
    /// </summary>
    [UsedImplicitly]
    public readonly int orientationBuckets = 8;
}