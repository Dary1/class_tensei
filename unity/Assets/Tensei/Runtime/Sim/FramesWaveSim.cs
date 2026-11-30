using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Tensei.Cabinet.Sim
{
    /// <summary>
    /// Fallback playback (50-unity-client §5.4): replays the server-made frames file
    /// (<c>GET /api/cabinet/waves/{id}/frames</c>) when the local verification fails or the library hash differs.
    /// Format = the server's CoreWaveEngine output (40-server §12.3): units [{slot,id,misplaced}], frames every 2 ticks
    /// {t, temple, u:[[x,y,hp,max_hp,shield,down,cd_remaining,cooldown_ticks]], e:[[spawn_id,type,x,y,hp,max_hp,boss]]},
    /// events = core SimEvent JSON. The optional bundle supplies enemy hit radii/names and the pieces' facings.
    /// </summary>
    public sealed class FramesWaveSim : IWaveSim
    {
        readonly JArray _frames;
        readonly int _endTick, _templeMax;
        readonly List<EnemyKind> _kinds = new List<EnemyKind>();
        readonly Dictionary<string, int> _kindIndex = new Dictionary<string, int>();
        readonly JObject _enemyRules;
        readonly List<UnitState> _unitBase = new List<UnitState>();
        readonly List<CabinetEvent> _allEvents = new List<CabinetEvent>();
        readonly List<CabinetEvent> _pending = new List<CabinetEvent>();
        int _evCursor, _frameCursor;
        readonly SimOutcome _final;

        public int Tick { get; private set; }
        public SimOutcome Outcome { get; private set; } = SimOutcome.Running;
        public string CheckpointHash => null;
        public bool HasHashes => false;

        public FramesWaveSim(JObject root, JObject bundle = null)
        {
            _endTick = (int)root["end_tick"];
            _frames = (JArray)root["frames"] ?? throw new FormatException("frames missing");
            if (_frames.Count == 0) throw new FormatException("no frames");
            _enemyRules = bundle?["rules"]?["enemies"] as JObject;
            _templeMax = (int?)root["temple_max"] ?? (int)_frames[0]["temple"];
            int lastTemple = (int)_frames[_frames.Count - 1]["temple"];
            var units = (JArray)root["units"] ?? new JArray();
            var first = (JArray)_frames[0]["u"];
            var placements = bundle?["placements"] as JArray;
            for (int k = 0; k < units.Count && k < first.Count; k++)
            {
                var u = (JObject)units[k];
                var a = (JArray)first[k];
                var place = placements?.FirstOrDefault(p => (string)p["unit"] == (string)u["id"]);
                _unitBase.Add(new UnitState
                {
                    Slot = (int)u["slot"], X = (long)a[0], Y = (long)a[1], MaxHp = (int)a[3], CdTotal = Math.Max(1, (int)a[7]),
                    ReviveTicks = 240, Misplaced = (bool?)u["misplaced"] ?? false, Facing = (int?)place?["facing"] ?? 0,
                    ScanX = (long?)place?["x"] ?? (long)a[0], ScanY = (long?)place?["y"] ?? (long)a[1],
                });
            }
            foreach (JObject e in (JArray)root["events"] ?? new JArray()) _allEvents.Add(EventJson.Parse(e));
            StableByTick(_allEvents);
            string outcome = (string)root["outcome"];
            if (outcome == null) foreach (var e in _allEvents) if (e.Kind == EvKind.WaveEnd) outcome = e.Outcome;
            _final = outcome == "win" ? SimOutcome.Won : outcome == "loss" ? SimOutcome.Lost : (lastTemple > 0 ? SimOutcome.Won : SimOutcome.Lost);
        }

        /// <summary>Insertion sort: keeps the emission order within a tick.</summary>
        static void StableByTick(List<CabinetEvent> l)
        {
            for (int i = 1; i < l.Count; i++)
            {
                var x = l[i]; int j = i - 1;
                while (j >= 0 && l[j].Tick > x.Tick) { l[j + 1] = l[j]; j--; }
                l[j + 1] = x;
            }
        }

        int KindOf(string type, bool boss)
        {
            if (_kindIndex.TryGetValue(type, out int i)) return i;
            var r = _enemyRules?[type] as JObject;
            _kinds.Add(new EnemyKind
            {
                Id = type, Ja = (string)r?["ja"] ?? type, HitRadius = (int?)r?["hit_radius"] ?? (boss ? 600 : 250),
                Boss = boss, Flying = (bool?)r?["flying"] ?? type == "flyer",
            });
            _kindIndex[type] = _kinds.Count - 1;
            return _kinds.Count - 1;
        }

        public void Step()
        {
            if (Outcome != SimOutcome.Running) return;
            while (_evCursor < _allEvents.Count && _allEvents[_evCursor].Tick <= Tick) _pending.Add(_allEvents[_evCursor++]);
            if (Tick >= _endTick) Outcome = _final;
            Tick++;
        }

        public void Fill(BoardFrame f)
        {
            while (_frameCursor + 1 < _frames.Count && (int)_frames[_frameCursor + 1]["t"] <= Tick) _frameCursor++;
            var fr = (JObject)_frames[_frameCursor];
            f.Tick = Tick; f.TempleMax = _templeMax; f.TempleHp = Math.Max(0, (int)fr["temple"]); f.Kinds = _kinds;
            var us = (JArray)fr["u"];
            f.UnitCount = Math.Min(BoardFrame.MaxUnits, Math.Min(_unitBase.Count, us.Count));
            for (int k = 0; k < f.UnitCount; k++)
            {
                var s = _unitBase[k];
                var a = (JArray)us[k];
                s.X = (long)a[0]; s.Y = (long)a[1]; s.Hp = (int)a[2]; s.MaxHp = (int)a[3]; s.Shield = (int)a[4];
                s.Down = (int)a[5] != 0; s.DownTicks = s.Down ? s.ReviveTicks / 2 : 0; s.Cd = (int)a[6]; s.CdTotal = Math.Max(1, (int)a[7]);
                f.Units[k] = s;
            }
            var es = (JArray)fr["e"];
            f.EnemyCount = Math.Min(BoardFrame.MaxEnemies, es.Count);
            for (int k = 0; k < f.EnemyCount; k++)
            {
                var a = (JArray)es[k];
                f.Enemies[k] = new EnemyState
                {
                    SpawnId = (int)a[0], Kind = KindOf((string)a[1], (int)a[6] != 0), X = (long)a[2], Y = (long)a[3],
                    Hp = (int)a[4], MaxHp = (int)a[5], Alive = true,
                };
            }
            f.Spawned = (int?)fr["spawned"] ?? 0; f.Killed = (int?)fr["killed"] ?? 0; f.Leaked = (int?)fr["leaked"] ?? 0;
            f.EnemiesPending = (int?)fr["pending"] ?? 0;
        }

        public void DrainEvents(List<CabinetEvent> into) { into.AddRange(_pending); _pending.Clear(); }
        public void Dispose() { }
    }

    /// <summary>Core SimEvent JSON (10-game-rules §18; "src"/"dst" refs "u3"/"e17"/"temple"/"-") ↔ CabinetEvent.</summary>
    public static class EventJson
    {
        static int RefId(JObject e, string key, char kind)
        {
            var r = (string)e[key];
            if (string.IsNullOrEmpty(r) || r.Length < 2 || r[0] != kind) return -1;
            return int.TryParse(r.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1;
        }

        public static CabinetEvent Parse(JObject e)
        {
            string kind = (string)e["kind"];
            var ev = new CabinetEvent
            {
                Kind = EvKinds.Parse(kind), Tick = (int?)e["tick"] ?? 0,
                UnitSlot = RefId(e, "src", 'u'), EnemyId = RefId(e, "src", 'e'),
                TargetSlot = RefId(e, "dst", 'u'), TargetEnemy = RefId(e, "dst", 'e'),
                Amount = (int?)e["amount"] ?? 0,
                Text = (string)e["text"] ?? (string)e["status"],
                Outcome = kind == "wave_end" ? ((string)e["outcome"] ?? (string)e["text"]) : null,
            };
            if (ev.Kind == EvKind.Attack && ev.EnemyId >= 0) ev.Kind = EvKind.EnemyAttack;
            // down/revive name the unit in dst (no source): the data-pane log showed 「？が倒れた」 (REQ-0015)
            if ((ev.Kind == EvKind.Down || ev.Kind == EvKind.Revive) && ev.UnitSlot < 0) ev.UnitSlot = ev.TargetSlot;
            if (ev.Kind == EvKind.Kill && ev.TargetEnemy >= 0) ev.EnemyId = ev.TargetEnemy;
            if (ev.Kind == EvKind.Kill && (bool?)e["boss"] == true) ev.Text = "boss";
            if (ev.Kind == EvKind.Leak && ev.EnemyId < 0) ev.EnemyId = ev.TargetEnemy;
            if (e["shape"] is JObject sh)
            {
                switch ((string)sh["kind"])
                {
                    case "circle": ev.Shape = ShapeKind.Circle; break;
                    case "line": ev.Shape = ShapeKind.Line; break;
                    case "cone": ev.Shape = ShapeKind.Cone; break;
                }
                ev.Sx = (long?)sh["x"] ?? 0; ev.Sy = (long?)sh["y"] ?? 0; ev.Sr = (long?)sh["r"] ?? 0;
                ev.Slen = (long?)sh["len"] ?? 0; ev.Sw = (long?)sh["w"] ?? 0;
                ev.Sdir = (int?)sh["dir"] ?? 0; ev.Sangle = (int?)sh["angle"] ?? 0;
            }
            return ev;
        }

        public static JObject Write(CabinetEvent ev)
        {
            var kind = ev.Kind == EvKind.EnemyAttack ? EvKind.Attack : ev.Kind;
            string src = ev.UnitSlot >= 0 ? "u" + ev.UnitSlot : ev.EnemyId >= 0 ? "e" + ev.EnemyId : "-";
            string dst = ev.TargetSlot >= 0 ? "u" + ev.TargetSlot : ev.TargetEnemy >= 0 ? "e" + ev.TargetEnemy : "-";
            if ((ev.Kind == EvKind.Kill || ev.Kind == EvKind.Leak) && ev.EnemyId >= 0) { src = "-"; dst = "e" + ev.EnemyId; }
            var o = new JObject { ["tick"] = ev.Tick, ["kind"] = Name(kind), ["src"] = src, ["dst"] = dst };
            if (ev.Amount != 0) o["amount"] = ev.Amount;
            if (ev.Kind == EvKind.Kill && ev.Text == "boss") o["boss"] = true;
            else if (ev.Text != null) o["text"] = ev.Text;
            if (ev.Outcome != null) o["text"] = ev.Outcome;
            if (ev.Shape != ShapeKind.None)
                o["shape"] = new JObject
                {
                    ["kind"] = ev.Shape == ShapeKind.Circle ? "circle" : ev.Shape == ShapeKind.Line ? "line" : "cone",
                    ["x"] = ev.Sx, ["y"] = ev.Sy, ["r"] = ev.Sr, ["len"] = ev.Slen, ["w"] = ev.Sw, ["dir"] = ev.Sdir, ["angle"] = ev.Sangle,
                };
            return o;
        }

        public static string Name(EvKind k)
        {
            switch (k)
            {
                case EvKind.SkillCast: return "skill_cast";
                case EvKind.StatusOn: return "status_on";
                case EvKind.StatusOff: return "status_off";
                case EvKind.LuaLog: return "lua_log";
                case EvKind.LuaWarn: return "lua_warn";
                case EvKind.LuaError: return "lua_error";
                case EvKind.WaveEnd: return "wave_end";
                default: return k.ToString().ToLowerInvariant();
            }
        }
    }

    /// <summary>Records any <see cref="IWaveSim"/> run into the server's fallback-frames format (used by tests and by
    /// the protocol test double; the server writes the same format from Tensei.Core in CoreWaveEngine).</summary>
    public static class FramesWriter
    {
        public static JObject Record(IWaveSim sim, IList<string> idBySlot, int waveId, int every = 2)
        {
            var f = new BoardFrame();
            var evs = new List<CabinetEvent>();
            var frames = new JArray();
            var events = new JArray();
            sim.Fill(f);
            var units = new JArray();
            for (int k = 0; k < f.UnitCount; k++) units.Add(new JObject { ["slot"] = f.Units[k].Slot, ["id"] = idBySlot[f.Units[k].Slot], ["misplaced"] = f.Units[k].Misplaced });
            frames.Add(Frame(f, sim.Tick));
            while (sim.Outcome == SimOutcome.Running && sim.Tick < 13000)
            {
                sim.Step();
                evs.Clear(); sim.DrainEvents(evs);
                foreach (var e in evs) events.Add(EventJson.Write(e));
                if (sim.Tick % every == 0 || sim.Outcome != SimOutcome.Running) { sim.Fill(f); frames.Add(Frame(f, sim.Tick)); }
            }
            return new JObject
            {
                ["wave_id"] = waveId, ["every"] = every, ["end_tick"] = sim.Tick - 1,
                ["outcome"] = sim.Outcome == SimOutcome.Won ? "win" : "loss",
                ["units"] = units, ["frames"] = frames, ["events"] = events,
            };
        }

        static JObject Frame(BoardFrame f, int tick)
        {
            var ua = new JArray();
            for (int k = 0; k < f.UnitCount; k++)
            {
                var u = f.Units[k];
                ua.Add(new JArray(u.X, u.Y, u.Hp, u.MaxHp, u.Shield, u.Down ? 1 : 0, u.Cd, u.CdTotal));
            }
            var ea = new JArray();
            for (int k = 0; k < f.EnemyCount; k++)
            {
                var e = f.Enemies[k];
                var kind = f.Kinds[e.Kind];
                ea.Add(new JArray(e.SpawnId, kind.Id, e.X, e.Y, e.Hp, e.MaxHp, kind.Boss ? 1 : 0));
            }
            return new JObject { ["t"] = tick, ["temple"] = f.TempleHp, ["u"] = ua, ["e"] = ea };
        }
    }
}
