using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Tensei.Cabinet.Sim
{
    /// <summary>
    /// Stand-in deterministic simulation used until <c>Tensei.Core</c> is linked into the Unity project (and kept for
    /// renderer tests and the in-editor mock mode). Integer-only, no RNG; implements a simplified subset of
    /// 10-game-rules (stats, basic attacks on the most advanced enemy, a parameter-driven skill, enemies walking lanes
    /// and attacking the nearest unit, down/revive, leaks, win/loss) and FNV-1a checkpoint hashes. Its hashes are NOT
    /// the core's: it is never used to verify a production wave.
    /// </summary>
    public sealed class StubWaveSim : IWaveSim
    {
        const ulong FnvOffset = 14695981039346656037UL, FnvPrime = 1099511628211UL;

        sealed class U
        {
            public int Slot; public long X, Y; public int Facing, MaxHp, Hp, Atk, Range, Interval, AtkTimer;
            public int CdTotal, Cd, DownT; public bool Down, Misplaced; public long ScanX, ScanY;
            public long SkillRadius, SkillLen, SkillW; public int SkillPower, SlowPct, SlowTicks;
        }

        sealed class E
        {
            public int Id, Kind, Lane, Hp, MaxHp, Atk, Interval, Timer, Range, Speed, Acc, Leak, Hr, SlowT, SlowPct;
            public long Progress, X, Y; public bool Stops, Boss;
        }

        struct Spawn { public int Tick, Kind, Lane, Level; }

        readonly List<U> _units = new List<U>();
        readonly List<E> _enemies = new List<E>();
        readonly List<Spawn> _spawns = new List<Spawn>();
        readonly List<LaneInfo> _lanes;
        readonly List<CabinetEvent> _events = new List<CabinetEvent>();
        readonly List<EnemyKind> _kinds = new List<EnemyKind>();
        readonly List<JObject> _kindRules = new List<JObject>();
        readonly long _templeX, _templeY;
        readonly int _reviveTicks, _limitTicks, _templeMax;
        int _templeHp, _nextSpawn, _nextId = 1, _spawned, _killed, _leaked;
        ulong _chain = FnvOffset;

        public int Tick { get; private set; }
        public SimOutcome Outcome { get; private set; } = SimOutcome.Running;
        public string CheckpointHash { get; private set; } = "0000000000000000";
        public bool HasHashes => true;
        public MapInfo Map { get; }

        public StubWaveSim(JObject bundle)
        {
            var rules = (JObject)bundle["rules"] ?? new JObject();
            var stage = (JObject)bundle["stage"];
            Map = MapInfo.FromStageJson(stage);
            _lanes = Map.Lanes;
            if (!Map.FindTemple(out int tc, out int tr)) throw new FormatException("stage has no temple");
            _templeX = tc * 1000L + 1000; _templeY = tr * 1000L + 1000;
            _templeMax = _templeHp = (int?)stage["temple_hp"] ?? (int?)rules["temple_hp"] ?? 20;
            _reviveTicks = ((int?)rules["revive_s"] ?? 12) * 20;

            var sf = (JObject)rules["stat_formula"];
            int F(string stat, string key, int def) => (int?)sf?[stat]?[key] ?? def;

            var units = (JArray)bundle["units"] ?? new JArray();
            var placements = (JArray)bundle["placements"] ?? new JArray();
            for (int s = 0; s < units.Count; s++)
            {
                var u = (JObject)units[s];
                var st = (JObject)u["stats"];
                int hp = (int?)st?["hp"] ?? 5, atk = (int?)st?["atk"] ?? 5, rg = (int?)st?["range"] ?? 5, sp = (int?)st?["speed"] ?? 5;
                var skill = (JObject)u["skill"];
                var prm = (JObject)skill?["params"];
                var x = new U
                {
                    Slot = s,
                    MaxHp = F("hp", "base", 100) + F("hp", "per", 50) * hp,
                    Atk = F("atk", "base", 5) + F("atk", "per", 3) * atk,
                    Range = F("range", "base", 1000) + F("range", "per", 250) * rg,
                    Interval = Math.Max(F("speed", "min", 8), F("speed", "base", 32) + F("speed", "per", -2) * sp),
                    CdTotal = Math.Max(1, (int?)skill?["cooldown_ticks"] ?? 200),
                    SkillPower = Num(prm, "power", 150),
                    SkillRadius = (long)Math.Round(NumD(prm, "radius", 0) * 1000, MidpointRounding.AwayFromZero),
                    SkillLen = (long)Math.Round(NumD(prm, "length", 0) * 1000, MidpointRounding.AwayFromZero),
                    SkillW = (long)Math.Round(NumD(prm, "width", 1) * 1000, MidpointRounding.AwayFromZero),
                    SlowPct = Num(prm, "slow_pct", 0),
                    SlowTicks = (int)Math.Round(NumD(prm, "slow_sec", 0) * 20, MidpointRounding.AwayFromZero),
                };
                x.Hp = x.MaxHp; x.Cd = x.CdTotal;
                string id = (string)u["id"];
                foreach (JObject p in placements)
                {
                    if ((string)p["unit"] != id) continue;
                    x.ScanX = (long)p["x"]; x.ScanY = (long)p["y"]; x.Facing = (int?)p["facing"] ?? 0;
                }
                Snap(x);
                _units.Add(x);
            }

            var enemies = (JObject)rules["enemies"] ?? new JObject();
            var groups = (JArray)stage["groups"] ?? new JArray();
            int laneRobin = 0, lastSpawn = 0;
            foreach (JObject g in groups)
            {
                string kind = (string)g["enemy"];
                int ki = KindIndex(kind, enemies);
                int at = Sec((double?)g["at_s"] ?? 0), iv = Sec((double?)g["interval_s"] ?? 1), n = (int?)g["count"] ?? 1, lvl = (int?)g["level"] ?? 1;
                string lane = (string)g["lane"] ?? "A";
                for (int k = 0; k < n; k++)
                {
                    int li = lane == "alternate" ? (laneRobin++ % Math.Max(1, _lanes.Count)) : Math.Max(0, _lanes.FindIndex(l => l.Id == lane));
                    _spawns.Add(new Spawn { Tick = at + iv * k, Kind = ki, Lane = li, Level = lvl });
                    lastSpawn = Math.Max(lastSpawn, at + iv * k);
                }
            }
            StableSortSpawns();
            double? lim = (double?)stage["time_limit_s"];
            _limitTicks = Math.Min(12000, lim.HasValue ? Sec(lim.Value) : lastSpawn + 2400);
        }

        void StableSortSpawns()
        {
            // List.Sort is unstable; re-sort with index as the secondary key for determinism.
            var idx = new List<(Spawn s, int i)>();
            for (int k = 0; k < _spawns.Count; k++) idx.Add((_spawns[k], k));
            idx.Sort((a, b) => a.s.Tick != b.s.Tick ? a.s.Tick.CompareTo(b.s.Tick) : a.i.CompareTo(b.i));
            for (int k = 0; k < idx.Count; k++) _spawns[k] = idx[k].s;
        }

        static int Num(JObject o, string k, int d) => o?[k] == null ? d : (int)Math.Round((double)o[k], MidpointRounding.AwayFromZero);
        static double NumD(JObject o, string k, double d) => o?[k] == null ? d : (double)o[k];
        static int Sec(double s) => Math.Max(0, (int)Math.Round(s * 20, MidpointRounding.AwayFromZero));

        int KindIndex(string kind, JObject enemies)
        {
            for (int k = 0; k < _kinds.Count; k++) if (_kinds[k].Id == kind) return k;
            var r = (JObject)enemies[kind] ?? new JObject();
            _kinds.Add(new EnemyKind
            {
                Id = kind, Ja = (string)r["ja"] ?? kind, HitRadius = (int?)r["hit_radius"] ?? 250,
                Boss = (bool?)r["boss"] ?? false, Flying = (bool?)r["flying"] ?? false, Ranged = (bool?)r["ranged"] ?? false,
            });
            _kindRules.Add(r);
            return _kinds.Count - 1;
        }

        void Snap(U u)
        {
            long x = u.ScanX, y = u.ScanY;
            int col = (int)(x / 1000), row = (int)(y / 1000);
            if (x >= 0 && y >= 0 && x < 18000 && y < 18000 && Map.Cell(col, row) == '.') { u.X = x; u.Y = y; return; }
            long best = long.MaxValue; int bc = 0, br = 0;
            for (int r = 0; r < 18; r++)
                for (int c = 0; c < 18; c++)
                {
                    if (Map.Cell(c, r) != '.') continue;
                    long dx = c * 1000L + 500 - x, dy = r * 1000L + 500 - y, d = dx * dx + dy * dy;
                    if (d < best) { best = d; bc = c; br = r; }
                }
            u.X = bc * 1000L + 500; u.Y = br * 1000L + 500; u.Misplaced = true;
        }

        void LanePos(int lane, long progress, out long x, out long y)
        {
            var l = _lanes[lane];
            int seg = (int)Math.Min(l.Count - 2, progress / 1000);
            long f = progress - seg * 1000L;
            long x0 = l.Cols[seg] * 1000L + 500, y0 = l.Rows[seg] * 1000L + 500;
            long x1 = l.Cols[seg + 1] * 1000L + 500, y1 = l.Rows[seg + 1] * 1000L + 500;
            x = x0 + (x1 - x0) * f / 1000; y = y0 + (y1 - y0) * f / 1000;
        }

        static long D2(long ax, long ay, long bx, long by) { long dx = ax - bx, dy = ay - by; return dx * dx + dy * dy; }

        E MostAdvancedInRange(U u, long range)
        {
            E best = null; long bestRem = long.MaxValue;
            foreach (var e in _enemies)
            {
                if (e.Hp <= 0) continue;
                long r = range + e.Hr;
                if (D2(u.X, u.Y, e.X, e.Y) > r * r) continue;
                long rem = _lanes[e.Lane].LengthLu - e.Progress;
                if (rem < bestRem || (rem == bestRem && e.Id < best.Id)) { best = e; bestRem = rem; }
            }
            return best;
        }

        void Emit(CabinetEvent ev) { ev.Tick = Tick; _events.Add(ev); }

        static CabinetEvent Ev(EvKind k) => new CabinetEvent { Kind = k, UnitSlot = -1, EnemyId = -1, TargetSlot = -1, TargetEnemy = -1 };

        void Hit(U src, E e, int power)
        {
            int dmg = Math.Max(1, src.Atk * power / 100);
            int d = Math.Min(dmg, e.Hp);
            e.Hp -= d;
            var ev = Ev(EvKind.Damage); ev.UnitSlot = src.Slot; ev.TargetEnemy = e.Id; ev.Amount = d; Emit(ev);
        }

        public void Step()
        {
            if (Outcome != SimOutcome.Running) return;
            // 1. spawns
            while (_nextSpawn < _spawns.Count && _spawns[_nextSpawn].Tick <= Tick)
            {
                var s = _spawns[_nextSpawn++];
                var r = _kindRules[s.Kind];
                int lv = s.Level - 1;
                var e = new E
                {
                    Id = _nextId++, Kind = s.Kind, Lane = s.Lane,
                    MaxHp = ((int?)r["hp"] ?? 100) * (100 + 15 * lv) / 100,
                    Atk = ((int?)r["atk"] ?? 8) * (100 + 6 * lv) / 100,
                    Interval = Sec((double?)r["interval_s"] ?? 1.0), Range = (int?)r["range"] ?? 900,
                    Speed = (int?)r["speed"] ?? 600, Leak = (int?)r["leak"] ?? 1, Hr = (int?)r["hit_radius"] ?? 250,
                    Stops = (bool?)r["stops"] ?? true, Boss = (bool?)r["boss"] ?? false,
                };
                e.Hp = e.MaxHp;
                LanePos(e.Lane, 0, out e.X, out e.Y);
                _enemies.Add(e);
                _spawned++;
                var ev = Ev(EvKind.Spawn); ev.EnemyId = e.Id; Emit(ev);
            }
            // 2. timers
            foreach (var u in _units)
            {
                if (u.Down)
                {
                    if (--u.DownT <= 0)
                    {
                        u.Down = false; u.Hp = u.MaxHp; u.Cd = u.CdTotal; u.AtkTimer = 0;
                        var ev = Ev(EvKind.Revive); ev.UnitSlot = u.Slot; Emit(ev);
                    }
                    continue;
                }
                if (u.Cd > 0) u.Cd--;
                if (u.AtkTimer > 0) u.AtkTimer--;
            }
            foreach (var e in _enemies) if (e.SlowT > 0 && --e.SlowT == 0) { var ev = Ev(EvKind.StatusOff); ev.TargetEnemy = e.Id; ev.Text = "slow"; Emit(ev); }
            // 4. units
            foreach (var u in _units)
            {
                if (u.Down) continue;
                if (u.Cd == 0)
                {
                    long trig = u.SkillRadius > 0 ? u.SkillRadius : (u.SkillLen > 0 ? u.SkillLen : u.Range);
                    var t = MostAdvancedInRange(u, trig);
                    if (t != null)
                    {
                        CastSkill(u, t);
                        u.Cd = u.CdTotal;
                    }
                }
                if (u.AtkTimer == 0)
                {
                    var t = MostAdvancedInRange(u, u.Range);
                    if (t != null)
                    {
                        var ev = Ev(EvKind.Attack); ev.UnitSlot = u.Slot; ev.TargetEnemy = t.Id; Emit(ev);
                        Hit(u, t, 100);
                        u.AtkTimer = u.Interval;
                    }
                }
            }
            // 5. enemies
            foreach (var e in _enemies)
            {
                if (e.Hp <= 0) continue;
                U target = null; long best = long.MaxValue;
                foreach (var u in _units)
                {
                    if (u.Down) continue;
                    long r = e.Range + 400, d = D2(u.X, u.Y, e.X, e.Y);
                    if (d <= r * r && d < best) { best = d; target = u; }
                }
                if (target != null)
                {
                    if (e.Timer > 0) e.Timer--;
                    if (e.Timer == 0)
                    {
                        int dmg = Math.Min(target.Hp, Math.Max(1, e.Atk));
                        target.Hp -= dmg;
                        var ev = Ev(EvKind.EnemyAttack); ev.EnemyId = e.Id; ev.TargetSlot = target.Slot; ev.Amount = dmg; Emit(ev);
                        e.Timer = e.Interval;
                    }
                }
                if (target == null || !e.Stops)
                {
                    int v = e.Speed * (100 - (e.SlowT > 0 ? e.SlowPct : 0)) / 100;
                    e.Acc += v;
                    int step = e.Acc / 20; e.Acc %= 20;
                    e.Progress = Math.Min(_lanes[e.Lane].LengthLu, e.Progress + step);
                    LanePos(e.Lane, e.Progress, out e.X, out e.Y);
                }
            }
            // 6. deaths
            for (int k = 0; k < _enemies.Count; k++)
            {
                var e = _enemies[k];
                if (e.Hp > 0) continue;
                var ev = Ev(EvKind.Kill); ev.EnemyId = e.Id; ev.Text = _kinds[e.Kind].Boss ? "boss" : null; Emit(ev);
                _killed++;
                _enemies.RemoveAt(k--);
            }
            foreach (var u in _units)
            {
                if (u.Down || u.Hp > 0) continue;
                u.Down = true; u.DownT = _reviveTicks;
                var ev = Ev(EvKind.Down); ev.UnitSlot = u.Slot; Emit(ev);
            }
            // 7. leaks, end checks
            for (int k = 0; k < _enemies.Count; k++)
            {
                var e = _enemies[k];
                if (e.Progress < _lanes[e.Lane].LengthLu && Tick < _limitTicks) continue;
                _templeHp -= e.Leak; _leaked++;
                var ev = Ev(EvKind.Leak); ev.EnemyId = e.Id; ev.Amount = e.Leak; Emit(ev);
                _enemies.RemoveAt(k--);
            }
            if (_templeHp <= 0) Outcome = SimOutcome.Lost;
            else if (_nextSpawn >= _spawns.Count && _enemies.Count == 0) Outcome = SimOutcome.Won;
            else if (Tick >= _limitTicks) Outcome = _templeHp > 0 ? SimOutcome.Won : SimOutcome.Lost;
            if (Tick % 20 == 19 || Outcome != SimOutcome.Running) Checkpoint();
            if (Outcome != SimOutcome.Running)
            {
                var ev = Ev(EvKind.WaveEnd); ev.Outcome = Outcome == SimOutcome.Won ? "win" : "loss"; Emit(ev);
            }
            Tick++;
        }

        void CastSkill(U u, E t)
        {
            var ev = Ev(EvKind.SkillCast); ev.UnitSlot = u.Slot;
            if (u.SkillRadius > 0)
            {
                ev.Shape = ShapeKind.Circle; ev.Sx = u.X; ev.Sy = u.Y; ev.Sr = u.SkillRadius; Emit(ev);
                foreach (var e in _enemies)
                {
                    long r = u.SkillRadius + e.Hr;
                    if (e.Hp <= 0 || D2(u.X, u.Y, e.X, e.Y) > r * r) continue;
                    Hit(u, e, u.SkillPower);
                    ApplySlow(u, e);
                }
            }
            else if (u.SkillLen > 0)
            {
                long dx = Trig.Sin(u.Facing), dy = -Trig.Cos(u.Facing);
                ev.Shape = ShapeKind.Line; ev.Sx = u.X; ev.Sy = u.Y; ev.Sdir = u.Facing; ev.Slen = u.SkillLen; ev.Sw = u.SkillW; Emit(ev);
                foreach (var e in _enemies)
                {
                    if (e.Hp <= 0) continue;
                    long ex = e.X - u.X, ey = e.Y - u.Y;
                    long along = (ex * dx + ey * dy) / 65536, across = Math.Abs(ex * dy - ey * dx) / 65536;
                    if (along < -e.Hr || along > u.SkillLen + e.Hr || across > u.SkillW / 2 + e.Hr) continue;
                    Hit(u, e, u.SkillPower);
                    ApplySlow(u, e);
                }
            }
            else
            {
                ev.Shape = ShapeKind.Circle; ev.Sx = t.X; ev.Sy = t.Y; ev.Sr = 600; Emit(ev);
                Hit(u, t, u.SkillPower);
                ApplySlow(u, t);
            }
        }

        void ApplySlow(U u, E e)
        {
            if (u.SlowPct <= 0 || u.SlowTicks <= 0) return;
            bool was = e.SlowT > 0;
            e.SlowPct = Math.Max(e.SlowT > 0 ? e.SlowPct : 0, Math.Min(e.Boss ? 30 : 100, u.SlowPct));
            e.SlowT = Math.Max(e.SlowT, u.SlowTicks);
            if (!was) { var ev = Ev(EvKind.StatusOn); ev.TargetEnemy = e.Id; ev.Text = "slow"; Emit(ev); }
        }

        void Put(ref ulong h, long v)
        {
            for (int k = 0; k < 8; k++) { h ^= (byte)(v >> (8 * k)); h *= FnvPrime; }
        }

        void Checkpoint()
        {
            ulong h = _chain;
            Put(ref h, Tick); Put(ref h, _templeHp);
            foreach (var u in _units) { Put(ref h, u.Slot); Put(ref h, u.Hp); Put(ref h, u.DownT); Put(ref h, u.Cd); Put(ref h, u.AtkTimer); }
            foreach (var e in _enemies) { Put(ref h, e.Id); Put(ref h, e.Kind); Put(ref h, e.Lane); Put(ref h, e.Progress); Put(ref h, e.X); Put(ref h, e.Y); Put(ref h, e.Hp); Put(ref h, e.SlowT); }
            _chain = h;
            CheckpointHash = h.ToString("x16");
        }

        public void Fill(BoardFrame f)
        {
            f.Tick = Tick; f.TempleHp = Math.Max(0, _templeHp); f.TempleMax = _templeMax; f.Kinds = _kinds;
            f.Spawned = _spawned; f.Killed = _killed; f.Leaked = _leaked; f.EnemiesPending = _spawns.Count - _nextSpawn;
            f.UnitCount = Math.Min(BoardFrame.MaxUnits, _units.Count);
            for (int k = 0; k < f.UnitCount; k++)
            {
                var u = _units[k];
                f.Units[k] = new UnitState
                {
                    Slot = u.Slot, X = u.X, Y = u.Y, Facing = u.Facing, Hp = u.Hp, MaxHp = u.MaxHp, Down = u.Down,
                    DownTicks = u.DownT, ReviveTicks = _reviveTicks, Cd = u.Cd, CdTotal = u.CdTotal,
                    Misplaced = u.Misplaced, ScanX = u.ScanX, ScanY = u.ScanY, Range = u.Range,
                };
            }
            f.EnemyCount = Math.Min(BoardFrame.MaxEnemies, _enemies.Count);
            for (int k = 0; k < f.EnemyCount; k++)
            {
                var e = _enemies[k];
                f.Enemies[k] = new EnemyState
                {
                    SpawnId = e.Id, Kind = e.Kind, X = e.X, Y = e.Y, Hp = e.Hp, MaxHp = e.MaxHp, Alive = true,
                    Status = e.SlowT > 0 ? StatusMask.Slow : StatusMask.None,
                };
            }
        }

        public void DrainEvents(List<CabinetEvent> into)
        {
            into.AddRange(_events);
            _events.Clear();
        }

        public void Dispose() { }

        /// <summary>Runs to the end headless; returns (outcome, final hash, end tick, checkpoints).</summary>
        public static (SimOutcome outcome, string finalHash, int endTick, List<string> checkpoints) RunToEnd(JObject bundle)
        {
            using (var s = new StubWaveSim(bundle))
            {
                var cps = new List<string>();
                string last = null;
                while (s.Outcome == SimOutcome.Running && s.Tick < 13000)
                {
                    s.Step();
                    s._events.Clear();
                    if (s.CheckpointHash != last) { cps.Add(s.CheckpointHash); last = s.CheckpointHash; }
                }
                return (s.Outcome, s.CheckpointHash, s.Tick - 1, cps);
            }
        }
    }

    /// <summary>Integer trig table (10-game-rules §1): round(sin(deg)·65536).</summary>
    public static class Trig
    {
        static readonly int[] SinTable = Build();
        static int[] Build()
        {
            var t = new int[360];
            for (int d = 0; d < 360; d++) t[d] = (int)Math.Round(Math.Sin(d * Math.PI / 180.0) * 65536.0, MidpointRounding.AwayFromZero);
            return t;
        }
        public static int Sin(int deg) => SinTable[((deg % 360) + 360) % 360];
        public static int Cos(int deg) => Sin(deg + 90);
    }
}
