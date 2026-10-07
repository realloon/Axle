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

    /// <summary>
    /// The turret drawn over the body, or empty for none. Its offset is in the vehicle's own frame, so a turret
    /// sitting aft stays aft whichever way the vehicle is pointing.
    /// </summary>
    [UsedImplicitly]
    public readonly string turretTexPath = "";

    /// <summary>World size of the turret sprite, as its own canvas - not the body's, which may differ.</summary>
    [UsedImplicitly]
    public readonly Vector2 turretDrawSize = new(3f, 3f);

    /// <summary>
    /// Where the body's mounting ring is, in the body's own frame: x to its right, z towards its nose. One for the
    /// north/south sprites and one for the east/west ones, since those two pairs were drawn separately and their
    /// raised angles differ - and one each is enough, because the sprites within a pair are mirror images, so the
    /// same offset describes a mirrored sprite: only the sideways part flips, which is done for west.
    /// </summary>
    [UsedImplicitly]
    public readonly Vector2 turretOffsetVertical = new(0f, -0.3f);

    [UsedImplicitly]
    public readonly Vector2 turretOffsetHorizontal = new(-0.15f, -0.25f);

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