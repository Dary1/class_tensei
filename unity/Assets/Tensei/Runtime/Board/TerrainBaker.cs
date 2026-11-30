using Tensei.Cabinet.Sim;
using UnityEngine;

namespace Tensei.Cabinet.Board
{
    /// <summary>Colour palette of a stage theme (30-content-format §4 <c>theme</c>).</summary>
    public sealed class ThemePalette
    {
        public Color32 GrassA, GrassB, Blocked, BlockedDeco, Road, RoadEdge, KeepOut, Frame, Accent;
        public string Name;

        public static ThemePalette For(string theme)
        {
            switch (theme)
            {
                case "plains": return Make("plains", "8fae5a", "a5bf66", "6f7f55", "8a8f6c", "d8c08e", "a88d5e", "26301e", "e9d9a4", "ffd56a");
                case "snow": return Make("snow", "d9e4ec", "eaf1f6", "8fa3b5", "b9c9d6", "a9b4c4", "7d8a9c", "1f2a36", "f2f7ff", "9fd8ff");
                case "desert": return Make("desert", "d7b77a", "e2c58c", "a5784a", "c79a62", "b98d5c", "8d6a42", "33251a", "f6e2b4", "ffb35c");
                case "castle": return Make("castle", "7d7f86", "8a8c93", "4a4c55", "5d5f68", "b0a58c", "7f7562", "1c1d22", "d9d2bf", "e8c56a");
                case "void": return Make("void", "3a2f57", "45386a", "1e1830", "2b2244", "7a6aa8", "54487a", "0d0a16", "b9a8ff", "d38bff");
                default: return Make("forest", "5f8f3e", "6d9c47", "2f5a2a", "3e6e33", "c9a46b", "9a7a4c", "18241a", "e3d5a2", "ffd56a");
            }
        }

        static ThemePalette Make(string n, string ga, string gb, string bl, string bd, string rd, string re, string ko, string fr, string ac)
            => new ThemePalette
            {
                Name = n, GrassA = Hex(ga), GrassB = Hex(gb), Blocked = Hex(bl), BlockedDeco = Hex(bd), Road = Hex(rd),
                RoadEdge = Hex(re), KeepOut = Hex(ko), Frame = Hex(fr), Accent = Hex(ac),
            };

        public static Color32 Hex(string h)
        {
            int v = System.Convert.ToInt32(h, 16);
            return new Color32((byte)(v >> 16), (byte)(v >> 8), (byte)v, 255);
        }
    }

    /// <summary>
    /// Bakes the static board image (terrain, roads, keep-out ring) of one stage into a reusable 2160×2160 texture,
    /// 1 texel = 1 board pixel. Deterministic (integer hash noise), so screenshots are comparable across runs.
    /// Dynamic parts (lane chevrons, portal, temple, units, enemies) are painted per frame by <see cref="BoardView"/>.
    /// </summary>
    public sealed class TerrainBaker
    {
        public const int N = Geo.BoardPx;
        readonly Color32[] _px = new Color32[N * N];
        readonly float[] _road = new float[N * N];
        public Texture2D Texture { get; }

        public TerrainBaker()
        {
            Texture = new Texture2D(N, N, TextureFormat.RGBA32, false, false)
            {
                name = "BoardTerrain", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, anisoLevel = 0,
            };
        }

        static uint Hash(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263 + seed * 2147483647);
                h = (h ^ (h >> 13)) * 1274126177u;
                return h ^ (h >> 16);
            }
        }

        static float H01(int x, int y, int seed) => (Hash(x, y, seed) & 0xffff) / 65535f;

        // smooth value noise on a lattice of `cell` px
        static float Noise(int x, int y, int cell, int seed)
        {
            int gx = x / cell, gy = y / cell;
            float fx = (x % cell) / (float)cell, fy = (y % cell) / (float)cell;
            fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
            float a = H01(gx, gy, seed), b = H01(gx + 1, gy, seed), c = H01(gx, gy + 1, seed), d = H01(gx + 1, gy + 1, seed);
            return Mathf.Lerp(Mathf.Lerp(a, b, fx), Mathf.Lerp(c, d, fx), fy);
        }

        static Color32 Lerp(Color32 a, Color32 b, float t) => Color32.Lerp(a, b, Mathf.Clamp01(t));
        static Color32 Mul(Color32 a, float k) => new Color32((byte)Mathf.Clamp(a.r * k, 0, 255), (byte)Mathf.Clamp(a.g * k, 0, 255), (byte)Mathf.Clamp(a.b * k, 0, 255), 255);

        public void Bake(MapInfo map, ThemePalette pal)
        {
            int seed = 7;
            foreach (char ch in map.Id) seed = seed * 31 + ch;

            // 1. distance to the road centre lines (union of all lanes), rasterised per segment
            for (int k = 0; k < _road.Length; k++) _road[k] = 1e9f;
            foreach (var lane in map.Lanes)
                for (int s = 0; s + 1 < lane.Count; s++)
                    RasterSegment(lane.Cols[s] * 120 + 60, lane.Rows[s] * 120 + 60, lane.Cols[s + 1] * 120 + 60, lane.Rows[s + 1] * 120 + 60);
            if (map.FindEntrance(out int ec, out int er)) RasterSegment(ec * 120 + 60, er * 120 + 60, ec * 120 + 60, er * 120 + 60);

            // 2. per-pixel colour
            for (int y = 0; y < N; y++)
            {
                int row = y / 120;
                for (int x = 0; x < N; x++)
                {
                    int col = x / 120;
                    char c = map.Cell(col, row);
                    float n1 = Noise(x, y, 90, seed), n2 = Noise(x, y, 23, seed + 1), grain = H01(x, y, seed + 2);
                    Color32 o;
                    if (c == '#')
                    {
                        // obstacle: darker ground with clustered blobs (trees / rocks), 3 per cell
                        o = Lerp(pal.Blocked, pal.BlockedDeco, n2 * 0.6f);
                        for (int b = 0; b < 3; b++)
                        {
                            float bx = col * 120 + 20 + H01(col, row, seed + 10 + b) * 80, by = row * 120 + 20 + H01(col, row, seed + 20 + b) * 80;
                            float br = 22 + H01(col, row, seed + 30 + b) * 16;
                            float dx = x - bx, dy = y - by, d = Mathf.Sqrt(dx * dx + dy * dy);
                            if (d < br)
                            {
                                float shade = 1.05f - 0.35f * (d / br) + (dx + dy < 0 ? 0.12f : -0.05f);
                                o = Mul(pal.BlockedDeco, shade);
                            }
                            else if (d < br + 5 && dx + dy > 0) o = Mul(o, 0.8f); // contact shadow
                        }
                    }
                    else
                    {
                        float t = n1 * 0.75f + n2 * 0.25f;
                        o = Lerp(pal.GrassA, pal.GrassB, t);
                        o = Mul(o, 0.96f + grain * 0.08f);
                        // subtle cell grid on buildable cells so students can count cells
                        if (c == '.')
                        {
                            int lx = x % 120, ly = y % 120;
                            if (lx == 0 || ly == 0 || lx == 119 || ly == 119) o = Mul(o, 0.86f);
                            // tiny flowers / pebbles
                            if (H01(x / 6, y / 6, seed + 5) > 0.992f) o = Lerp(o, pal.Frame, 0.55f);
                        }
                    }
                    // roads (lanes) drawn on top of everything except the temple block
                    float rd = _road[y * N + x];
                    if (rd <= 56f)
                    {
                        float roadNoise = 0.94f + n2 * 0.1f + grain * 0.04f;
                        if (rd <= 46f) o = Mul(pal.Road, roadNoise);
                        else if (rd <= 50f) o = Mul(Lerp(pal.Road, pal.RoadEdge, (rd - 46f) / 4f), roadNoise);
                        else o = Lerp(Mul(pal.RoadEdge, 0.9f), o, (rd - 50f) / 6f);
                        // wheel ruts
                        if (rd > 16f && rd < 22f) o = Mul(o, 0.93f);
                    }
                    // keep-out ring: darkened, desaturated
                    if (c == '~' || (c != '.' && c != '#' && IsRing(col, row)))
                    {
                        o = Lerp(Mul(o, 0.42f), pal.KeepOut, 0.45f);
                    }
                    _px[(N - 1 - y) * N + x] = o; // texture rows are bottom-up
                }
            }

            // 3. frame line around the playable (non keep-out) area: 6 px, theme frame colour
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    int col = x / 120, row = y / 120;
                    if (!IsRing(col, row) && map.Cell(col, row) != '~') continue;
                    // distance to the nearest inner cell edge
                    bool near = false;
                    for (int dy = -1; dy <= 1 && !near; dy++)
                        for (int dx = -1; dx <= 1 && !near; dx++)
                        {
                            int nc = (x + dx * 6) / 120, nr = (y + dy * 6) / 120;
                            if (x + dx * 6 < 0 || y + dy * 6 < 0 || x + dx * 6 >= N || y + dy * 6 >= N) continue;
                            if (!IsRing(nc, nr) && map.Cell(nc, nr) != '~') near = true;
                        }
                    if (near && _road[y * N + x] > 50f) _px[(N - 1 - y) * N + x] = Lerp(pal.Frame, _px[(N - 1 - y) * N + x], 0.25f);
                }
            Texture.SetPixels32(_px);
            Texture.Apply(false, false);
        }

        static bool IsRing(int col, int row) => col <= 0 || row <= 0 || col >= 17 || row >= 17;

        void RasterSegment(int x0, int y0, int x1, int y1)
        {
            const int R = 58;
            int minx = Mathf.Max(0, Mathf.Min(x0, x1) - R), maxx = Mathf.Min(N - 1, Mathf.Max(x0, x1) + R);
            int miny = Mathf.Max(0, Mathf.Min(y0, y1) - R), maxy = Mathf.Min(N - 1, Mathf.Max(y0, y1) + R);
            float dx = x1 - x0, dy = y1 - y0, l2 = dx * dx + dy * dy;
            for (int y = miny; y <= maxy; y++)
                for (int x = minx; x <= maxx; x++)
                {
                    float px = x + 0.5f - x0, py = y + 0.5f - y0;
                    float t = l2 > 0 ? Mathf.Clamp01((px * dx + py * dy) / l2) : 0f;
                    float ex = px - t * dx, ey = py - t * dy;
                    float d = Mathf.Sqrt(ex * ex + ey * ey);
                    int i = y * N + x;
                    if (d < _road[i]) _road[i] = d;
                }
        }
    }
}
