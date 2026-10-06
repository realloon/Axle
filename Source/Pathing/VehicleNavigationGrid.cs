using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Verse;

namespace Axle.Pathing;

/// <summary>
/// Per-vehicle-type navigation data, baked once per map and reused by every vehicle of that type.
/// Two sets of oriented-body checks are baked:
/// <list type="bullet">
/// <item>resting: the body centered on a cell, one entry per orientation bucket;</item>
/// <item>driving: the body swept from a cell one step along its heading (forward or backward).</item>
/// </list>
/// Collision is evaluated on cell centers, so a cell counts as covered when its center falls inside
/// the body at some point of the motion.
/// </summary>
public sealed class VehicleNavigationGrid : IDisposable {
    public NativeArray<int2> offsets;
    public NativeArray<int> bucketStart;
    public NativeArray<int> bucketCount;

    public NativeArray<int2> driveOffsets;
    public NativeArray<int> driveStart;
    public NativeArray<int> driveCount;

    public NativeArray<byte> blocked;
    public NativeArray<byte> driveBlocked;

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

    public void Build(Map map, NativeArray<byte> parked) {
        if (built) return;

        var cells = map.Size.x * map.Size.z;
        blocked = new NativeArray<byte>(cells * buckets, Allocator.Persistent);
        driveBlocked = new NativeArray<byte>(cells * moves, Allocator.Persistent);

        Bake(map, parked, blocked, buckets, offsets, bucketStart, bucketCount);
        Bake(map, parked, driveBlocked, moves, driveOffsets, driveStart, driveCount);
        built = true;
    }

    public void Rebuild(Map map, NativeArray<byte> parked) {
        if (blocked.IsCreated) {
            blocked.Dispose();
        }

        if (driveBlocked.IsCreated) {
            driveBlocked.Dispose();
        }

        built = false;
        Build(map, parked);
    }

    /// <summary>
    /// Recomputes only the anchors whose footprint covers one of the changed cells, so an edit costs
    /// (affected anchors x footprint) instead of a whole-map rebuild.
    /// </summary>
    public void RecalculateCells(Map map, List<IntVec3> cells, NativeArray<byte> parked) {
        if (!built) return;

        var sizeX = map.Size.x;
        var sizeZ = map.Size.z;
        var pathGrid = map.pathing.Normal.pathGrid.Grid_Unsafe;
        var fenceGrid = map.pathing.FenceBlocked.pathGrid.Grid_Unsafe;

        anchors.Clear();
        foreach (var d in cells) {
            CollectAnchors(d, sizeX, sizeZ, buckets, offsets, bucketStart, bucketCount);
            CollectAnchors(d, sizeX, sizeZ, moves, driveOffsets, driveStart, driveCount);
        }

        foreach (var anchor in anchors) {
            var cx = anchor % sizeX;
            var cz = anchor / sizeX;
            BakeCell(blocked, buckets, offsets, bucketStart, bucketCount, cx, cz, sizeX, sizeZ, pathGrid, fenceGrid,
                parked);
            BakeCell(driveBlocked, moves, driveOffsets, driveStart, driveCount, cx, cz, sizeX, sizeZ, pathGrid,
                fenceGrid, parked);
        }
    }

    public void Dispose() {
        if (blocked.IsCreated) {
            blocked.Dispose();
        }

        if (driveBlocked.IsCreated) {
            driveBlocked.Dispose();
        }

        offsets.Dispose();
        bucketStart.Dispose();
        bucketCount.Dispose();
        driveOffsets.Dispose();
        driveStart.Dispose();
        driveCount.Dispose();
    }

    private static void Bake(Map map, NativeArray<byte> parked, NativeArray<byte> target, int entries,
        NativeArray<int2> offsets, NativeArray<int> start, NativeArray<int> count) {
        var job = new BuildBlockedGridJob {
            pathGrid = map.pathing.Normal.pathGrid.Grid_Unsafe,
            fenceGrid = map.pathing.FenceBlocked.pathGrid.Grid_Unsafe,
            parked = parked,
            offsets = offsets,
            bucketStart = start,
            bucketCount = count,
            sizeX = map.Size.x,
            sizeZ = map.Size.z,
            buckets = entries,
            blocked = target,
        };
        job.Schedule(map.Size.x * map.Size.z * entries, 256).Complete();
    }

    private void CollectAnchors(IntVec3 d, int sizeX, int sizeZ, int entries, NativeArray<int2> offsets,
        NativeArray<int> start, NativeArray<int> count) {
        for (var b = 0; b < entries; b++) {
            var s = start[b];
            var n = count[b];
            for (var i = 0; i < n; i++) {
                var o = offsets[s + i];
                var ax = d.x - o.x;
                var az = d.z - o.y;
                if (ax < 0 || ax >= sizeX || az < 0 || az >= sizeZ) continue;

                anchors.Add(ax + az * sizeX);
            }
        }
    }

    private static void BakeCell(NativeArray<byte> target, int entries, NativeArray<int2> offsets,
        NativeArray<int> start, NativeArray<int> count, int cx, int cz, int sizeX, int sizeZ, NativeArray<int> pathGrid,
        NativeArray<int> fenceGrid, NativeArray<byte> parked) {
        for (var b = 0; b < entries; b++) {
            var s = start[b];
            var n = count[b];

            byte value = 0;
            for (var i = 0; i < n; i++) {
                var o = offsets[s + i];
                var x = cx + o.x;
                var z = cz + o.y;
                if (x < 0 || x >= sizeX || z < 0 || z >= sizeZ) {
                    value = 1;
                    break;
                }

                var idx = x + z * sizeX;
                if (parked[idx] != 0) continue;
                if (pathGrid[idx] < 10000 && fenceGrid[idx] < 10000) continue;

                value = 1;
                break;
            }

            target[(cx + cz * sizeX) * entries + b] = value;
        }
    }

    private static void ComputeOffsets(IntVec2 size, int buckets, out NativeArray<int2> offsets,
        out NativeArray<int> starts, out NativeArray<int> counts) {
        var lists = new List<int2>[buckets];
        for (var b = 0; b < buckets; b++) {
            var angle = b * (360f / buckets) * Mathf.Deg2Rad;
            lists[b] = Footprint(size, angle, 0f, 0f);
        }

        Flatten(lists, out offsets, out starts, out counts);
    }

    /// <summary>
    /// For each heading and both gears, the cells the body covers as it moves one cell along its
    /// heading. Sampled along the step so the whole swept strip is covered. Entry order is
    /// <c>bucket * 2</c> for forward and <c>bucket * 2 + 1</c> for backward.
    /// </summary>
    private static void ComputeDriveSweeps(IntVec2 size, int buckets, out NativeArray<int2> offsets,
        out NativeArray<int> starts, out NativeArray<int> counts) {
        var moves = buckets * 2;
        var lists = new List<int2>[moves];
        for (var b = 0; b < buckets; b++) {
            var angle = b * (360f / buckets) * Mathf.Deg2Rad;
            var dx = Mathf.RoundToInt(Mathf.Sin(angle));
            var dz = Mathf.RoundToInt(Mathf.Cos(angle));

            var forward = new HashSet<int2>();
            var backward = new HashSet<int2>();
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

    private const int SweepSamples = 4;

    private static void AddFootprint(IntVec2 size, float angle, float cx, float cz, HashSet<int2> into) {
        foreach (var o in Footprint(size, angle, cx, cz)) {
            into.Add(o);
        }
    }

    private static List<int2> Footprint(IntVec2 size, float angle, float cx, float cz) {
        var halfW = size.x / 2f;
        var halfH = size.z / 2f;
        var r = Mathf.CeilToInt(Mathf.Sqrt(halfW * halfW + halfH * halfH)) + 2;
        var c = Mathf.Cos(angle);
        var s = Mathf.Sin(angle);

        var list = new List<int2>();
        for (var dx = -r; dx <= r; dx++) {
            for (var dz = -r; dz <= r; dz++) {
                var rx = dx - cx;
                var rz = dz - cz;
                var u = rx * c - rz * s;
                var v = rx * s + rz * c;
                if (Mathf.Abs(u) <= halfW && Mathf.Abs(v) <= halfH) {
                    list.Add(new int2(dx, dz));
                }
            }
        }

        return list;
    }

    private static void Flatten(List<int2>[] lists, out NativeArray<int2> offsets, out NativeArray<int> starts,
        out NativeArray<int> counts) {
        var total = 0;
        foreach (var list in lists) {
            total += list.Count;
        }

        offsets = new NativeArray<int2>(total, Allocator.Persistent);
        starts = new NativeArray<int>(lists.Length, Allocator.Persistent);
        counts = new NativeArray<int>(lists.Length, Allocator.Persistent);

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
