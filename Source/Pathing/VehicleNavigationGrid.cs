using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Verse;

namespace Axle.Pathing;

/// <summary>
/// Per-vehicle-type navigation data: a baked "blocked" grid for each orientation bucket.
/// Collision is evaluated on cell centers, so a body cell counts as occupied when its
/// center falls inside the oriented hull. Built once per map/type and reused by every
/// vehicle of that type.
/// </summary>
public sealed class VehicleNavigationGrid : IDisposable {
    private readonly ThingDef def;
    private NativeArray<int2> offsets;
    private NativeArray<int> bucketStart;
    private NativeArray<int> bucketCount;
    private bool built;

    public readonly int buckets;
    public NativeArray<byte> blocked;

    public VehicleNavigationGrid(ThingDef def, int buckets) {
        this.def = def;
        this.buckets = buckets;
        ComputeOffsets(def.size, buckets, out offsets, out bucketStart, out bucketCount);
    }

    public void Build(Map map) {
        if (built) return;

        var sizeX = map.Size.x;
        var sizeZ = map.Size.z;
        var cells = sizeX * sizeZ;
        blocked = new NativeArray<byte>(cells * buckets, Allocator.Persistent);

        var job = new BuildBlockedGridJob {
            pathGrid = map.pathing.Normal.pathGrid.Grid_Unsafe,
            fenceGrid = map.pathing.FenceBlocked.pathGrid.Grid_Unsafe,
            offsets = offsets,
            bucketStart = bucketStart,
            bucketCount = bucketCount,
            sizeX = sizeX,
            sizeZ = sizeZ,
            buckets = buckets,
            blocked = blocked,
        };
        job.Schedule(cells * buckets, 256).Complete();
        built = true;

        var blockedCount = 0;
        foreach (var t in blocked) {
            if (t != 0) {
                blockedCount += 1;
            }
        }

        Log.Message(
            $"[Axle] Nav grid {def.defName} size={def.size} buckets={buckets} blocked={blockedCount}/{blocked.Length}");
    }

    public void Rebuild(Map map) {
        if (blocked.IsCreated) {
            blocked.Dispose();
        }

        built = false;
        Build(map);
    }

    public void Dispose() {
        if (blocked.IsCreated) {
            blocked.Dispose();
        }

        offsets.Dispose();
        bucketStart.Dispose();
        bucketCount.Dispose();
    }

    private static void ComputeOffsets(IntVec2 size, int buckets, out NativeArray<int2> offsets,
        out NativeArray<int> starts, out NativeArray<int> counts) {
        var halfW = size.x / 2f;
        var halfH = size.z / 2f;
        var r = Mathf.CeilToInt(Mathf.Sqrt(halfW * halfW + halfH * halfH)) + 1;

        var lists = new List<int2>[buckets];
        for (var b = 0; b < buckets; b++) {
            var list = new List<int2>();
            var angle = b * (360f / buckets) * Mathf.Deg2Rad;
            var c = Mathf.Cos(angle);
            var s = Mathf.Sin(angle);
            for (var dx = -r; dx <= r; dx++) {
                for (var dz = -r; dz <= r; dz++) {
                    // Local (right, forward) coordinates of this cell offset relative to the body.
                    var u = dx * c - dz * s;
                    var v = dx * s + dz * c;
                    if (Mathf.Abs(u) <= halfW && Mathf.Abs(v) <= halfH) {
                        list.Add(new int2(dx, dz));
                    }
                }
            }

            lists[b] = list;
        }

        var total = 0;
        for (var b = 0; b < buckets; b++) {
            total += lists[b].Count;
        }

        offsets = new NativeArray<int2>(total, Allocator.Persistent);
        starts = new NativeArray<int>(buckets, Allocator.Persistent);
        counts = new NativeArray<int>(buckets, Allocator.Persistent);

        var idx = 0;
        for (var b = 0; b < buckets; b++) {
            starts[b] = idx;
            counts[b] = lists[b].Count;
            for (var i = 0; i < lists[b].Count; i++) {
                offsets[idx++] = lists[b][i];
            }
        }
    }
}