namespace Tensei.Core
{
    /// <summary>
    /// Area tests of 10-game-rules §9 (integer, long arithmetic). Entities count if their hit radius touches the
    /// shape; the cone's angle test uses the entity centre only.
    /// </summary>
    public static class Geometry
    {
        public static bool InCircle(SimWorld w, int cx, int cy, int r, EntityRef e)
        {
            if (!w.TryPosition(e, out int x, out int y)) return false;
            return CircleTouches(cx, cy, r, x, y, w.HitRadiusOf(e));
        }

        public static bool InLine(SimWorld w, int cx, int cy, int dirDeg, int len, int width, EntityRef e)
        {
            if (!w.TryPosition(e, out int x, out int y)) return false;
            return LineTouches(cx, cy, dirDeg, len, width, x, y, w.HitRadiusOf(e));
        }

        public static bool InCone(SimWorld w, int cx, int cy, int dirDeg, int r, int angleDeg, EntityRef e)
        {
            if (!w.TryPosition(e, out int x, out int y)) return false;
            return ConeTouches(cx, cy, dirDeg, r, angleDeg, x, y, w.HitRadiusOf(e));
        }

        /// <summary>|E−C|² ≤ (r+hr)².</summary>
        public static bool CircleTouches(int cx, int cy, int r, int ex, int ey, int hr)
        {
            long rr = (long)r + hr;
            return IntMath.Dist2(cx, cy, ex, ey) <= rr * rr;
        }

        /// <summary>Rectangle from C along direction d: −hr ≤ along ≤ len+hr and across ≤ w/2 + hr.</summary>
        public static bool LineTouches(int cx, int cy, int dirDeg, int len, int width, int ex, int ey, int hr)
        {
            Trig.Direction(dirDeg, out int dx, out int dy);
            long vx = (long)ex - cx, vy = (long)ey - cy;
            long along = (vx * dx + vy * dy) / Trig.One;
            long cross = vx * dy - vy * dx;
            if (cross < 0) cross = -cross;
            long across = cross / Trig.One;
            return along >= -hr && along <= (long)len + hr && across <= (long)width / 2 + hr;
        }

        /// <summary>|E−C| ≤ r+hr and dot(E−C, d) ≥ Isqrt(|E−C|²) × Cos65536[angle/2].</summary>
        public static bool ConeTouches(int cx, int cy, int dirDeg, int r, int angleDeg, int ex, int ey, int hr)
        {
            long d2 = IntMath.Dist2(cx, cy, ex, ey);
            long rr = (long)r + hr;
            if (d2 > rr * rr) return false;
            Trig.Direction(dirDeg, out int dx, out int dy);
            long vx = (long)ex - cx, vy = (long)ey - cy;
            long dot = vx * dx + vy * dy;
            return dot >= IntMath.Isqrt(d2) * Trig.Cos65536(angleDeg / 2);
        }
    }
}
