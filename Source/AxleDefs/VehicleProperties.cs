using Verse;

namespace Axle;

/// <summary>
/// Per-ThingDef vehicle tuning, attached through &lt;modExtensions&gt;.
/// Kept as a DefModExtension so content defs can stay plain ThingDefs.
/// </summary>
public class VehicleProperties : DefModExtension
{
    /// <summary>Forward speed, in cells per second.</summary>
    public float moveSpeed = 4f;

    /// <summary>Turn rate, in degrees per second.</summary>
    public float turnSpeed = 120f;

    /// <summary>Base A* cost for one cardinal cell, before terrain cost is added.</summary>
    public int baseMoveCost = 13;

    /// <summary>
    /// Number of collision orientation buckets. 8 means collision is baked in 45 degree
    /// steps; rendering still uses a continuous heading.
    /// </summary>
    public int orientationBuckets = 8;
}
