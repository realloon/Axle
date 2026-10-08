using JetBrains.Annotations;
using UnityEngine;
using Verse;

namespace Axle;

/// <summary>Per-def vehicle tuning, attached through &lt;modExtensions&gt;, so content defs stay plain ThingDefs.</summary>
public class VehicleProperties : DefModExtension {
    /// <summary>Forward speed, in cells per second.</summary>
    [UsedImplicitly]
    public readonly float moveSpeed = 4f;

    /// <summary>
    /// Ticks to cross one world tile, in vanilla's caravan unit: a walking caravan's pace is 3300, so half
    /// that is twice as fast. Terrain, roads and season multiply it, as they do for a caravan.
    /// </summary>
    [UsedImplicitly]
    public readonly int worldTicksPerTile = 1650;

    /// <summary>Below this speed, in cells per second, people are shoved aside rather than run into.</summary>
    [UsedImplicitly]
    public readonly float impactSpeed = 2f;

    /// <summary>Damage to whoever it runs into. 15-30 is what vanilla's own thin roof collapse deals.</summary>
    [UsedImplicitly]
    public readonly IntRange impactDamage = new(15, 30);


    /// <summary>Turn rate, in degrees per second.</summary>
    [UsedImplicitly]
    public readonly float turnSpeed = 120f;

    /// <summary>Base A* cost for one cardinal cell, before terrain cost is added.</summary>
    [UsedImplicitly]
    public readonly int baseMoveCost = 13;

    /// <summary>Collision is baked in this many steps around the compass; rendering stays continuous.</summary>
    [UsedImplicitly]
    public readonly int orientationBuckets = 8;
}