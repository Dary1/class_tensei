using System.Collections.Generic;
using Tensei.Cabinet.Sim;
using UnityEngine;

namespace Tensei.Cabinet.Board
{
    /// <summary>
    /// The 2160×2160 board (50-unit-client §3.1): baked terrain + per-frame painted overlay.
    /// Occlusion rule (spec 4.2): pieces hide ~105 px squares, so everything about a unit is drawn as rings at
    /// r ≥ 88 px around it; no text and no numbers on the board.
    /// </summary>
    public sealed class BoardView : MonoBehaviour
    {
        const float P = Painter.Px;
        public Material Material { get; private set; }
        Material _terrainMat;
        TerrainBaker _baker;
        Painter _painter;
        MeshRenderer _terrainRenderer;
        public MapInfo Map { get; private set; }
        public ThemePalette Palette { get; private set; } = ThemePalette.For("forest");
        public bool HasMap => Map != null;

        // display state set by the app
        public bool ShowRanges;           // Idle/Preview: dashed range rings + skill preview shapes
        public bool Dim;                  // Offline / Vote
        public bool PreviewMisplacedPulse;
        public IReadOnlyList<UnitInfo> UnitInfos = new List<UnitInfo>();
        public BoardFrame Prev, Cur;
        public float Alpha = 1f;          // interpolation factor between Prev and Cur
        public bool HasFrame;
        public int BossSpawnId = -1;

        // visual effects
        enum FxKind { Projectile, Shape, Burst, Sparks, TempleHit, Ripple, EnemyShot }
        struct Fx
        {
            public FxKind Kind; public float T0, Dur; public Vector2 A, B; public Color32 Col; public float R, Len, W, Dir, Angle;
            public ShapeKind Shape; public int TargetEnemy; public int Seed;
        }
        readonly Fx[] _fx = new Fx[1024];
        int _fxHead, _fxCount;
        readonly Vector2[] _tmp = new Vector2[16];

        public static Color32 UnitColour(int slot)
        {
            float h = (slot * 0.618034f + 0.08f) % 1f;
            Color c = Color.HSVToRGB(h, 0.62f, 1f);
            return c;
        }

        public void Init(Material shared)
        {
            Material = shared;
            _baker = new TerrainBaker();
            _painter = new Painter("BoardOverlay");
            _terrainMat = new Material(shared) { name = "BoardTerrain", mainTexture = _baker.Texture, renderQueue = 2999 };

            var terrain = new GameObject("Terrain");
            terrain.transform.SetParent(transform, false);
            var tm = new Mesh { name = "BoardQuad" };
            tm.SetVertices(new List<Vector3> { new Vector3(0, -18, 0), new Vector3(18, -18, 0), new Vector3(18, 0, 0), new Vector3(0, 0, 0) });
            tm.SetUVs(0, new List<Vector2> { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) });
            tm.SetColors(new List<Color32> { Color.white, Color.white, Color.white, Color.white });
            tm.SetTriangles(new[] { 0, 2, 1, 0, 3, 2 }, 0);
            terrain.AddComponent<MeshFilter>().sharedMesh = tm;
            _terrainRenderer = terrain.AddComponent<MeshRenderer>();
            _terrainRenderer.sharedMaterial = _terrainMat;

            var overlay = new GameObject("Overlay");
            overlay.transform.SetParent(transform, false);
            overlay.AddComponent<MeshFilter>().sharedMesh = _painter.Mesh;
            var omat = new Material(shared) { name = "BoardOverlay", renderQueue = 3000 };
            omat.mainTexture = Texture2D.whiteTexture;
            overlay.AddComponent<MeshRenderer>().sharedMaterial = omat;
        }

        public void SetMap(MapInfo map)
        {
            Map = map;
            Palette = ThemePalette.For(map.Theme);
            _baker.Bake(map, Palette);
            _terrainRenderer.enabled = true;
        }

        public void ClearFx() { _fxCount = 0; _fxHead = 0; }

        void AddFx(Fx f)
        {
            _fx[(_fxHead + _fxCount) % _fx.Length] = f;
            if (_fxCount < _fx.Length) _fxCount++; else _fxHead = (_fxHead + 1) % _fx.Length;
        }

        static Vector2 W(long x, long y) => new Vector2(x / 1000f, -y / 1000f);

        Vector2 UnitPos(int slot)
        {
            if (Cur == null) return Vector2.zero;
            for (int k = 0; k < Cur.UnitCount; k++) if (Cur.Units[k].Slot == slot) return W(Cur.Units[k].X, Cur.Units[k].Y);
            return Vector2.zero;
        }

        bool EnemyPos(int id, out Vector2 p)
        {
            p = default;
            if (Cur == null) return false;
            int k = Cur.FindEnemy(id);
            if (k < 0) return false;
            p = W(Cur.Enemies[k].X, Cur.Enemies[k].Y);
            return true;
        }

        /// <summary>Turns simulation events into short-lived visual effects.</summary>
        public void OnEvent(in CabinetEvent ev, float now)
        {
            switch (ev.Kind)
            {
                case EvKind.Attack:
                    if (EnemyPos(ev.TargetEnemy, out var tp))
                    {
                        var up = UnitPos(ev.UnitSlot);
                        var dir = (tp - up).normalized;
                        AddFx(new Fx { Kind = FxKind.Projectile, T0 = now, Dur = 0.2f, A = up + dir * (96 * P), B = tp, Col = UnitColour(ev.UnitSlot), TargetEnemy = ev.TargetEnemy });
                    }
                    break;
                case EvKind.EnemyAttack:
                    if (EnemyPos(ev.EnemyId, out var ep))
                    {
                        var up = UnitPos(ev.TargetSlot);
                        AddFx(new Fx { Kind = FxKind.EnemyShot, T0 = now, Dur = 0.18f, A = ep, B = up + (ep - up).normalized * (90 * P), Col = new Color32(255, 90, 70, 255) });
                    }
                    break;
                case EvKind.SkillCast:
                case EvKind.Effect:
                    if (ev.Shape != ShapeKind.None)
                    {
                        AddFx(new Fx
                        {
                            Kind = FxKind.Shape, T0 = now, Dur = 0.6f, A = W(ev.Sx, ev.Sy), R = ev.Sr / 1000f, Len = ev.Slen / 1000f, W = ev.Sw / 1000f,
                            Dir = ev.Sdir, Angle = ev.Sangle, Shape = ev.Shape, Col = ev.UnitSlot >= 0 ? UnitColour(ev.UnitSlot) : new Color32(255, 255, 255, 255),
                        });
                        if (ev.Kind == EvKind.SkillCast && ev.UnitSlot >= 0)
                            AddFx(new Fx { Kind = FxKind.Ripple, T0 = now, Dur = 0.5f, A = UnitPos(ev.UnitSlot), Col = UnitColour(ev.UnitSlot) });
                    }
                    break;
                case EvKind.Heal:
                    {
                        var p = ev.TargetSlot >= 0 ? UnitPos(ev.TargetSlot) : UnitPos(ev.UnitSlot);
                        AddFx(new Fx { Kind = FxKind.Sparks, T0 = now, Dur = 0.9f, A = p, Col = new Color32(110, 255, 140, 255), Seed = ev.Tick });
                    }
                    break;
                case EvKind.Kill:
                    if (EnemyPos(ev.EnemyId, out var kp))
                        AddFx(new Fx { Kind = FxKind.Burst, T0 = now, Dur = ev.Text == "boss" ? 1.4f : 0.45f, A = kp, R = ev.Text == "boss" ? 2.5f : 0.6f, Col = new Color32(255, 230, 150, 255), Seed = ev.EnemyId });
                    break;
                case EvKind.Leak:
                    if (Map != null && Map.FindTemple(out int tc, out int tr))
                        AddFx(new Fx { Kind = FxKind.TempleHit, T0 = now, Dur = 0.8f, A = new Vector2(tc + 1, -(tr + 1)), Col = new Color32(255, 60, 60, 255) });
                    break;
                case EvKind.Down:
                    AddFx(new Fx { Kind = FxKind.Burst, T0 = now, Dur = 0.6f, A = UnitPos(ev.UnitSlot), R = 1f, Col = new Color32(120, 120, 130, 255), Seed = ev.UnitSlot });
                    break;
                case EvKind.Revive:
                    AddFx(new Fx { Kind = FxKind.Ripple, T0 = now, Dur = 0.8f, A = UnitPos(ev.UnitSlot), Col = new Color32(255, 240, 160, 255) });
                    break;
            }
        }

        static Color32 A(Color32 c, float a) => new Color32(c.r, c.g, c.b, (byte)Mathf.Clamp(c.a * a, 0, 255));
        static Color32 HpColour(float f) => f > 0.5f ? Color32.Lerp(new Color32(255, 214, 64, 255), new Color32(80, 230, 110, 255), (f - 0.5f) * 2f)
                                                      : Color32.Lerp(new Color32(240, 60, 50, 255), new Color32(255, 214, 64, 255), f * 2f);

        public void Paint(float now)
        {
            _painter.Begin();
            if (Map != null)
            {
                PaintLanes(now);
                PaintEntrance(now);
                PaintTemple(now);
                if (HasFrame && Cur != null)
                {
                    if (ShowRanges) PaintRanges(now);
                    PaintUnits(now);
                    PaintEnemies(now);
                }
                PaintFx(now);
                if (Dim) _painter.Rect(0, 0, 18, 18, new Color32(6, 8, 14, 150));
            }
            _painter.End();
        }

        void PaintLanes(float now)
        {
            // chevrons 48 px every 4 cells pointing to the temple, flowing slowly
            var col = A(Palette.Frame, 0.55f);
            float flow = (now * 0.5f) % 4f;
            foreach (var lane in Map.Lanes)
            {
                float len = lane.Count - 1;
                for (float s = flow + 1f; s < len - 0.5f; s += 4f)
                {
                    int seg = Mathf.Min(lane.Count - 2, (int)s);
                    float f = s - seg;
                    var a = new Vector2(lane.Cols[seg] + 0.5f, -(lane.Rows[seg] + 0.5f));
                    var b = new Vector2(lane.Cols[seg + 1] + 0.5f, -(lane.Rows[seg + 1] + 0.5f));
                    float fade = Mathf.Clamp01(Mathf.Min(s - flow - 0.5f, len - 0.5f - s) * 1.5f);
                    _painter.Chevron(Vector2.Lerp(a, b, f), (b - a).normalized, 48 * P, 9 * P, A(col, fade));
                }
            }
        }

        void PaintEntrance(float now)
        {
            if (!Map.FindEntrance(out int c, out int r)) return;
            var p = new Vector2(c + 0.5f, -(r + 0.5f));
            float pulse = 0.5f + 0.5f * Mathf.Sin(now * 2.4f);
            _painter.Glow(p, 1.3f + 0.15f * pulse, new Color32(170, 60, 255, (byte)(110 + 60 * pulse)));
            _painter.Disc(p, 0.78f, new Color32(26, 10, 40, 255));
            _painter.Ring(p, 0.84f, 10 * P, new Color32(200, 120, 255, 255));
            for (int k = 0; k < 3; k++)
            {
                float a0 = now * (1.1f + k * 0.4f) + k * 2.1f;
                _painter.Arc(p, 0.3f + k * 0.16f, 7 * P, a0, a0 + 2.2f, new Color32(230, 170, 255, (byte)(200 - k * 40)));
            }
        }

        void PaintTemple(float now)
        {
            if (!Map.FindTemple(out int c, out int r)) return;
            var p = new Vector2(c + 1f, -(r + 1f));
            int hp = Cur != null && HasFrame ? Cur.TempleHp : 1, max = Cur != null && HasFrame ? Mathf.Max(1, Cur.TempleMax) : 1;
            float f = Mathf.Clamp01(hp / (float)max);
            _painter.Glow(p, 1.6f, A(Palette.Accent, 0.35f));
            // stepped platform (240×240)
            _painter.Rect(p.x - 1f, p.y + 1f, 2f, 2f, new Color32(58, 52, 66, 255));
            _painter.Rect(p.x - 0.88f, p.y + 0.88f, 1.76f, 1.76f, new Color32(214, 204, 180, 255));
            _painter.Rect(p.x - 0.7f, p.y + 0.7f, 1.4f, 1.4f, new Color32(238, 230, 208, 255));
            for (int k = 0; k < 4; k++)
            {
                float a = k * Mathf.PI * 0.5f + Mathf.PI * 0.25f;
                _painter.Disc(p + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * 0.78f, 0.13f, new Color32(170, 160, 140, 255));
            }
            _painter.Polygon(p, 0.42f, 4, Mathf.PI * 0.25f, A(Palette.Accent, 1f));
            _painter.Star(p, 0.3f, 4, 0.45f, now * 0.4f, new Color32(255, 255, 240, 255));
            // HP ring r = 170 px
            _painter.Ring(p, 170 * P, 14 * P, new Color32(20, 20, 28, 200));
            _painter.Gauge(p, 170 * P, 12 * P, f, HpColour(f));
        }

        Vector2 Lerp2(long ax, long ay, long bx, long by) => Vector2.Lerp(W(ax, ay), W(bx, by), Alpha);

        void PaintRanges(float now)
        {
            for (int k = 0; k < Cur.UnitCount; k++)
            {
                var u = Cur.Units[k];
                var p = W(u.X, u.Y);
                var col = UnitColour(u.Slot);
                if (u.Range > 0) _painter.DashedRing(p, u.Range / 1000f, 4 * P, Mathf.Max(12, (int)(u.Range / 120f)), 0.55f, now * 0.15f, A(col, 0.8f));
                var info = u.Slot < UnitInfos.Count ? UnitInfos[u.Slot] : null;
                var pv = info?.Preview;
                if (pv == null) continue;
                string shape = (string)pv["shape"];
                var fill = A(col, 0.2f);
                float dirRad = Painter.ScreenAngle(u.Facing * Mathf.Deg2Rad);
                var dir = new Vector2(Mathf.Cos(dirRad), Mathf.Sin(dirRad));
                switch (shape)
                {
                    case "circle":
                    case "self_circle":
                        _painter.Disc(p, (float?)pv["radius"] ?? 1f, fill);
                        break;
                    case "line":
                        _painter.OrientedRect(p, dir, (float?)pv["length"] ?? 3f, (float?)pv["width"] ?? 1f, fill);
                        break;
                    case "cone":
                        float half = ((float?)pv["angle"] ?? 60f) * 0.5f * Mathf.Deg2Rad;
                        _painter.Sector(p, (float?)pv["radius"] ?? 2f, dirRad - half, dirRad + half, fill);
                        break;
                }
            }
        }

        void PaintUnits(float now)
        {
            for (int k = 0; k < Cur.UnitCount; k++)
            {
                var u = Cur.Units[k];
                var p = W(u.X, u.Y);
                var col = UnitColour(u.Slot);
                if (u.Misplaced)
                {
                    float pulse = 0.5f + 0.5f * Mathf.Sin(now * 6f);
                    var sp = W(u.ScanX, u.ScanY);
                    _painter.Disc(sp, 30 * P, new Color32(255, 70, 60, 200));
                    var d = p - sp;
                    if (d.sqrMagnitude > 0.01f)
                    {
                        var dn = d.normalized;
                        _painter.Line(sp, p - dn * (112 * P), 8 * P, new Color32(255, 70, 60, 230));
                        _painter.Chevron(p - dn * (118 * P), dn, 34 * P, 8 * P, new Color32(255, 70, 60, 255));
                    }
                    _painter.Ring(p, 116 * P, (6 + 6 * pulse) * P, new Color32(255, 60, 50, (byte)(140 + 100 * pulse)));
                }
                // footprint glow in the unit colour (mostly under the piece; rim visible)
                _painter.Glow(p, 1.0f, A(col, u.Down ? 0.15f : 0.45f));
                // facing tick (outside the piece, small)
                float fr = Painter.ScreenAngle(u.Facing * Mathf.Deg2Rad);
                var fd = new Vector2(Mathf.Cos(fr), Mathf.Sin(fr));
                if (u.Down)
                {
                    _painter.Ring(p, 88 * P, 12 * P, new Color32(110, 110, 118, 230));
                    // 12 pips draining as the revive timer runs out
                    int left = u.ReviveTicks > 0 ? Mathf.CeilToInt(12f * u.DownTicks / u.ReviveTicks) : 0;
                    for (int q = 0; q < 12; q++)
                    {
                        float a = Painter.ScreenAngle(q * Mathf.PI / 6f);
                        _painter.Disc(p + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * (104 * P), 7 * P, q < left ? new Color32(200, 200, 210, 255) : new Color32(60, 60, 66, 200));
                    }
                    continue;
                }
                float hpf = u.MaxHp > 0 ? Mathf.Clamp01(u.Hp / (float)u.MaxHp) : 0f;
                _painter.Ring(p, 88 * P, 14 * P, new Color32(16, 18, 24, 210));
                _painter.Gauge(p, 88 * P, 12 * P, hpf, HpColour(hpf));
                if (u.Shield > 0) _painter.Ring(p, 80 * P, 4 * P, new Color32(120, 220, 255, 230));
                // cooldown ring r = 104 px, fills as the skill gets ready; flashes gold when ready
                float cdf = u.CdTotal > 0 ? 1f - Mathf.Clamp01(u.Cd / (float)u.CdTotal) : 1f;
                _painter.Ring(p, 104 * P, 9 * P, new Color32(16, 18, 24, 170));
                if (cdf >= 1f)
                {
                    float pulse = 0.65f + 0.35f * Mathf.Sin(now * 5f + u.Slot);
                    _painter.Ring(p, 104 * P, 8 * P, A(new Color32(255, 220, 90, 255), pulse));
                }
                else _painter.Gauge(p, 104 * P, 8 * P, cdf, A(col, 0.95f));
                if (u.SkillStopped) _painter.Polygon(p + new Vector2(1, 1).normalized * (128 * P), 18 * P, 3, 0, new Color32(255, 200, 40, 255));
                _painter.Chevron(p + fd * (124 * P), fd, 22 * P, 6 * P, A(col, 0.9f));
                PaintStatusIcons(p, u.Status, 128 * P, now);
            }
        }

        void PaintStatusIcons(Vector2 p, StatusMask s, float r, float now)
        {
            if (s == StatusMask.None) return;
            // N, E, S, W slots (screen), 32 px icons
            int slot = 0;
            for (int bit = 0; bit < 9 && slot < 4; bit++)
            {
                var m = (StatusMask)(1 << bit);
                if ((s & m) == 0 || m == StatusMask.Shield) continue;
                float a = Painter.ScreenAngle(slot * Mathf.PI * 0.5f + Mathf.PI * 0.25f);
                var q = p + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r;
                StatusGlyph(q, m, 16 * P, now);
                slot++;
            }
        }

        void StatusGlyph(Vector2 q, StatusMask m, float r, float now)
        {
            _painter.Disc(q, r * 1.1f, new Color32(12, 14, 20, 220));
            switch (m)
            {
                case StatusMask.Slow: _painter.Star(q, r * 0.9f, 6, 0.35f, 0, new Color32(130, 200, 255, 255)); break;
                case StatusMask.Stun: _painter.Star(q, r * 0.9f, 5, 0.45f, now * 3f, new Color32(255, 230, 80, 255)); break;
                case StatusMask.Buff: _painter.Polygon(q, r * 0.8f, 3, 0, new Color32(255, 150, 60, 255)); break;
                case StatusMask.Weaken: _painter.Polygon(q, r * 0.8f, 3, Mathf.PI, new Color32(170, 120, 255, 255)); break;
                case StatusMask.Hot: _painter.Star(q, r * 0.85f, 4, 0.3f, 0, new Color32(110, 255, 140, 255)); break;
                case StatusMask.Dot: _painter.Disc(q, r * 0.6f, new Color32(160, 255, 80, 255)); break;
                case StatusMask.Mark: _painter.Ring(q, r * 0.6f, r * 0.25f, new Color32(255, 80, 80, 255)); break;
                case StatusMask.Taunt: _painter.Polygon(q, r * 0.8f, 4, 0, new Color32(255, 90, 60, 255)); break;
            }
        }

        void PaintEnemies(float now)
        {
            bool havePrev = Prev != null && Alpha < 1f;
            for (int k = 0; k < Cur.EnemyCount; k++)
            {
                var e = Cur.Enemies[k];
                Vector2 p = W(e.X, e.Y);
                if (havePrev)
                {
                    int j = Prev.FindEnemy(e.SpawnId);
                    if (j >= 0) p = Lerp2(Prev.Enemies[j].X, Prev.Enemies[j].Y, e.X, e.Y);
                }
                var kind = Cur.Kinds != null && e.Kind < Cur.Kinds.Count ? Cur.Kinds[e.Kind] : null;
                float rad = (kind?.HitRadius ?? 250) * 0.12f * P; // diameter = 2 × hit radius × 0.12 px
                bool boss = kind?.Boss ?? false, fly = kind?.Flying ?? false;
                EnemyGlyph(p, rad, kind?.Id ?? "grunt", boss, fly, now, e.SpawnId);
                if ((e.Status & StatusMask.Slow) != 0)
                {
                    _painter.Ring(p, rad + 6 * P, 6 * P, new Color32(120, 200, 255, 220));
                    _painter.Star(p + new Vector2(rad, rad) * 0.8f, 10 * P, 6, 0.35f, 0, new Color32(200, 240, 255, 255));
                }
                if ((e.Status & StatusMask.Stun) != 0)
                    for (int q = 0; q < 3; q++)
                    {
                        float a = now * 4f + q * 2.09f;
                        _painter.Star(p + new Vector2(Mathf.Cos(a) * rad * 0.9f, rad + 10 * P + Mathf.Sin(a) * 6 * P), 8 * P, 5, 0.45f, 0, new Color32(255, 230, 80, 255));
                    }
                // HP bar 64×8 px, 40 px above centre (bosses: wider)
                float bw = (boss ? 160 : 64) * P, bh = (boss ? 12 : 8) * P;
                float top = p.y + rad + (boss ? 28 : 18) * P;
                float hpf = e.MaxHp > 0 ? Mathf.Clamp01(e.Hp / (float)e.MaxHp) : 0;
                if (hpf < 1f || boss)
                {
                    _painter.Rect(p.x - bw * 0.5f - 2 * P, top + 2 * P, bw + 4 * P, bh + 4 * P, new Color32(10, 10, 14, 220));
                    _painter.Rect(p.x - bw * 0.5f, top, bw * hpf, bh, HpColour(hpf));
                }
            }
        }

        void EnemyGlyph(Vector2 p, float r, string id, bool boss, bool fly, float now, int seed)
        {
            float bob = Mathf.Sin(now * 7f + seed) * 2f * P;
            var q = p + new Vector2(0, bob);
            _painter.Glow(p + new Vector2(4 * P, -6 * P), r * 1.35f, new Color32(0, 0, 0, 110)); // shadow
            Color32 body, dark = new Color32(25, 12, 16, 255);
            switch (id)
            {
                case "runner": body = new Color32(240, 150, 60, 255); break;
                case "brute": body = new Color32(150, 60, 50, 255); break;
                case "archer": body = new Color32(200, 70, 120, 255); break;
                case "mage": body = new Color32(140, 80, 220, 255); break;
                case "shaman": body = new Color32(70, 170, 120, 255); break;
                case "flyer": body = new Color32(90, 130, 220, 255); break;
                default: body = boss ? new Color32(70, 20, 30, 255) : new Color32(210, 60, 55, 255); break;
            }
            if (fly)
            {
                float flap = 0.6f + 0.4f * Mathf.Sin(now * 14f + seed);
                for (int s = -1; s <= 1; s += 2)
                {
                    _tmp[0] = q + new Vector2(s * r * 0.3f, 0);
                    _tmp[1] = q + new Vector2(s * r * 1.9f, r * 0.9f * flap);
                    _tmp[2] = q + new Vector2(s * r * 1.5f, -r * 0.3f);
                    _painter.Convex(q + new Vector2(s * r, r * 0.2f), _tmp, 3, new Color32(60, 90, 170, 230));
                }
            }
            if (boss)
            {
                _painter.Glow(q, r * 1.8f, new Color32(255, 40, 40, (byte)(90 + 50 * Mathf.Sin(now * 3f))));
                _painter.Star(q, r * 1.18f, 10, 0.78f, now * 0.3f, dark);
            }
            _painter.Disc(q, r + 4 * P, dark);
            switch (id)
            {
                case "brute": _painter.Polygon(q, r * 1.05f, 6, 0, body); break;
                case "archer": _painter.Polygon(q, r * 1.15f, 3, 0, body); break;
                case "mage": _painter.Polygon(q, r * 1.1f, 4, 0, body); break;
                default: _painter.Disc(q, r, body); break;
            }
            // eyes give the blob a direction-agnostic "creature" read
            float er = Mathf.Max(3 * P, r * 0.16f);
            _painter.Disc(q + new Vector2(-r * 0.32f, r * 0.15f), er, new Color32(255, 240, 200, 255));
            _painter.Disc(q + new Vector2(r * 0.32f, r * 0.15f), er, new Color32(255, 240, 200, 255));
            if (boss) _painter.Star(q + new Vector2(0, r * 0.75f), r * 0.45f, 3, 0.5f, 0, new Color32(255, 200, 60, 255));
        }

        void PaintFx(float now)
        {
            for (int n = 0; n < _fxCount; n++)
            {
                ref var f = ref _fx[(_fxHead + n) % _fx.Length];
                float t = (now - f.T0) / f.Dur;
                if (t < 0f || t > 1f) continue;
                switch (f.Kind)
                {
                    case FxKind.Projectile:
                        {
                            var pos = Vector2.Lerp(f.A, f.B, t);
                            var tail = Vector2.Lerp(f.A, f.B, Mathf.Max(0, t - 0.35f));
                            _painter.Line(tail, pos, 8 * P, A(f.Col, 0f), A(f.Col, 0.9f));
                            _painter.Disc(pos, 9 * P, new Color32(255, 255, 240, 255));
                            break;
                        }
                    case FxKind.EnemyShot:
                        {
                            var pos = Vector2.Lerp(f.A, f.B, t);
                            _painter.Disc(pos, 7 * P, A(f.Col, 0.9f));
                            break;
                        }
                    case FxKind.Shape:
                        {
                            float a = 0.35f * (1f - t * t);
                            var col = A(f.Col, a);
                            var rim = A(f.Col, Mathf.Min(1f, a * 2.6f));
                            float dr = Painter.ScreenAngle(f.Dir * Mathf.Deg2Rad);
                            var dir = new Vector2(Mathf.Cos(dr), Mathf.Sin(dr));
                            switch (f.Shape)
                            {
                                case ShapeKind.Circle:
                                    _painter.Disc(f.A, f.R, col);
                                    _painter.Ring(f.A, f.R * (0.85f + 0.15f * t), 6 * P, rim);
                                    break;
                                case ShapeKind.Line:
                                    _painter.OrientedRect(f.A, dir, f.Len, f.W, col);
                                    _painter.Line(f.A, f.A + dir * f.Len * Mathf.Min(1f, t * 3f), 10 * P, rim);
                                    break;
                                case ShapeKind.Cone:
                                    float half = f.Angle * 0.5f * Mathf.Deg2Rad;
                                    _painter.Sector(f.A, f.R, dr - half, dr + half, col);
                                    _painter.Arc(f.A, f.R, 6 * P, dr - half, dr + half, rim);
                                    break;
                            }
                            break;
                        }
                    case FxKind.Ripple:
                        _painter.Ring(f.A, (90 + 80 * t) * P, (10 * (1 - t) + 2) * P, A(f.Col, 1f - t));
                        break;
                    case FxKind.Burst:
                        {
                            int parts = f.R > 1.5f ? 24 : 8;
                            for (int q = 0; q < parts; q++)
                            {
                                float a = q * Mathf.PI * 2f / parts + f.Seed * 0.37f;
                                float d = f.R * (0.2f + 0.8f * Mathf.Sqrt(t)) * (0.7f + 0.3f * ((q * 7 + f.Seed) % 5) / 4f);
                                _painter.Disc(f.A + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * d, (10 - 7 * t) * P * (f.R > 1.5f ? 2f : 1f), A(f.Col, 1f - t));
                            }
                            _painter.Glow(f.A, f.R * 0.8f * (1 - t * 0.5f), A(f.Col, 0.6f * (1 - t)));
                            break;
                        }
                    case FxKind.Sparks:
                        for (int q = 0; q < 6; q++)
                        {
                            float a = q * 1.047f + f.Seed;
                            var pos = f.A + new Vector2(Mathf.Cos(a) * 70 * P, Mathf.Sin(a) * 40 * P + t * 80 * P);
                            _painter.Star(pos, (12 - 6 * t) * P, 4, 0.35f, 0, A(f.Col, 1f - t));
                        }
                        break;
                    case FxKind.TempleHit:
                        _painter.Ring(f.A, (120 + 140 * t) * P, (24 * (1 - t) + 2) * P, A(f.Col, 1f - t));
                        _painter.Glow(f.A, 1.4f, A(f.Col, 0.5f * (1f - t)));
                        break;
                }
            }
        }
    }
}
