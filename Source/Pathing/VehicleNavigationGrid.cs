using Verse;
using Waylith.Jobs;
using Waylith.Profiling;

namespace Axle.Pathing;

public sealed class VehicleNavigationGrid {
    public const int HeadingBuckets = 8;
    public const float BucketAngleStep = 360f / HeadingBuckets;

    /// <summary>
    /// Slight body inset matching visual sprite clearance so continuous 360-degree OBB rotation
    /// stays inside the 8-bucket union (21 cells for 3x5).
    /// </summary>
    public const float BodyInset = 0.08f;

    private const int SweepSamples = 4;

    public readonly IntVec2 bodySize;
    public readonly CellOffset[] offsets;
    public readonly int[] bucketStart;
    public readonly int[] bucketCount;

    public readonly CellOffset[] driveOffsets;
    public readonly int[] driveStart;
    public readonly int[] driveCount;

    public readonly CellOffset[] pivotOffsets;

    public byte[] blocked = [];
    public byte[] driveBlocked = [];
    public byte[] canPivot = [];

    private bool built;
    private readonly HashSet<int> anchors = [];

    public readonly int buckets = HeadingBuckets;
    public readonly int moves = HeadingBuckets * 2;

    public VehicleNavigationGrid(ThingDef def) {
        bodySize = def.size;
        ComputeOffsets(def.size, buckets, out offsets, out bucketStart, out bucketCount, out pivotOffsets);
        ComputeDriveSweeps(def.size, buckets, out driveOffsets, out driveStart, out driveCount);
    }

    public static int NormalizeBucket(int bucket) => (bucket % HeadingBuckets + HeadingBuckets) % HeadingBuckets;

    public static int HeadingToBucket(float heading) => NormalizeBucket((int)MathF.Round(heading / BucketAngleStep));

    public static void CollectFootprintOffsets(IntVec2 size, float headingDegrees, List<IntVec3> into) =>
        SampleFootprint(size, float.DegreesToRadians(headingDegrees), 0f, 0f, into,
            static (list, dx, dz) => list.Add(new IntVec3(dx, 0, dz)));

    public void Build(int sizeX, int sizeZ, int[] pathGrid, int[] fenceGrid, byte[] parked) {
        if (built) return;

        using (FrameProfiler.Scope("Axle.Pathing.BuildGrid")) {
            var cells = sizeX * sizeZ;
            if (blocked.Length != cells * buckets) {
                blocked = new byte[cells * buckets];
            }

            if (driveBlocked.Length != cells * moves) {
                driveBlocked = new byte[cells * moves];
            }

            if (canPivot.Length != cells) {
                canPivot = new byte[cells];
            }

            WaylithJobRuntime.For(
                new BuildPivotGridJob(pathGrid, fenceGrid, parked, pivotOffsets, sizeX, sizeZ, canPivot),
                cells, 256);
            WaylithJobRuntime.For(
                new BuildBlockedGridJob(pathGrid, fenceGrid, parked, canPivot, offsets, bucketStart, bucketCount,
                    sizeX, sizeZ, buckets, blocked),
                cells, 256);
            WaylithJobRuntime.For(
                new BuildDriveBlockedGridJob(pathGrid, fenceGrid, parked, canPivot, driveOffsets, driveStart,
                    driveCount, sizeX, sizeZ, moves, driveBlocked),
                cells, 256);
            built = true;
        }
    }

    public void Rebuild(int sizeX, int sizeZ, int[] pathGrid, int[] fenceGrid, byte[] parked) {
        built = false;
        Build(sizeX, sizeZ, pathGrid, fenceGrid, parked);
    }

    public void RecalculateCells(int sizeX, int sizeZ, List<IntVec3> cells, int[] pathGrid, int[] fenceGrid,
        byte[] parked) {
        if (!built) return;

        using (FrameProfiler.Scope("Axle.Pathing.RecalculateCells")) {
            anchors.Clear();
            foreach (var d in cells) {
                CollectAnchors(d, sizeX, sizeZ, buckets, offsets, bucketStart, bucketCount);
                CollectAnchors(d, sizeX, sizeZ, moves, driveOffsets, driveStart, driveCount);
            }

            foreach (var anchor in anchors) {
                var (cz, cx) = Math.DivRem(anchor, sizeX);
                var pivotOk = IsPivotClearAt(cx, cz, sizeX, sizeZ, pathGrid, fenceGrid, parked, pivotOffsets);
                canPivot[anchor] = pivotOk;
                if (pivotOk != 0) {
                    blocked.AsSpan(anchor * buckets, buckets).Clear();
                } else {
                    BakeCell(blocked, buckets, offsets, bucketStart, bucketCount, cx, cz, sizeX, sizeZ, pathGrid,
                        fenceGrid, parked);
                }

                BakeCell(driveBlocked, moves, driveOffsets, driveStart, driveCount, cx, cz, sizeX, sizeZ, pathGrid,
                    fenceGrid, parked);
            }
        }
    }

    internal static byte IsPivotClearAt(int cx, int cz, int sizeX, int sizeZ, int[] pathGrid, int[] fenceGrid,
        byte[] parked, CellOffset[] pivotOffsets) {
        foreach (var o in pivotOffsets) {
            var x = cx + o.X;
            var z = cz + o.Z;
            if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) return 0;

            var idx = x + z * sizeX;
            if (parked[idx] != 0) continue;
            if (pathGrid[idx] >= 10000 || fenceGrid[idx] >= 10000) return 0;
        }

        return 1;
    }

    internal static void BakeCell(byte[] target, int entries, CellOffset[] offsets,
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

    private static void ComputeOffsets(IntVec2 size, int buckets, out CellOffset[] offsets,
        out int[] starts, out int[] counts, out CellOffset[] pivotOffsets) {
        var lists = new List<CellOffset>[buckets];
        HashSet<CellOffset> pivotUnion = [];
        for (var b = 0; b < buckets; b++) {
            var angle = float.DegreesToRadians(b * (360f / buckets));
            var list = Footprint(size, angle, 0f, 0f);
            lists[b] = list;
            foreach (var o in list) {
                pivotUnion.Add(o);
            }
        }

        pivotOffsets = [.. pivotUnion];
        Flatten(lists, out offsets, out starts, out counts);
    }

    /// <summary>Entry order is <c>bucket * 2</c> for forward and <c>bucket * 2 + 1</c> for backward.</summary>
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

    private static void AddFootprint(IntVec2 size, float angle, float cx, float cz, HashSet<CellOffset> into) =>
        SampleFootprint(size, angle, cx, cz, into, static (set, dx, dz) => set.Add(new CellOffset(dx, dz)));

    private static List<CellOffset> Footprint(IntVec2 size, float angle, float cx, float cz) {
        List<CellOffset> list = [];
        SampleFootprint(size, angle, cx, cz, list, static (acc, dx, dz) => acc.Add(new CellOffset(dx, dz)));
        return list;
    }

    private static void SampleFootprint<TState>(IntVec2 size, float angle, float cx, float cz, TState state,
        Action<TState, int, int> emit) {
        var halfW = size.x * 0.5f - BodyInset;
        var halfH = size.z * 0.5f - BodyInset;
        var r = (int)MathF.Ceiling(MathF.Sqrt(halfW * halfW + halfH * halfH)) + 2;
        var (s, c) = MathF.SinCos(angle);

        for (var dx = -r; dx <= r; dx++) {
            for (var dz = -r; dz <= r; dz++) {
                var rx = dx - cx;
                var rz = dz - cz;
                var u = rx * c - rz * s;
                var v = rx * s + rz * c;
                if (MathF.Abs(u) <= halfW && MathF.Abs(v) <= halfH) {
                    emit(state, dx, dz);
                }
            }
        }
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