using JetBrains.Annotations;
using Verse;

namespace Axle;

public class VehicleProperties : DefModExtension {
    /// <summary>Cells per second.</summary>
    [UsedImplicitly] public readonly float moveSpeed = 4f;

    /// <summary>Ticks per world tile (vanilla walking caravan is 3300).</summary>
    [UsedImplicitly] public readonly int worldTicksPerTile = 1650;

    /// <summary>Below this speed (cells/s), pawns are shoved aside rather than run over.</summary>
    [UsedImplicitly] public readonly float impactSpeed = 2f;

    [UsedImplicitly] public readonly IntRange impactDamage = new(15, 30);

    /// <summary>Degrees per second.</summary>
    [UsedImplicitly] public readonly float turnSpeed = 120f;

    /// <summary>Preferred cornering radius in cells.</summary>
    [UsedImplicitly] public readonly float turnRadius = 2.5f;

    /// <summary>Number of discrete heading buckets used for baked collision.</summary>
    [UsedImplicitly] public readonly int orientationBuckets = 8;

    /// <summary>When true, the hull blocks line of sight, enables corner leaning, and stops passing shots like a wall.</summary>
    [UsedImplicitly] public readonly bool blocksSight;
}