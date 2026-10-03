using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Verse;

namespace Axle;

/// <summary>
/// Per-vehicle-type navigation data: a baked "blocked" grid for each orientation bucket.
/// Collision is evaluated on cell centers, so a body cell counts as occupied when its
/// center falls inside the oriented hull. Built once per map/type and reused by every
/// vehicle of that type.
/// </summary>
public sealed class VehicleNavigationGrid : IDisposable
{
    public readonly ThingDef def;
    public readonly int buckets;
    public readonly NativeArray<int2> offsets;
    public readonly NativeArray<int> bucketStart;
    public readonly NativeArray<int> bucketCount;

    public NativeArray<byte> blocked;

    private bool built;

    public VehicleNavigationGrid(ThingDef def, int buckets)
    {
        this.def = def;
        this.buckets = buckets;
        ComputeOffsets(def.size, buckets, out offsets, out bucketStart, out bucketCount);
    }

    public void Build(Map map)
    {
        if (built)
        {
            return;
        }

        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;
        int cells = sizeX * sizeZ;
        blocked = new NativeArray<byte>(cells * buckets, Allocator.Persistent);

        var job = new BuildBlockedGridJob
        {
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

        int blockedCount = 0;
        for (int i = 0; i < blocked.Length; i++)
        {
            if (blocked[i] != 0)
            {
                blockedCount++;
            }
        }
        Log.Message($"[Axle] Nav grid {def.defName} size={def.size} buckets={buckets} blocked={blockedCount}/{blocked.Length}");
    }

    public void Rebuild(Map map)
    {
        if (blocked.IsCreated)
        {
            blocked.Dispose();
        }
        built = false;
        Build(map);
    }

    public void Dispose()
    {
        if (blocked.IsCreated)
        {
            blocked.Dispose();
        }
        offsets.Dispose();
        bucketStart.Dispose();
        bucketCount.Dispose();
    }

    private static void ComputeOffsets(IntVec2 size, int buckets, out NativeArray<int2> offsets, out NativeArray<int> starts, out NativeArray<int> counts)
    {
        float halfW = size.x / 2f;
        float halfH = size.z / 2f;
        int r = Mathf.CeilToInt(Mathf.Sqrt(halfW * halfW + halfH * halfH)) + 1;

        var lists = new List<int2>[buckets];
        for (int b = 0; b < buckets; b++)
        {
            var list = new List<int2>();
            float angle = b * (360f / buckets) * Mathf.Deg2Rad;
            float c = Mathf.Cos(angle);
            float s = Mathf.Sin(angle);
            for (int dx = -r; dx <= r; dx++)
            {
                for (int dz = -r; dz <= r; dz++)
                {
                    // Local (right, forward) coordinates of this cell offset relative to the body.
                    float u = dx * c - dz * s;
                    float v = dx * s + dz * c;
                    if (Mathf.Abs(u) <= halfW && Mathf.Abs(v) <= halfH)
                    {
                        list.Add(new int2(dx, dz));
                    }
                }
            }
            lists[b] = list;
        }

        int total = 0;
        for (int b = 0; b < buckets; b++)
        {
            total += lists[b].Count;
        }

        offsets = new NativeArray<int2>(total, Allocator.Persistent);
        starts = new NativeArray<int>(buckets, Allocator.Persistent);
        counts = new NativeArray<int>(buckets, Allocator.Persistent);

        int idx = 0;
        for (int b = 0; b < buckets; b++)
        {
            starts[b] = idx;
            counts[b] = lists[b].Count;
            for (int i = 0; i < lists[b].Count; i++)
            {
                offsets[idx++] = lists[b][i];
            }
        }
    }
}
