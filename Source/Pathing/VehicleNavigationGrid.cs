using Verse;
using Waylith.Jobs;

namespace Axle.Pathing;

/// <summary>
/// Per-vehicle-type navigation data, baked once per map and reused by every vehicle of that type.
/// Collision is evaluated on cell centers, so a cell counts as covered when its center falls inside
/// the body at some point of the motion.
/// </summary>
public sealed class VehicleNavigationGrid {
    private const int SweepSamples = 4;

    public readonly CellOffset[] offsets;
    public readonly int[] bucketStart;
    public readonly int[] bucketCount;

    public readonly CellOffset[] driveOffsets;
    public readonly int[] driveStart;
    public readonly int[] driveCount;

    public byte[] blocked = [];
    public byte[] driveBlocked = [];

    private bool built;
    private readonly HashSet<int> anchors = [];

    public readonly int buckets;
    public readonly int moves;

    public VehicleNavigationGrid(ThingDef def, int buckets) {
        this.buckets = buckets;
        moves = buckets * 2;
        ComputeOffsets(def.size, buckets, out offsets, out bucketStart, out bucketCount);
        ComputeDriveSweeps(def.size, buckets, out driveOffsets, out driveStart, out driveCount);
    }

    public void Build(int sizeX, int sizeZ, int[] pathGrid, int[] fenceGrid, byte[] parked) {
        if (built) return;

        var cells = sizeX * sizeZ;
        if (blocked.Length != cells * buckets) {
            blocked = new byte[cells * buckets];
        }

        if (driveBlocked.Length != cells * moves) {
            driveBlocked = new byte[cells * moves];
        }

        Bake(sizeX, sizeZ, pathGrid, fenceGrid, parked, blocked, buckets, offsets, bucketStart, bucketCount);
        Bake(sizeX, sizeZ, pathGrid, fenceGrid, parked, driveBlocked, moves, driveOffsets, driveStart, driveCount);
        built = true;
    }

    public void Rebuild(int sizeX, int sizeZ, int[] pathGrid, int[] fenceGrid, byte[] parked) {
        built = false;
        Build(sizeX, sizeZ, pathGrid, fenceGrid, parked);
    }

    /// <summary>
    /// Recomputes only the anchors whose footprint covers one of the changed cells, so an edit costs
    /// (affected anchors x footprint) instead of a whole-map rebuild.
    /// </summary>
    public void RecalculateCells(int sizeX, int sizeZ, List<IntVec3> cells, int[] pathGrid, int[] fenceGrid,
        byte[] parked) {
        if (!built) return;

        anchors.Clear();
        foreach (var d in cells) {
            CollectAnchors(d, sizeX, sizeZ, buckets, offsets, bucketStart, bucketCount);
            CollectAnchors(d, sizeX, sizeZ, moves, driveOffsets, driveStart, driveCount);
        }

        foreach (var anchor in anchors) {
            var (cz, cx) = Math.DivRem(anchor, sizeX);
            BakeCell(blocked, buckets, offsets, bucketStart, bucketCount, cx, cz, sizeX, sizeZ, pathGrid, fenceGrid,
                parked);
            BakeCell(driveBlocked, moves, driveOffsets, driveStart, driveCount, cx, cz, sizeX, sizeZ, pathGrid,
                fenceGrid, parked);
        }
    }

    private static void Bake(int sizeX, int sizeZ, int[] pathGrid, int[] fenceGrid, byte[] parked, byte[] target,
        int entries, CellOffset[] offsets, int[] start, int[] count) {
        var job = new BuildBlockedGridJob(pathGrid, fenceGrid, parked, offsets, start, count, sizeX, sizeZ, entries,
            target);
        WaylithJobRuntime.For(job, sizeX * sizeZ * entries, 256);
    }

    private void CollectAnchors(IntVec3 d, int sizeX, int sizeZ, int entries,
        CellOffset[] anchorOffsets, int[] start, int[] count) {
        for (var b = 0; b < entries; b++) {
            foreach (var o in anchorOffsets.AsSpan(start[b], count[b])) {
                var ax = d.x - o.X;
                var az = d.z - o.Z;
                if ((uint)ax >= (uint)sizeX || (uint)az >= (uint)sizeZ) continue;

                anchors.Add(ax + az * sizeX);
            }
        }
    }

    private static void BakeCell(byte[] target, int entries, CellOffset[] offsets,
        int[] start, int[] count, int cx, int cz, int sizeX, int sizeZ, int[] pathGrid,
        int[] fenceGrid, byte[] parked) {
        var cellBase = (cx + cz * sizeX) * entries;
        for (var b = 0; b < entries; b++) {
            byte value = 0;
            foreach (var o in offsets.AsSpan(start[b], count[b])) {
                var x = cx + o.X;
                var z = cz + o.Z;
                if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) {
                    value = 1;
                    break;
                }

                var idx = x + z * sizeX;
                if (parked[idx] != 0) continue;
                if (pathGrid[idx] < 10000 && fenceGrid[idx] < 10000) continue;

                value = 1;
                break;
            }

            target[cellBase + b] = value;
        }
    }

    private static void ComputeOffsets(IntVec2 size, int buckets, out CellOffset[] offsets,
        out int[] starts, out int[] counts) {
        var lists = new List<CellOffset>[buckets];
        for (var b = 0; b < buckets; b++) {
            var angle = float.DegreesToRadians(b * (360f / buckets));
            lists[b] = Footprint(size, angle, 0f, 0f);
        }

        Flatten(lists, out offsets, out starts, out counts);
    }

    /// <summary>
    /// For each heading and both gears, the cells the body covers as it moves one cell along its
    /// heading. Sampled along the step so the whole swept strip is covered. Entry order is
    /// <c>bucket * 2</c> for forward and <c>bucket * 2 + 1</c> for backward.
    /// </summary>
    private static void ComputeDriveSweeps(IntVec2 size, int buckets, out CellOffset[] offsets,
        out int[] starts, out int[] counts) {
        var moves = buckets * 2;
        var lists = new List<CellOffset>[moves];
        for (var b = 0; b < buckets; b++) {
            var angle = float.DegreesToRadians(b * (360f / buckets));
            var (sin, cos) = MathF.SinCos(angle);
            var dx = (int)MathF.Round(sin);
            var dz = (int)MathF.Round(cos);

            HashSet<CellOffset> forward = [];
            HashSet<CellOffset> backward = [];
            for (var step = 0; step <= SweepSamples; step++) {
                var t = step / (float)SweepSamples;
                AddFootprint(size, angle, dx * t, dz * t, forward);
                AddFootprint(size, angle, -dx * t, -dz * t, backward);
            }

            lists[b * 2] = [.. forward];
            lists[b * 2 + 1] = [.. backward];
        }

        Flatten(lists, out offsets, out starts, out counts);
    }

    private static void AddFootprint(IntVec2 size, float angle, float cx, float cz, HashSet<CellOffset> into) {
        foreach (var o in Footprint(size, angle, cx, cz)) {
            into.Add(o);
        }
    }

    private static List<CellOffset> Footprint(IntVec2 size, float angle, float cx, float cz) {
        var halfW = size.x / 2f;
        var halfH = size.z / 2f;
        var r = (int)MathF.Ceiling(MathF.Sqrt(halfW * halfW + halfH * halfH)) + 2;
        var (s, c) = MathF.SinCos(angle);

        List<CellOffset> list = [];
        for (var dx = -r; dx <= r; dx++) {
            for (var dz = -r; dz <= r; dz++) {
                var rx = dx - cx;
                var rz = dz - cz;
                var u = rx * c - rz * s;
                var v = rx * s + rz * c;
                if (MathF.Abs(u) <= halfW && MathF.Abs(v) <= halfH) {
                    list.Add(new CellOffset(dx, dz));
                }
            }
        }

        return list;
    }

    private static void Flatten(List<CellOffset>[] lists, out CellOffset[] offsets, out int[] starts,
        out int[] counts) {
        var total = 0;
        foreach (var list in lists) {
            total += list.Count;
        }

        offsets = new CellOffset[total];
        starts = new int[lists.Length];
        counts = new int[lists.Length];

        var idx = 0;
        for (var b = 0; b < lists.Length; b++) {
            starts[b] = idx;
            counts[b] = lists[b].Count;
            foreach (var o in lists[b]) {
                offsets[idx++] = o;
            }
        }
    }
}