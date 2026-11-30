using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Tensei.Cabinet.Board
{
    /// <summary>
    /// Immediate-mode 2D painter: every frame the caller issues shapes between Begin() and End(); they are packed
    /// into one dynamic mesh (vertex colours, painter's order). All buffers are reused, so steady-state painting
    /// allocates nothing (24-hour operation). Coordinates are board world units (1 unit = 1 cell = 120 px,
    /// y up, board spans x 0..18, y 0..-18). Edges get a ~1 px alpha feather for anti-aliasing without MSAA.
    /// </summary>
    public sealed class Painter
    {
        public const float Px = 1f / 120f;            // one board pixel in world units
        const float Feather = 1.25f * Px;

        readonly List<Vector3> _v = new List<Vector3>(65536);
        readonly List<Color32> _c = new List<Color32>(65536);
        readonly List<int> _i = new List<int>(131072);
        readonly Mesh _mesh;
        public Mesh Mesh => _mesh;
        public int VertexCount => _v.Count;

        static readonly float[] Cos = new float[257];
        static readonly float[] Sin = new float[257];
        const int TableN = 256;

        static Painter()
        {
            for (int k = 0; k <= TableN; k++)
            {
                float a = k * Mathf.PI * 2f / TableN;
                Cos[k] = Mathf.Cos(a);
                Sin[k] = Mathf.Sin(a);
            }
        }

        public Painter(string name)
        {
            _mesh = new Mesh { name = name, indexFormat = IndexFormat.UInt32 };
            _mesh.MarkDynamic();
        }

        public void Begin()
        {
            _v.Clear(); _c.Clear(); _i.Clear();
        }

        public void End()
        {
            _mesh.Clear(false);
            _mesh.SetVertices(_v);
            _mesh.SetColors(_c);
            _mesh.SetIndices(_i, MeshTopology.Triangles, 0, false);
            _mesh.bounds = new Bounds(new Vector3(9f, -9f, 0f), new Vector3(40f, 40f, 10f));
        }

        int V(float x, float y, Color32 c)
        {
            _v.Add(new Vector3(x, y, 0f));
            _c.Add(c);
            return _v.Count - 1;
        }

        void Tri(int a, int b, int c) { _i.Add(a); _i.Add(b); _i.Add(c); }

        static Color32 Clear(Color32 c) => new Color32(c.r, c.g, c.b, 0);

        static int Segs(float r)
        {
            // segment count from on-screen radius (r in world units): ~6 px per segment, clamped
            int n = Mathf.Clamp(Mathf.CeilToInt(r * 120f * Mathf.PI * 2f / 6f), 12, 256);
            // snap to a divisor-friendly count of the trig table
            if (n > 128) return 256;
            if (n > 64) return 128;
            if (n > 32) return 64;
            if (n > 16) return 32;
            return 16;
        }

        /// <summary>Filled disc with feathered edge.</summary>
        public void Disc(Vector2 p, float r, Color32 col)
        {
            if (col.a == 0 || r <= 0f) return;
            int n = Segs(r), step = TableN / n;
            int centre = V(p.x, p.y, col);
            float ri = Mathf.Max(0f, r - Feather * 0.5f), ro = r + Feather * 0.5f;
            Color32 edge = Clear(col);
            int first = _v.Count;
            for (int k = 0; k < n; k++)
            {
                int t = k * step;
                V(p.x + Cos[t] * ri, p.y + Sin[t] * ri, col);
                V(p.x + Cos[t] * ro, p.y + Sin[t] * ro, edge);
            }
            for (int k = 0; k < n; k++)
            {
                int a = first + k * 2, b = first + ((k + 1) % n) * 2;
                Tri(centre, a, b);
                Tri(a, a + 1, b + 1);
                Tri(a, b + 1, b);
            }
        }

        /// <summary>Radial gradient disc: centre colour fading to transparent at r (glows, shadows).</summary>
        public void Glow(Vector2 p, float r, Color32 col)
        {
            if (col.a == 0 || r <= 0f) return;
            int n = Segs(r), step = TableN / n;
            int centre = V(p.x, p.y, col);
            Color32 edge = Clear(col);
            int first = _v.Count;
            for (int k = 0; k < n; k++)
            {
                int t = k * step;
                V(p.x + Cos[t] * r, p.y + Sin[t] * r, edge);
            }
            for (int k = 0; k < n; k++) Tri(centre, first + k, first + (k + 1) % n);
        }

        /// <summary>Annulus segment from angle a0 to a1 (radians, CCW in world = CW on screen is NOT applied;
        /// callers use <see cref="ScreenAngle"/>). Full ring when |a1-a0| >= 2π.</summary>
        public void Arc(Vector2 p, float rMid, float width, float a0, float a1, Color32 col)
        {
            if (col.a == 0 || width <= 0f) return;
            float span = a1 - a0;
            if (Mathf.Abs(span) < 1e-4f) return;
            bool full = Mathf.Abs(span) >= Mathf.PI * 2f - 1e-4f;
            int n = Mathf.Max(2, Mathf.CeilToInt(Segs(rMid + width) * Mathf.Abs(span) / (Mathf.PI * 2f)));
            float h = width * 0.5f;
            float r0 = rMid - h - Feather * 0.5f, r1 = rMid - h + Feather * 0.5f;
            float r2 = rMid + h - Feather * 0.5f, r3 = rMid + h + Feather * 0.5f;
            if (r1 > r2) { r1 = r2 = rMid; }
            Color32 edge = Clear(col);
            int first = _v.Count;
            int count = full ? n : n + 1;
            for (int k = 0; k < count; k++)
            {
                float a = a0 + span * k / n;
                float c = Mathf.Cos(a), s = Mathf.Sin(a);
                V(p.x + c * Mathf.Max(0f, r0), p.y + s * Mathf.Max(0f, r0), edge);
                V(p.x + c * Mathf.Max(0f, r1), p.y + s * Mathf.Max(0f, r1), col);
                V(p.x + c * r2, p.y + s * r2, col);
                V(p.x + c * r3, p.y + s * r3, edge);
            }
            for (int k = 0; k < n; k++)
            {
                int a = first + k * 4;
                int b = first + ((k + 1) % count) * 4;
                if (full && k == n - 1) b = first;
                for (int j = 0; j < 3; j++)
                {
                    Tri(a + j, a + j + 1, b + j + 1);
                    Tri(a + j, b + j + 1, b + j);
                }
            }
        }

        public void Ring(Vector2 p, float rMid, float width, Color32 col) => Arc(p, rMid, width, 0f, Mathf.PI * 2f, col);

        /// <summary>Dashed ring: <paramref name="dashes"/> dashes, each covering <paramref name="duty"/> of its period,
        /// rotated by <paramref name="phase"/> radians (for marching-ants animation).</summary>
        public void DashedRing(Vector2 p, float rMid, float width, int dashes, float duty, float phase, Color32 col)
        {
            float period = Mathf.PI * 2f / dashes;
            for (int k = 0; k < dashes; k++)
            {
                float a0 = phase + k * period;
                Arc(p, rMid, width, a0, a0 + period * duty, col);
            }
        }

        /// <summary>Screen-clockwise angle from 12 o'clock (as players read a gauge) → world radians.</summary>
        public static float ScreenAngle(float clockwiseFromTop) => Mathf.PI * 0.5f - clockwiseFromTop;

        /// <summary>Gauge arc that fills clockwise from 12 o'clock; fraction 0..1.</summary>
        public void Gauge(Vector2 p, float rMid, float width, float fraction, Color32 col)
        {
            fraction = Mathf.Clamp01(fraction);
            if (fraction <= 0f) return;
            Arc(p, rMid, width, ScreenAngle(fraction * Mathf.PI * 2f), ScreenAngle(0f), col);
        }

        /// <summary>Thick line segment with feathered sides and square ends.</summary>
        public void Line(Vector2 a, Vector2 b, float width, Color32 col) => Line(a, b, width, col, col);

        public void Line(Vector2 a, Vector2 b, float width, Color32 ca, Color32 cb)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 1e-6f || (ca.a == 0 && cb.a == 0)) return;
            Vector2 n = new Vector2(-d.y, d.x) / len;
            float h = width * 0.5f;
            Vector2 n0 = n * (h + Feather * 0.5f), n1 = n * Mathf.Max(0f, h - Feather * 0.5f);
            int s = _v.Count;
            V(a.x + n0.x, a.y + n0.y, Clear(ca)); V(a.x + n1.x, a.y + n1.y, ca);
            V(a.x - n1.x, a.y - n1.y, ca); V(a.x - n0.x, a.y - n0.y, Clear(ca));
            V(b.x + n0.x, b.y + n0.y, Clear(cb)); V(b.x + n1.x, b.y + n1.y, cb);
            V(b.x - n1.x, b.y - n1.y, cb); V(b.x - n0.x, b.y - n0.y, Clear(cb));
            for (int j = 0; j < 3; j++)
            {
                Tri(s + j, s + j + 1, s + 4 + j + 1);
                Tri(s + j, s + 4 + j + 1, s + 4 + j);
            }
        }

        /// <summary>Axis-aligned filled rectangle (x0,y0 top-left in world; y grows upward so y1 &lt; y0).</summary>
        public void Rect(float x0, float yTop, float w, float h, Color32 col)
        {
            int s = _v.Count;
            V(x0, yTop, col); V(x0 + w, yTop, col); V(x0 + w, yTop - h, col); V(x0, yTop - h, col);
            Tri(s, s + 1, s + 2); Tri(s, s + 2, s + 3);
        }

        /// <summary>Filled convex polygon (fan), no feather (used for small glyphs and chevrons).</summary>
        public void Convex(Vector2 centre, Vector2[] pts, int count, Color32 col)
        {
            int c = V(centre.x, centre.y, col);
            int s = _v.Count;
            for (int k = 0; k < count; k++) V(pts[k].x, pts[k].y, col);
            for (int k = 0; k < count; k++) Tri(c, s + k, s + (k + 1) % count);
        }

        /// <summary>Regular polygon / star glyph (points = vertices; inner ratio &lt; 1 makes a star).</summary>
        public void Star(Vector2 p, float r, int points, float innerRatio, float rotation, Color32 col)
        {
            int n = points * 2;
            int c = V(p.x, p.y, col);
            int s = _v.Count;
            for (int k = 0; k < n; k++)
            {
                float rr = (k & 1) == 0 ? r : r * innerRatio;
                float a = rotation + Mathf.PI * 0.5f + k * Mathf.PI / points;
                V(p.x + Mathf.Cos(a) * rr, p.y + Mathf.Sin(a) * rr, col);
            }
            for (int k = 0; k < n; k++) Tri(c, s + k, s + (k + 1) % n);
        }

        public void Polygon(Vector2 p, float r, int sides, float rotation, Color32 col) => Star(p, r, sides, Mathf.Cos(Mathf.PI / sides), rotation, col);

        /// <summary>Chevron pointing along unit vector dir.</summary>
        public void Chevron(Vector2 p, Vector2 dir, float size, float thickness, Color32 col)
        {
            Vector2 n = new Vector2(-dir.y, dir.x);
            Vector2 tip = p + dir * (size * 0.5f);
            Vector2 l = p - dir * (size * 0.5f) + n * (size * 0.55f);
            Vector2 r = p - dir * (size * 0.5f) - n * (size * 0.55f);
            Line(l, tip, thickness, col);
            Line(r, tip, thickness, col);
            Disc(tip, thickness * 0.5f, col);
        }

        /// <summary>Filled sector (cone) from angle a0 to a1 (world radians) with radius r.</summary>
        public void Sector(Vector2 p, float r, float a0, float a1, Color32 col)
        {
            float span = a1 - a0;
            int n = Mathf.Max(2, Mathf.CeilToInt(Segs(r) * Mathf.Abs(span) / (Mathf.PI * 2f)));
            int c = V(p.x, p.y, col);
            int s = _v.Count;
            for (int k = 0; k <= n; k++)
            {
                float a = a0 + span * k / n;
                V(p.x + Mathf.Cos(a) * r, p.y + Mathf.Sin(a) * r, col);
            }
            for (int k = 0; k < n; k++) Tri(c, s + k, s + k + 1);
        }

        /// <summary>Oriented rectangle from a along dir with given length and width (line skills).</summary>
        public void OrientedRect(Vector2 a, Vector2 dir, float len, float width, Color32 col)
        {
            Vector2 n = new Vector2(-dir.y, dir.x) * (width * 0.5f);
            Vector2 b = a + dir * len;
            int s = _v.Count;
            V(a.x + n.x, a.y + n.y, col); V(b.x + n.x, b.y + n.y, col);
            V(b.x - n.x, b.y - n.y, col); V(a.x - n.x, a.y - n.y, col);
            Tri(s, s + 1, s + 2); Tri(s, s + 2, s + 3);
        }
    }
}
