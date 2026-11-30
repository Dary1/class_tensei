using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tensei.Core;
using Tensei.Library;
using YamlDotNet.Core;

namespace Tensei.Content
{
    internal static class Yml
    {
        public static readonly JsonSerializer Ser = JsonSerializer.Create(CanonicalJson.Settings);

        /// <summary>Parse YAML; a syntax error becomes a ContentError and returns null.</summary>
        public static JObject Root(string yaml, string file, List<ContentError> errors)
        {
            try
            {
                var t = YamlJson.Parse(yaml);
                if (t is JObject o) return o;
                errors.Add(new ContentError(file, "", "yaml_root", "ファイルの一番上は「キー: 値」の形にしてください"));
                return null;
            }
            catch (YamlException ex)
            {
                errors.Add(new ContentError(file, "", "yaml_syntax", "YAMLの書き方に誤りがあります: " + ex.Message, (int)ex.Start.Line));
                return null;
            }
        }

        public static T To<T>(JToken t, string file, string path, List<ContentError> errors) where T : class
        {
            if (t == null || t.Type == JTokenType.Null) return null;
            try { return t.ToObject<T>(Ser); }
            catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is InvalidCastException || ex is OverflowException || ex is ArgumentException)
            {
                errors.Add(new ContentError(file, path, "type", "値の型が正しくありません: " + ex.Message, YamlJson.LineOf(t)));
                return null;
            }
        }

        public static void Schema(JObject o, string file, List<ContentError> errors)
        {
            var s = o["schema"];
            if (s == null || s.Type != JTokenType.Integer || s.Value<long>() != 1)
                errors.Add(new ContentError(file, "schema", "schema", "「schema: 1」が必要です", YamlJson.LineOf(s ?? o)));
        }

        public static void UnknownKeys(JObject o, string file, string path, ICollection<string> allowed, List<ContentError> errors)
        {
            foreach (var p in o.Properties())
                if (!allowed.Contains(p.Name))
                    errors.Add(new ContentError(file, Join(path, p.Name), "unknown_key", "知らない項目です: " + p.Name, YamlJson.LineOf(p.Value)));
        }

        public static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : a + "." + b;

        public static string Str(JToken t) => t == null || t.Type == JTokenType.Null ? null : t.Type == JTokenType.String ? (string)t : t.ToString(Formatting.None);

        public static bool TryDecimal(JToken t, out decimal d)
        {
            d = 0;
            if (t == null) return false;
            if (t.Type == JTokenType.Integer) { d = t.Value<long>(); return true; }
            if (t.Type == JTokenType.Float) { d = t.Value<decimal>(); return true; }
            return false;
        }

        public static int Decimals(decimal d)
        {
            d = Math.Abs(d);
            int n = 0;
            while (d != Math.Floor(d) && n < 10) { d *= 10; n++; }
            return n;
        }

        public static int CharCount(string s) => s == null ? 0 : new StringInfo(s).LengthInTextElements;

        public static string Fmt(decimal d) => d.ToString("0.##", CultureInfo.InvariantCulture);
    }

    // ===================================================================== rules.yaml

    internal static class RulesImpl
    {
        public static ContentResult<RulesFile> Parse(string yaml, string file)
        {
            var res = new ContentResult<RulesFile> { Value = new RulesFile() };
            var root = Yml.Root(yaml, file, res.Errors);
            if (root == null) return res;
            Yml.Schema(root, file, res.Errors);
            Yml.UnknownKeys(root, file, "", new[] { "schema", "sim", "economy" }, res.Errors);
            if (root["sim"] is JObject sim)
            {
                var r = Yml.To<RulesConfig>(sim, file, "sim", res.Errors);
                if (r != null)
                {
                    if (sim["enemies"] == null) r.Enemies = RulesConfig.CreateDefault().Enemies;
                    res.Value.Sim = r;
                }
            }
            if (root["economy"] is JObject eco)
            {
                var e = Yml.To<EconomyConfig>(eco, file, "economy", res.Errors);
                if (e != null) res.Value.Economy = e;
            }
            var rc = res.Value.Sim;
            if (rc.TicksPerSecond != 20) res.Errors.Add(new ContentError(file, "sim.ticks_per_second", "tps", "ticks_per_second は 20 固定です"));
            if (rc.StatBaseMin < 1 || rc.StatBaseMax < rc.StatBaseMin || rc.StatEffMax < rc.StatBaseMax)
                res.Errors.Add(new ContentError(file, "sim", "stat_bounds", "ステータスの上限・下限が矛盾しています"));
            foreach (var kv in rc.Enemies)
            {
                var a = kv.Value;
                if (a == null || a.Hp <= 0 || a.Speed < 0 || a.Range < 0 || a.Atk < 0 || a.IntervalS <= 0 || a.Def < 0 || a.Def > 100 || a.HitRadius < 0)
                    res.Errors.Add(new ContentError(file, "sim.enemies." + kv.Key, "enemy_values", "敵「" + kv.Key + "」の数値が範囲外です"));
                else if (a.Special != null && a.Special.Kind == EnemySpecial.Summon && (a.Special.Enemy == null || !rc.Enemies.ContainsKey(a.Special.Enemy)))
                    res.Errors.Add(new ContentError(file, "sim.enemies." + kv.Key + ".special.enemy", "summon_unknown", "召喚する敵が定義されていません"));
            }
            return res;
        }
    }

    // ===================================================================== stage files

    internal static class StageImpl
    {
        public static readonly string[] Themes = { "forest", "plains", "snow", "desert", "castle", "void" };
        private static readonly Regex ProdId = new Regex("^[1-3]-[1-5]$", RegexOptions.CultureInvariant);
        private static readonly Regex LaneId = new Regex("^[A-C]$", RegexOptions.CultureInvariant);

        public static ContentResult<StageSpec> Parse(string yaml, string file)
        {
            var res = new ContentResult<StageSpec>();
            var root = Yml.Root(yaml, file, res.Errors);
            if (root == null) return res;
            Yml.Schema(root, file, res.Errors);
            Yml.UnknownKeys(root, file, "", new[] { "schema", "id", "act", "index", "wall", "name", "theme", "generator", "map", "temple_hp", "time_limit_s", "groups" }, res.Errors);
            res.Value = Yml.To<StageSpec>(root, file, "", res.Errors);
            return res;
        }

        public static string Write(StageSpec s)
        {
            var sb = new StringBuilder();
            var inv = CultureInfo.InvariantCulture;
            sb.Append("schema: 1\n");
            sb.Append("id: \"").Append(s.Id).Append("\"\n");
            sb.Append("act: ").Append(s.Act.ToString(inv)).Append('\n');
            sb.Append("index: ").Append(s.Index.ToString(inv)).Append('\n');
            sb.Append("wall: ").Append(s.Wall ? "true" : "false").Append('\n');
            sb.Append("name: ").Append(Quote(s.Name)).Append('\n');
            sb.Append("theme: ").Append(s.Theme).Append('\n');
            if (s.Generator != null)
                sb.Append("generator: { version: \"").Append(s.Generator.Version).Append("\", seed: ").Append(s.Generator.Seed.ToString(inv))
                  .Append(", candidate: ").Append(s.Generator.Candidate.ToString(inv)).Append(", report: \"").Append(s.Generator.Report).Append("\" }\n");
            sb.Append("map:\n  rows:\n");
            foreach (var r in s.Map.Rows) sb.Append("    - \"").Append(r).Append("\"\n");
            sb.Append("  lanes:\n");
            foreach (var l in s.Map.Lanes)
            {
                sb.Append("    - id: ").Append(l.Id).Append("\n      cells: [");
                sb.Append(string.Join(",", l.Cells.Select(c => "[" + c[0].ToString(inv) + "," + c[1].ToString(inv) + "]")));
                sb.Append("]\n");
            }
            if (s.TempleHp.HasValue) sb.Append("temple_hp: ").Append(s.TempleHp.Value.ToString(inv)).Append('\n');
            if (s.TimeLimitS.HasValue) sb.Append("time_limit_s: ").Append(Yml.Fmt(s.TimeLimitS.Value)).Append('\n');
            sb.Append("groups:");
            if (s.Groups.Count == 0) sb.Append(" []");
            sb.Append('\n');
            foreach (var g in s.Groups)
                sb.Append("  - { at_s: ").Append(Yml.Fmt(g.AtS)).Append(", enemy: ").Append(g.Enemy).Append(", count: ").Append(g.Count.ToString(inv))
                  .Append(", interval_s: ").Append(Yml.Fmt(g.IntervalS)).Append(", lane: ").Append(g.Lane).Append(", level: ").Append(g.Level.ToString(inv)).Append(" }\n");
            return sb.ToString();
        }

        private static string Quote(string s) => "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        private static bool Ring(int c, int r) => c == 0 || r == 0 || c == 17 || r == 17;
        private static bool CornerBlock(int c, int r) => (c <= 1 || c >= 16) && (r <= 1 || r >= 16);

        public static List<ContentError> Validate(StageSpec s, RulesConfig rules, StageKind kind, string file)
        {
            var e = new List<ContentError>();
            void Err(string path, string code, string msg) => e.Add(new ContentError(file, path, code, msg));
            if (s == null) { Err("", "empty", "ステージが空です"); return e; }
            rules = rules ?? RulesConfig.CreateDefault();
            if (s.Schema != 1) Err("schema", "schema", "「schema: 1」が必要です");
            if (string.IsNullOrEmpty(s.Name)) Err("name", "name", "名前がありません");
            if (!Themes.Contains(s.Theme)) Err("theme", "theme", "theme は " + string.Join(" / ", Themes) + " のどれかです");
            var rows = s.Map?.Rows ?? new List<string>();
            bool gridOk = rows.Count == 18 && rows.All(r => r != null && r.Length == 18);
            if (!gridOk) { Err("map.rows", "grid_size", "地図は18文字×18行です"); return e; }
            int eCount = 0, eC = -1, eR = -1;
            var tCells = new List<(int c, int r)>();
            for (int r = 0; r < 18; r++)
                for (int c = 0; c < 18; c++)
                {
                    char ch = rows[r][c];
                    if (".#~=ET".IndexOf(ch) < 0) { Err("map.rows[" + r + "]", "bad_code", "使えない記号「" + ch + "」(" + c + "," + r + ")"); continue; }
                    if (ch == 'E') { eCount++; eC = c; eR = r; }
                    if (ch == 'T') tCells.Add((c, r));
                    bool keepOut = Ring(c, r) || CornerBlock(c, r);
                    if (keepOut)
                    {
                        bool ok = ch == '~' || (!CornerBlock(c, r) && Ring(c, r) && (ch == 'E' || ch == '='));
                        if (!ok) Err("map.rows[" + r + "]", "keep_out", "外周と四隅(2×2)は「~」(外周上の入口E・道=は可)です: (" + c + "," + r + ")");
                    }
                }
            if (eCount != 1) Err("map.rows", "entrance_count", "入口Eはちょうど1つです（" + eCount + "個）");
            else if (!Ring(eC, eR) || CornerBlock(eC, eR)) Err("map.rows", "entrance_place", "入口Eは四隅以外の外周に置きます");
            if (tCells.Count != 4) Err("map.rows", "temple_count", "神殿Tは2×2の1か所です");
            else
            {
                int c0 = tCells.Min(t => t.c), r0 = tCells.Min(t => t.r);
                bool square = tCells.All(t => t.c - c0 <= 1 && t.r - r0 <= 1);
                if (!square) Err("map.rows", "temple_shape", "神殿Tは2×2の正方形です");
                if (tCells.Any(t => Ring(t.c, t.r))) Err("map.rows", "temple_ring", "神殿Tは外周に置けません");
            }
            var lanes = s.Map.Lanes ?? new List<LaneSpec>();
            if (lanes.Count < 1 || lanes.Count > 3) Err("map.lanes", "lane_count", "道は1〜3本です");
            var onLane = new bool[18, 18];
            var ids = new HashSet<string>();
            for (int li = 0; li < lanes.Count; li++)
            {
                var l = lanes[li];
                string lp = "map.lanes[" + li + "]";
                if (l.Id == null || !LaneId.IsMatch(l.Id)) Err(lp + ".id", "lane_id", "道のidは A〜C です");
                else if (!ids.Add(l.Id)) Err(lp + ".id", "lane_dup", "道のidが重複しています: " + l.Id);
                var cells = l.Cells ?? new List<int[]>();
                if (cells.Count < 2) { Err(lp + ".cells", "lane_short", "道が短すぎます"); continue; }
                var seen = new HashSet<int>();
                for (int i = 0; i < cells.Count; i++)
                {
                    var cell = cells[i];
                    if (cell == null || cell.Length != 2 || cell[0] < 0 || cell[0] > 17 || cell[1] < 0 || cell[1] > 17) { Err(lp + ".cells[" + i + "]", "lane_cell", "マスの座標が盤の外です"); goto nextLane; }
                    char ch = rows[cell[1]][cell[0]];
                    if (i == 0 && ch != 'E') Err(lp + ".cells[0]", "lane_start", "道は入口Eから始まります");
                    if (i == cells.Count - 1 && ch != 'T') Err(lp + ".cells", "lane_end", "道は神殿Tで終わります");
                    if (i > 0 && i < cells.Count - 1 && ch != '=') Err(lp + ".cells[" + i + "]", "lane_walk", "道の途中は「=」のマスだけを通ります: (" + cell[0] + "," + cell[1] + ")");
                    if (!seen.Add(cell[1] * 18 + cell[0])) Err(lp + ".cells[" + i + "]", "lane_revisit", "道が同じマスを2回通っています");
                    if (i > 0)
                    {
                        var p = cells[i - 1];
                        if (p != null && p.Length == 2 && Math.Abs(p[0] - cell[0]) + Math.Abs(p[1] - cell[1]) != 1)
                            Err(lp + ".cells[" + i + "]", "lane_not_connected", "道は上下左右に1マスずつつながります");
                    }
                    onLane[cell[1], cell[0]] = true;
                }
            nextLane:;
            }
            for (int r = 0; r < 18; r++)
                for (int c = 0; c < 18; c++)
                    if (rows[r][c] == '=' && !onLane[r, c]) Err("map.rows[" + r + "]", "orphan_path", "どの道にも含まれない「=」があります: (" + c + "," + r + ")");
            if (s.TempleHp.HasValue && (s.TempleHp < 1 || s.TempleHp > 1000)) Err("temple_hp", "temple_hp", "temple_hp は 1〜1000 です");
            if (s.TimeLimitS.HasValue && (s.TimeLimitS <= 0 || s.TimeLimitS > 600)) Err("time_limit_s", "time_limit", "time_limit_s は 600 以下です");
            bool anyBoss = false, anyFlyer = false;
            for (int gi = 0; gi < s.Groups.Count; gi++)
            {
                var g = s.Groups[gi];
                string gp = "groups[" + gi + "]";
                if (g.Enemy == null || !rules.Enemies.TryGetValue(g.Enemy, out var a)) { Err(gp + ".enemy", "enemy_unknown", "知らない敵です: " + g.Enemy); continue; }
                anyBoss |= a.Boss;
                anyFlyer |= a.Flying;
                if (g.Count < 1 || g.Count > 60) Err(gp + ".count", "count", "count は 1〜60 です");
                if (g.Level < 1 || g.Level > 20) Err(gp + ".level", "level", "level は 1〜20 です");
                if (g.AtS < 0 || g.AtS > 480) Err(gp + ".at_s", "at_s", "at_s は 0〜480 です");
                if (g.IntervalS < 0 || g.IntervalS > 60) Err(gp + ".interval_s", "interval_s", "interval_s は 0〜60 です");
                if (g.Lane != "alternate" && !lanes.Any(l => l.Id == g.Lane)) Err(gp + ".lane", "lane_unknown", "道 " + g.Lane + " がありません");
            }
            if (kind == StageKind.Production)
            {
                if (s.Id == null || !ProdId.IsMatch(s.Id)) Err("id", "prod_id", "本番ステージのidは 1-1〜3-5 です");
                else
                {
                    int act = s.Id[0] - '0', idx = s.Id[2] - '0';
                    if (s.Act != act || s.Index != idx) Err("act", "act_index", "act / index が id と一致しません");
                    if (s.Wall != (idx == 5)) Err("wall", "wall", "各幕の5番目だけが壁（wall: true）です");
                    int n = lanes.Count;
                    if (act == 1 && n != 1) Err("map.lanes", "act_lanes", "第1幕の道は1本です");
                    if (act == 2 && idx == 1 && n != 1) Err("map.lanes", "act_lanes", "2-1 の道は1本です");
                    if (act == 2 && idx > 1 && n != 2) Err("map.lanes", "act_lanes", "第2幕（2-2以降）の道は2本です");
                    if (act == 3 && (n < 2 || n > 3)) Err("map.lanes", "act_lanes", "第3幕の道は2〜3本です");
                    if (anyFlyer && act != 3) Err("groups", "flyers_act", "飛ぶ敵は第3幕だけです");
                    if (s.Wall && !anyBoss) Err("groups", "wall_boss", "壁のステージにはボスが必要です");
                }
                if (s.Groups.Count == 0) Err("groups", "no_groups", "敵の出現グループがありません");
            }
            return e;
        }
    }

    // ===================================================================== student folder

    internal static class StudentImpl
    {
        public static readonly Regex IdRe = new Regex("^[a-z][a-z0-9_]{1,19}$", RegexOptions.CultureInvariant);
        public static readonly Regex ParamRe = new Regex("^[a-z][a-z0-9_]{0,23}$", RegexOptions.CultureInvariant);
        public static readonly string[] ParamTypes = { "cells", "power", "percent", "seconds", "count", "degrees", "number" };
        public static readonly string[] Hooks = { "on_wave_start", "on_attack", "on_skill", "on_hurt", "on_kill", "on_down", "on_revive", "on_timer" };
        public static readonly string[] PreviewShapes = { "circle", "self_circle", "line", "cone", "none" };

        public static (decimal min, decimal max) ParamRange(string type)
        {
            switch (type)
            {
                case "cells": return (0.25m, 12m);
                case "power": return (1m, 1000m);
                case "percent": return (1m, 100m);
                case "seconds": return (0.05m, 30m);
                case "count": return (1m, 25m);
                case "degrees": return (0m, 359m);
                default: return (-1000m, 1000m);
            }
        }

        private static string Read(string path) => File.Exists(path) ? File.ReadAllText(path, new UTF8Encoding(false)) : null;

        public static ContentResult<StudentContent> Load(string dir)
        {
            var res = new ContentResult<StudentContent>();
            var c = new StudentContent { Dir = dir, Id = Path.GetFileName(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) };
            res.Value = c;
            var e = res.Errors;
            // student.yaml
            var sy = Read(Path.Combine(dir, "student.yaml"));
            if (sy == null) e.Add(new ContentError("student.yaml", "", "missing", "student.yaml がありません"));
            else
            {
                var o = Yml.Root(sy, "student.yaml", e);
                if (o != null)
                {
                    Yml.Schema(o, "student.yaml", e);
                    Yml.UnknownKeys(o, "student.yaml", "", new[] { "schema", "id", "avatar" }, e);
                    var av = o["avatar"] as JObject;
                    c.Student = new StudentInfo
                    {
                        Schema = 1, Id = Yml.Str(o["id"]) ?? "",
                        AvatarSource = Yml.Str(av?["source"]) ?? "none", VroidHubModelId = Yml.Str(av?["vroid_hub_model_id"]), AvatarFile = Yml.Str(av?["file"]),
                    };
                    // REQ-0018: the avatar's pose on the piece (prism walls)
                    var poseErrors = AvatarPose.Parse(av?["pose"], out var pose);
                    foreach (var msg in poseErrors)
                        e.Add(new ContentError("student.yaml", "avatar.pose", "pose", msg, YamlJson.LineOf(av?["pose"])));
                    c.Student.Pose = pose;
                }
            }
            // unit
            var uy = Read(Path.Combine(dir, "unit", "unit.yaml"));
            if (uy == null) e.Add(new ContentError("unit/unit.yaml", "", "missing", "unit/unit.yaml がありません"));
            else c.Unit = ParseUnit(uy, "unit/unit.yaml", e);
            c.SkillLua = Read(Path.Combine(dir, "unit", "skill.lua"));
            c.UnitCard = Read(Path.Combine(dir, "unit", "card.md"));
            // item (optional folder)
            var iy = Read(Path.Combine(dir, "item", "item.yaml"));
            if (iy != null) c.Item = ParseItem(iy, "item/item.yaml", e);
            c.ItemLua = Read(Path.Combine(dir, "item", "item.lua"));
            c.ItemCard = Read(Path.Combine(dir, "item", "card.md"));
            // tests
            var td = Path.Combine(dir, "tests");
            if (Directory.Exists(td))
                foreach (var f in Directory.GetFiles(td, "*.lua").OrderBy(x => x, StringComparer.Ordinal))
                    c.Tests[Path.GetFileName(f)] = File.ReadAllText(f, new UTF8Encoding(false));
            return res;
        }

        private static List<ParamDef> ParseParams(JToken t, string file, string path, List<ContentError> e)
        {
            var list = new List<ParamDef>();
            if (t == null || t.Type == JTokenType.Null) return list;
            if (!(t is JObject o)) { e.Add(new ContentError(file, path, "params", "params は「名前: { type: …, value: … }」の形です", YamlJson.LineOf(t))); return list; }
            foreach (var p in o.Properties())
            {
                var po = p.Value as JObject;
                var pd = new ParamDef { Name = p.Name, Type = Yml.Str(po?["type"]) ?? "" };
                if (po == null || !Yml.TryDecimal(po["value"], out var v))
                    e.Add(new ContentError(file, Yml.Join(path, p.Name), "param_value", "パラメータ「" + p.Name + "」の value は数です", YamlJson.LineOf(p.Value)));
                else pd.Value = v;
                if (po != null) Yml.UnknownKeys(po, file, Yml.Join(path, p.Name), new[] { "type", "value" }, e);
                list.Add(pd);
            }
            return list;
        }

        private static StatBlock ParseStats(JToken t, string file, string path, List<ContentError> e, bool partial)
        {
            var sb = new StatBlock();
            if (!(t is JObject o)) { if (!partial) e.Add(new ContentError(file, path, "stats", "stats がありません")); return sb; }
            Yml.UnknownKeys(o, file, path, StatBlock.Keys, e);
            foreach (var k in StatBlock.Keys)
            {
                var v = o[k];
                if (v == null) { if (!partial) e.Add(new ContentError(file, Yml.Join(path, k), "stat_missing", "ステータス「" + k + "」がありません")); continue; }
                if (v.Type != JTokenType.Integer) { e.Add(new ContentError(file, Yml.Join(path, k), "stat_type", "ステータスは整数です", YamlJson.LineOf(v))); continue; }
                int n = (int)v.Value<long>();
                switch (k) { case "hp": sb.Hp = n; break; case "atk": sb.Atk = n; break; case "range": sb.Range = n; break; default: sb.Speed = n; break; }
            }
            return sb;
        }

        public static UnitFile ParseUnit(string yaml, string file, List<ContentError> e)
        {
            var o = Yml.Root(yaml, file, e);
            if (o == null) return null;
            Yml.Schema(o, file, e);
            Yml.UnknownKeys(o, file, "", new[] { "schema", "name", "stats", "skill" }, e);
            var u = new UnitFile { Name = Yml.Str(o["name"]) ?? "", Stats = ParseStats(o["stats"], file, "stats", e, false) };
            if (!(o["skill"] is JObject sk)) { e.Add(new ContentError(file, "skill", "skill", "skill がありません")); return u; }
            Yml.UnknownKeys(sk, file, "skill", new[] { "name", "trigger", "params", "preview" }, e);
            u.SkillName = Yml.Str(sk["name"]) ?? "";
            if (sk["trigger"] is JObject tr) u.Trigger = Yml.To<TriggerSpec>(tr, file, "skill.trigger", e) ?? new TriggerSpec();
            u.Params = ParseParams(sk["params"], file, "skill.params", e);
            if (sk["preview"] is JObject pv) u.Preview = Yml.To<PreviewSpec>(pv, file, "skill.preview", e);
            return u;
        }

        public static ItemFile ParseItem(string yaml, string file, List<ContentError> e)
        {
            var o = Yml.Root(yaml, file, e);
            if (o == null) return null;
            Yml.Schema(o, file, e);
            Yml.UnknownKeys(o, file, "", new[] { "schema", "name", "stats", "hooks", "timer_sec", "params" }, e);
            var it = new ItemFile { Name = Yml.Str(o["name"]) ?? "", Stats = ParseStats(o["stats"], file, "stats", e, true) };
            if (o["hooks"] is JArray hs) foreach (var h in hs) it.Hooks.Add(Yml.Str(h) ?? "");
            else if (o["hooks"] != null && o["hooks"].Type != JTokenType.Null) e.Add(new ContentError(file, "hooks", "hooks", "hooks は [on_attack, …] の形のリストです"));
            var ts = o["timer_sec"];
            if (ts != null && ts.Type != JTokenType.Null)
            {
                if (ts.Type != JTokenType.Integer) e.Add(new ContentError(file, "timer_sec", "timer_type", "timer_sec は整数（秒）です", YamlJson.LineOf(ts)));
                else it.TimerSec = (int)ts.Value<long>();
            }
            it.Params = ParseParams(o["params"], file, "params", e);
            return it;
        }

        public static List<ContentError> Validate(StudentContent c, RulesConfig rules)
        {
            rules = rules ?? RulesConfig.CreateDefault();
            var e = new List<ContentError>();
            void Err(string f, string path, string code, string msg) => e.Add(new ContentError(f, path, code, msg));
            if (!IdRe.IsMatch(c.Id ?? "")) Err("", "", "student_id", "フォルダ名（生徒ID）は英小文字で始まる2〜20文字の英小文字・数字・_ です");
            if (c.Student != null)
            {
                if (c.Student.Id != c.Id) Err("student.yaml", "id", "id_mismatch", "student.yaml の id がフォルダ名と違います");
                switch (c.Student.AvatarSource)
                {
                    case "vroid_hub": if (string.IsNullOrEmpty(c.Student.VroidHubModelId)) Err("student.yaml", "avatar.vroid_hub_model_id", "avatar", "VRoid Hub のモデルIDがありません"); break;
                    case "vrm_file":
                        if (string.IsNullOrEmpty(c.Student.AvatarFile) || !File.Exists(Path.Combine(c.Dir, c.Student.AvatarFile)))
                            Err("student.yaml", "avatar.file", "avatar", "VRMファイルが見つかりません");
                        break;
                    case "vrm_private": break;   // REQ-0014: the VRM is held by the teacher (server state), nothing in the repo
                    case "none": break;
                    default: Err("student.yaml", "avatar.source", "avatar", "avatar.source は vroid_hub / vrm_private / vrm_file / none です"); break;
                }
            }
            var u = c.Unit;
            if (u != null)
            {
                const string f = "unit/unit.yaml";
                int nl = Yml.CharCount(u.Name);
                if (nl < 1 || nl > 20) Err(f, "name", "name_len", "ユニット名は1〜20文字です");
                var st = u.Stats;
                foreach (var k in StatBlock.Keys)
                {
                    int v = st.Get(k);
                    if (v < rules.StatBaseMin || v > rules.StatBaseMax) Err(f, "stats." + k, "stat_range", "ステータス「" + k + "」は " + rules.StatBaseMin + "〜" + rules.StatBaseMax + " です");
                }
                int sum = st.Hp + st.Atk + st.Range + st.Speed;
                if (sum != rules.StatBudget) Err(f, "stats", "stat_budget", "ステータスの合計は " + rules.StatBudget + " ちょうどにします（いま " + sum + "）");
                int sl = Yml.CharCount(u.SkillName);
                if (sl < 1 || sl > 16) Err(f, "skill.name", "skill_name_len", "スキル名は1〜16文字です");
                ValidateTrigger(u.Trigger, f, e);
                ValidateParams(u.Params, f, "skill.params", e);
                if (u.Preview != null) ValidatePreview(u.Preview, f, e);
                if (c.SkillLua == null) Err("unit/skill.lua", "", "missing", "unit/skill.lua がありません");
                else if (Encoding.UTF8.GetByteCount(c.SkillLua) > rules.Lua.SourceMaxBytes) Err("unit/skill.lua", "", "lua_size", "スクリプトが大きすぎます（16KBまで）");
                if (c.UnitCard == null) Err("unit/card.md", "", "missing", "unit/card.md がありません");
            }
            var it = c.Item;
            if (it != null)
            {
                const string f = "item/item.yaml";
                int nl = Yml.CharCount(it.Name);
                if (nl < 1 || nl > 16) Err(f, "name", "name_len", "アイテム名は1〜16文字です");
                int pos = 0;
                foreach (var k in StatBlock.Keys)
                {
                    int v = it.Stats.Get(k);
                    if (v < rules.ItemCaps.StatDeltaMin || v > rules.ItemCaps.StatDeltaMax) Err(f, "stats." + k, "delta_range", "アイテムのステータス変化は " + rules.ItemCaps.StatDeltaMin + "〜+" + rules.ItemCaps.StatDeltaMax + " です");
                    if (v > 0) pos += v;
                }
                if (pos > rules.ItemCaps.StatPositiveSumMax) Err(f, "stats", "delta_sum", "プラスの合計は " + rules.ItemCaps.StatPositiveSumMax + " までです");
                var seen = new HashSet<string>();
                foreach (var h in it.Hooks)
                {
                    if (!Hooks.Contains(h)) Err(f, "hooks", "hook_unknown", "知らないフックです: " + h);
                    if (!seen.Add(h)) Err(f, "hooks", "hook_dup", "フックが重複しています: " + h);
                }
                bool timer = it.Hooks.Contains("on_timer");
                if (timer && (it.TimerSec < 1 || it.TimerSec > 30)) Err(f, "timer_sec", "timer", "on_timer を使うときは timer_sec を 1〜30 で書きます");
                if (!timer && it.TimerSec != 0) Err(f, "timer_sec", "timer", "timer_sec は on_timer を使うときだけ書きます");
                ValidateParams(it.Params, f, "params", e);
                if (it.Hooks.Count > 0 && c.ItemLua == null) Err("item/item.lua", "", "missing", "フックがあるのに item/item.lua がありません");
                if (c.ItemLua != null && Encoding.UTF8.GetByteCount(c.ItemLua) > rules.Lua.SourceMaxBytes) Err("item/item.lua", "", "lua_size", "スクリプトが大きすぎます（16KBまで）");
                if (c.ItemCard == null) Err("item/card.md", "", "missing", "item/card.md がありません");
            }
            if (c.Tests.Count == 0) Err("tests", "", "tests_missing", "tests/ に test_*.lua がありません");
            foreach (var t in c.Tests.Keys)
                if (!t.StartsWith("test_", StringComparison.Ordinal)) Err("tests/" + t, "", "test_name", "テストファイル名は test_ で始めます");
            LuaChecks(c, e);
            return e;
        }

        private static void LuaChecks(StudentContent c, List<ContentError> e)
        {
            if (c.SkillLua != null)
            {
                var r = LuaCheck.Check(c.SkillLua, "unit/skill.lua", "skill");
                if (!r.Ok) e.Add(new ContentError("unit/skill.lua", "", "lua_error", r.Message, r.Line > 0 ? r.Line : (int?)null));
                else if (!r.Functions.Contains("cast")) e.Add(new ContentError("unit/skill.lua", "", "no_cast", "function cast(me) がありません"));
            }
            if (c.Item != null && c.ItemLua != null)
            {
                var r = LuaCheck.Check(c.ItemLua, "item/item.lua", "item");
                if (!r.Ok) e.Add(new ContentError("item/item.lua", "", "lua_error", r.Message, r.Line > 0 ? r.Line : (int?)null));
                else
                {
                    var defined = r.Functions.Where(fn => Hooks.Contains(fn)).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    var listed = c.Item.Hooks.OrderBy(x => x, StringComparer.Ordinal).ToList();
                    if (!defined.SequenceEqual(listed))
                        e.Add(new ContentError("item/item.yaml", "hooks", "hooks_mismatch", "hooks（" + string.Join(", ", listed) + "）と item.lua のフック関数（" + string.Join(", ", defined) + "）が一致しません"));
                }
            }
            foreach (var kv in c.Tests)
            {
                var r = LuaCheck.Check(kv.Value, "tests/" + kv.Key, "test");
                if (!r.Ok) e.Add(new ContentError("tests/" + kv.Key, "", "lua_error", r.Message, r.Line > 0 ? r.Line : (int?)null));
            }
        }

        private static void ValidateTrigger(TriggerSpec t, string f, List<ContentError> e)
        {
            var kinds = new List<string>(TriggerKinds.All);
            foreach (var x in LibraryRegistry.Default.Triggers) if (!kinds.Contains(x.Name)) kinds.Add(x.Name);
            if (!kinds.Contains(t.Kind ?? "")) { e.Add(new ContentError(f, "skill.trigger.kind", "trigger_kind", "trigger.kind は " + string.Join(" / ", kinds) + " のどれかです")); return; }
            if (t.Kind == TriggerKinds.EnemiesAtLeast && (t.Count == null || t.Count < 2 || t.Count > 10)) e.Add(new ContentError(f, "skill.trigger.count", "trigger_count", "enemies_at_least の count は 2〜10 です"));
            if (t.Kind == TriggerKinds.AllyHurt && (t.Pct == null || t.Pct < 10 || t.Pct > 99)) e.Add(new ContentError(f, "skill.trigger.pct", "trigger_pct", "ally_hurt の pct は 10〜99 です"));
            if (t.Range.HasValue && (t.Range < 0.25m || t.Range > 12m)) e.Add(new ContentError(f, "skill.trigger.range", "trigger_range", "trigger.range は 0.25〜12 マスです"));
        }

        private static void ValidateParams(List<ParamDef> ps, string f, string path, List<ContentError> e)
        {
            foreach (var p in ps)
            {
                string pp = Yml.Join(path, p.Name);
                if (!ParamRe.IsMatch(p.Name)) e.Add(new ContentError(f, pp, "param_name", "パラメータ名は英小文字で始まる24文字以内の英小文字・数字・_ です"));
                if (!ParamTypes.Contains(p.Type)) { e.Add(new ContentError(f, pp + ".type", "param_type", "type は " + string.Join(" / ", ParamTypes) + " のどれかです")); continue; }
                var (min, max) = ParamRange(p.Type);
                if (p.Value < min || p.Value > max) e.Add(new ContentError(f, pp + ".value", "param_range", "「" + p.Name + "」(" + p.Type + ") は " + Yml.Fmt(min) + "〜" + Yml.Fmt(max) + " です"));
                if (Yml.Decimals(p.Value) > 2) e.Add(new ContentError(f, pp + ".value", "param_decimals", "小数は2桁までです"));
                if ((p.Type == "count" || p.Type == "degrees" || p.Type == "power" || p.Type == "percent") && p.Value != Math.Floor(p.Value))
                    e.Add(new ContentError(f, pp + ".value", "param_integer", "「" + p.Name + "」は整数です"));
            }
        }

        private static void ValidatePreview(PreviewSpec p, string f, List<ContentError> e)
        {
            if (!PreviewShapes.Contains(p.Shape ?? "")) { e.Add(new ContentError(f, "skill.preview.shape", "preview_shape", "preview.shape は " + string.Join(" / ", PreviewShapes) + " のどれかです")); return; }
            bool needR = p.Shape == "circle" || p.Shape == "self_circle" || p.Shape == "cone";
            if (needR && (p.Radius == null || p.Radius <= 0 || p.Radius > 12)) e.Add(new ContentError(f, "skill.preview.radius", "preview_radius", "preview.radius（マス）が必要です"));
            if (p.Shape == "line" && (p.Length == null || p.Length <= 0 || p.Length > 12)) e.Add(new ContentError(f, "skill.preview.length", "preview_length", "preview.length（マス）が必要です"));
            if (p.Shape == "cone" && (p.Angle == null || p.Angle < 10 || p.Angle > 180)) e.Add(new ContentError(f, "skill.preview.angle", "preview_angle", "preview.angle は 10〜180 です"));
        }

        public static Dictionary<string, decimal> ParamDict(List<ParamDef> ps)
        {
            var d = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var p in ps) d[p.Name] = p.Value;
            return d;
        }

        public static UnitSpec ToUnitSpec(StudentContent c, string nickname, string revision, int cooldownTicks, IList<string> equipped)
        {
            var u = c.Unit ?? throw new InvalidOperationException("student has no unit");
            return new UnitSpec
            {
                Id = c.Id, Nickname = nickname ?? "", Name = u.Name, Revision = revision ?? "", DefaultUnit = false,
                Stats = new StatBlock(u.Stats.Hp, u.Stats.Atk, u.Stats.Range, u.Stats.Speed),
                Equipped = equipped != null ? new List<string>(equipped) : new List<string>(),
                Skill = new SkillSpec
                {
                    Name = u.SkillName, Trigger = u.Trigger ?? new TriggerSpec(), CooldownTicks = cooldownTicks,
                    Params = ParamDict(u.Params), Lua = c.SkillLua ?? "", Preview = u.Preview,
                },
            };
        }

        public static ItemSpec ToItemSpec(StudentContent c, string authorNickname, string revision)
        {
            var it = c.Item ?? throw new InvalidOperationException("student has no item");
            return new ItemSpec
            {
                Id = c.Id, AuthorNickname = authorNickname ?? "", Name = it.Name, Revision = revision ?? "",
                Stats = new StatBlock(it.Stats.Hp, it.Stats.Atk, it.Stats.Range, it.Stats.Speed),
                Hooks = new List<string>(it.Hooks), TimerSec = it.TimerSec, Params = ParamDict(it.Params), Lua = c.ItemLua ?? "",
            };
        }

        /// <summary>見習い (10-game-rules §4): 5/5/5/5, damage{power=200} on most_advanced, cooldown level 5.</summary>
        public const string DefaultSkillLua = "-- 見習いの一撃: いちばん進んだ敵に攻撃力の P.power % のダメージ\nfunction cast(me)\n  local t = me:first(\"most_advanced\")\n  if t then me:damage(t, { power = P.power }) end\nend\n";

        public static UnitSpec DefaultUnit(string studentId, string nickname, int cooldownTicks) => new UnitSpec
        {
            Id = studentId, Nickname = nickname ?? "", Name = "見習い", Revision = "default", DefaultUnit = true,
            Stats = new StatBlock(5, 5, 5, 5),
            Skill = new SkillSpec
            {
                Name = "見習いの一撃", Trigger = new TriggerSpec { Kind = TriggerKinds.EnemyInRange }, CooldownTicks = cooldownTicks,
                Params = new Dictionary<string, decimal> { ["power"] = 200 }, Lua = DefaultSkillLua,
            },
        };
    }

    // ===================================================================== card templates

    internal static class CardImpl
    {
        private static readonly Regex Ph = new Regex(@"\{\{\s*([^{}\s]+)\s*\}\}", RegexOptions.CultureInvariant);

        public static CardRenderResult Render(string template, CardContext ctx)
        {
            var res = new CardRenderResult();
            var reg = ctx.Registry ?? LibraryRegistry.Default;
            res.Text = Ph.Replace(template ?? "", m =>
            {
                var key = m.Groups[1].Value;
                var v = Resolve(key, ctx, reg, res);
                if (v == null) { res.Unresolved.Add(key); return m.Value; }
                return v;
            });
            return res;
        }

        private static string Resolve(string key, CardContext c, LibraryRegistry reg, CardRenderResult res)
        {
            var inv = CultureInfo.InvariantCulture;
            int dot = key.IndexOf('.');
            string head = dot < 0 ? key : key.Substring(0, dot), tail = dot < 0 ? "" : key.Substring(dot + 1);
            switch (head)
            {
                case "P":
                    if (!res.UsedParams.Contains(tail)) res.UsedParams.Add(tail);
                    return c.Params != null && c.Params.TryGetValue(tail, out var pv) ? Yml.Fmt(pv) : null;
                case "stat":
                    if (!StatBlock.Keys.Contains(tail)) return null;
                    int sv = c.Stats.Get(tail);
                    return c.IsItem ? (sv > 0 ? "+" + sv.ToString(inv) : sv.ToString(inv)) : sv.ToString(inv);
                case "value":
                {
                    if (c.IsItem || !StatBlock.Keys.Contains(tail)) return null;
                    var r = c.Rules;
                    int p = c.Stats.Get(tail);
                    switch (tail)
                    {
                        case "hp": return r.StatFormula.Hp.Eval(p).ToString(inv);
                        case "atk": return r.StatFormula.Atk.Eval(p).ToString(inv);
                        case "range": return Yml.Fmt(Units.LuToCells(r.StatFormula.Range.Eval(p))) + "マス";
                        default: return Yml.Fmt(Units.TicksToSeconds(Math.Max(1, r.StatFormula.Speed.Eval(p)))) + "秒";
                    }
                }
                case "cooldown":
                    if (tail.Length > 0) return null;
                    if (c.CooldownLevel == null) return "未投票";
                    return "クールダウン Lv." + c.CooldownLevel.Value.ToString(inv) + (c.CooldownProvisional ? "（仮）" : "");
                case "price":
                    if (tail.Length > 0) return null;
                    return c.PriceGold == null ? "未投票" : c.PriceGold.Value.ToString(inv) + "G";
                case "author": return tail.Length == 0 ? c.Author : null;
                case "timer": return tail.Length == 0 ? c.TimerSec.ToString(inv) : null;
                case "unit": return tail == "name" ? c.UnitName : null;
                case "skill": return tail == "name" ? c.SkillName : null;
                case "item": return tail == "name" ? c.ItemName : null;
                case "effect": return reg?.JaName("effect", tail);
                case "shape": return reg?.JaName("shape", tail);
                case "selector": return reg?.JaName("selector", tail);
                case "trigger": return reg?.JaName("trigger", tail);
                default: return null;
            }
        }
    }

    // ===================================================================== public test environment

    internal static class TestEnvImpl
    {
        public static ContentResult<TestEnvironment> Load(string contentRoot)
        {
            var res = new ContentResult<TestEnvironment> { Value = new TestEnvironment() };
            var env = res.Value;
            var rulesPath = Path.Combine(contentRoot, "rules", "rules.yaml");
            if (File.Exists(rulesPath))
            {
                var r = RulesYaml.Load(rulesPath);
                res.Errors.AddRange(r.Errors);
                env.Rules = r.Value.Sim;
            }
            var trPath = Path.Combine(contentRoot, "test", "test_rules.yaml");
            int walkingPct = 80;
            if (File.Exists(trPath))
            {
                var o = Yml.Root(File.ReadAllText(trPath), "test/test_rules.yaml", res.Errors);
                if (o != null)
                {
                    if (Yml.TryDecimal(o["cooldown_seconds_all_levels"], out var cd)) env.CooldownTicks = Units.SecondsToTicks(cd);
                    if (o["walking_hp_pct"] != null && o["walking_hp_pct"].Type == JTokenType.Integer) walkingPct = (int)o["walking_hp_pct"].Value<long>();
                    // walking copies of the archetypes with ×0.8 HP (30-content-format §3)
                    foreach (var kv in env.Rules.Enemies.ToList())
                    {
                        var copy = kv.Value.Clone();
                        copy.Hp = Math.Max(1, copy.Hp * walkingPct / 100);
                        env.Rules.Enemies[kv.Key] = copy;
                    }
                    if (o["test_enemies"] is JObject te)
                        foreach (var p in te.Properties())
                        {
                            var a = Yml.To<EnemyArchetype>(p.Value, "test/test_rules.yaml", "test_enemies." + p.Name, res.Errors);
                            if (a != null) env.Rules.Enemies[p.Name] = a;
                        }
                }
            }
            if (!env.Rules.Enemies.ContainsKey("dummy"))
                env.Rules.Enemies["dummy"] = new EnemyArchetype { Ja = "かかし", Hp = 10000, Speed = 0, Range = 0, Atk = 0, IntervalS = 1, HitRadius = 250, Stops = true };
            if (!env.Rules.Enemies.ContainsKey("dummy_boss"))
                env.Rules.Enemies["dummy_boss"] = new EnemyArchetype { Ja = "大かかし", Hp = 30000, Speed = 0, Range = 0, Atk = 0, IntervalS = 1, HitRadius = 600, Stops = true, Boss = true };
            var mapsDir = Path.Combine(contentRoot, "test", "maps");
            if (Directory.Exists(mapsDir))
                foreach (var f in Directory.GetFiles(mapsDir, "*.yaml").OrderBy(x => x, StringComparer.Ordinal))
                {
                    var s = StageYaml.Load(f);
                    res.Errors.AddRange(s.Errors);
                    if (s.Value != null) env.Maps[Path.GetFileNameWithoutExtension(f)] = s.Value;
                }
            var alliesDir = Path.Combine(contentRoot, "test", "allies");
            if (Directory.Exists(alliesDir))
                foreach (var d in Directory.GetDirectories(alliesDir).OrderBy(x => x, StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(d);
                    var errs = new List<ContentError>();
                    var uy = Path.Combine(d, "unit", "unit.yaml");
                    if (!File.Exists(uy)) continue;
                    var uf = StudentImpl.ParseUnit(File.ReadAllText(uy), "test/allies/" + name + "/unit/unit.yaml", errs);
                    res.Errors.AddRange(errs);
                    if (uf == null) continue;
                    var sc = new StudentContent { Id = name, Unit = uf, SkillLua = File.Exists(Path.Combine(d, "unit", "skill.lua")) ? File.ReadAllText(Path.Combine(d, "unit", "skill.lua")) : "" };
                    env.Allies[name] = StudentImpl.ToUnitSpec(sc, name, "test", env.CooldownTicks, null);
                }
            return res;
        }

        public static TestReport RunStudent(string studentDir, string contentRoot, TestRunOptions options)
        {
            var sc = StudentFolder.Load(studentDir);
            var envr = Load(contentRoot);
            var c = sc.Value;
            if (c.Unit == null)
            {
                var rep = new TestReport { Student = c.Id };
                foreach (var err in sc.Errors) rep.Problems.Add(err.ToString());
                if (rep.Problems.Count == 0) rep.Problems.Add("unit/unit.yaml がありません");
                return rep;
            }
            var input = new StudentTestInput
            {
                StudentId = c.Id,
                Unit = StudentImpl.ToUnitSpec(c, c.Id, "local", envr.Value.CooldownTicks, null),
                Item = c.Item != null ? StudentImpl.ToItemSpec(c, c.Id, "local") : null,
            };
            foreach (var kv in c.Tests) input.TestFiles[kv.Key] = kv.Value;
            var report = StudentTestRunner.Run(envr.Value, input, options);
            foreach (var err in sc.Errors) report.Problems.Add(err.ToString());
            return report;
        }
    }
}
