using System.Runtime.CompilerServices;
using UnityEngine;
using Verse;

namespace Axle.Pathing;

/// <summary>Oriented-rectangle overlap (2D separating-axis test) for vehicle bodies.</summary>
public static class BodyOverlap {
    public static bool Overlap(Vector2 pa, float ha, IntVec2 sa, Vector2 pb, float hb, IntVec2 sb) {
        var fa = Axis(ha);
        var ra = new Vector2(fa.y, -fa.x);
        var fb = Axis(hb);
        var rb = new Vector2(fb.y, -fb.x);

        return !Separated(pa, fa, ra, sa, pb, fb, rb, sb, fa) &&
               !Separated(pa, fa, ra, sa, pb, fb, rb, sb, ra) &&
               !Separated(pa, fa, ra, sa, pb, fb, rb, sb, fb) &&
               !Separated(pa, fa, ra, sa, pb, fb, rb, sb, rb);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 Axis(float headingDeg) {
        var (s, c) = MathF.SinCos(float.DegreesToRadians(headingDeg));
        return new Vector2(s, c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Separated(Vector2 pa, Vector2 fa, Vector2 ra, IntVec2 sa, Vector2 pb, Vector2 fb, Vector2 rb,
        IntVec2 sb, Vector2 axis) {
        var ha = MathF.Abs(Vector2.Dot(fa, axis)) * sa.z / 2f + MathF.Abs(Vector2.Dot(ra, axis)) * sa.x / 2f;
        var hb = MathF.Abs(Vector2.Dot(fb, axis)) * sb.z / 2f + MathF.Abs(Vector2.Dot(rb, axis)) * sb.x / 2f;
        return MathF.Abs(Vector2.Dot(pb - pa, axis)) > ha + hb;
    }
}