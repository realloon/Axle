using JetBrains.Annotations;
using Verse;

namespace Axle;

/// <summary>Per-def vehicle tuning, attached through &lt;modExtensions&gt;, so content defs stay plain ThingDefs.</summary>
public class VehicleProperties : DefModExtension {
    /// <summary>Cells per second.</summary>
    [UsedImplicitly] public readonly float moveSpeed = 4f;

    /// <summary>Ticks to cross one world tile; vanilla's walking caravan pace is 3300, so this is twice as fast.</summary>
    [UsedImplicitly] public readonly int worldTicksPerTile = 1650;

    /// <summary>Below this speed, in cells per second, people are shoved aside rather than run into.</summary>
    [UsedImplicitly] public readonly float impactSpeed = 2f;

    /// <summary>Damage to whoever it runs into. 15-30 is what vanilla's own thin roof collapse deals.</summary>
    [UsedImplicitly] public readonly IntRange impactDamage = new(15, 30);


    /// <summary>Degrees per second.</summary>
    [UsedImplicitly] public readonly float turnSpeed = 120f;

    /// <summary>Preferred cornering radius in cells when smoothing turns into circular arcs.</summary>
    [UsedImplicitly] public readonly float turnRadius = 2.5f;

    /// <summary>Base A* cost for one cardinal cell, before terrain cost is added.</summary>
    [UsedImplicitly] public readonly int baseMoveCost = 13;

    /// <summary>Collision is baked in this many steps around the compass; rendering stays continuous.</summary>
    [UsedImplicitly] public readonly int orientationBuckets = 8;
}