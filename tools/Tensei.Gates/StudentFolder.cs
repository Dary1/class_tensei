using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Tensei.Gates;

public static class Yaml
{
    public static YamlMappingNode? Map(YamlMappingNode m, string key) =>
        m.Children.TryGetValue(new YamlScalarNode(key), out var n) ? n as YamlMappingNode : null;
    public static string? Scalar(YamlMappingNode m, string key) =>
        m.Children.TryGetValue(new YamlScalarNode(key), out var n) && n is YamlScalarNode s ? s.Value : null;
    public static YamlNode? Node(YamlMappingNode m, string key) =>
        m.Children.TryGetValue(new YamlScalarNode(key), out var n) ? n : null;
    public static int Line(YamlNode n) => (int)n.Start.Line;
}

public sealed record Param(string Name, string Type, decimal Value, int Line);

public sealed class UnitData
{
    public string Name = "";
    public Dictionary<string, int> Stats = new();
    public string SkillName = "";
    public string TriggerKind = "enemy_in_range";
    public List<Param> Params = new();
}

public sealed class ItemData
{
    public string Name = "";
    public Dictionary<string, int> Stats = new();
    public List<string> Hooks = new();
    public int? TimerSec;
    public List<Param> Params = new();
}

/// <summary>Loads and validates one student folder (30-content-format §2, schema 1) for gate 1, and exposes the
/// parsed data for gates 3 and 4. Errors carry file + line, messages in Japanese for students.</summary>
public sealed class StudentFolder
{
    public static readonly Regex ParamName = new("^[a-z][a-z0-9_]{0,23}$", RegexOptions.CultureInvariant);
    static readonly Dictionary<string, (decimal Min, decimal Max, string Ja)> ParamTypes = new()
    {
        ["cells"] = (0.25m, 12m, "マス"), ["power"] = (1m, 1000m, "威力%"), ["percent"] = (1m, 100m, "%"),
        ["seconds"] = (0.05m, 30m, "秒"), ["count"] = (1m, 25m, "数"), ["degrees"] = (0m, 359m, "度"),
        ["number"] = (-1000m, 1000m, "数値"),
    };
    static readonly HashSet<string> IntegerTypes = new() { "count", "degrees", "power", "percent" };

    public string Dir { get; }
    public string Id { get; }
    public UnitData? Unit { get; private set; }
    public ItemData? Item { get; private set; }
    public string? SkillLua { get; private set; }
    public string? ItemLua { get; private set; }
    public string? UnitCard { get; private set; }
    public string? ItemCard { get; private set; }
    public List<(string Rel, string Source)> Tests { get; } = new();
    readonly GateResult r;
    readonly GateRules rules;
    readonly Catalogue cat;

    StudentFolder(string dir, string id, GateResult result, GateRules rules, Catalogue cat)
    {
        Dir = dir; Id = id; r = result; this.rules = rules; this.cat = cat;
    }

    string Rel(string sub) => $"content/students/{Id}/{sub}";

    /// <summary>Loads everything; every problem is added to <paramref name="result"/>.</summary>
    public static StudentFolder Load(string repoRoot, string id, GateResult result, GateRules rules, Catalogue cat)
    {
        var dir = Path.Combine(repoRoot, "content", "students", id);
        var f = new StudentFolder(dir, id, result, rules, cat);
        if (!Directory.Exists(dir))
        {
            result.Error($"content/students/{id}/", 0, "自分のフォルダがありません。");
            return f;
        }
        f.CheckLayout();
        f.LoadStudentYaml();
        f.Unit = f.LoadUnit();
        f.Item = f.LoadItem();
        f.SkillLua = f.ReadText("unit/skill.lua", required: true);
        f.ItemLua = f.ReadText("item/item.lua", required: false);
        f.UnitCard = f.ReadText("unit/card.md", required: true);
        f.ItemCard = f.ReadText("item/card.md", required: true);
        var testDir = Path.Combine(dir, "tests");
        if (Directory.Exists(testDir))
            foreach (var p in Directory.GetFiles(testDir, "*.lua").OrderBy(x => x, StringComparer.Ordinal))
                f.Tests.Add(($"tests/{Path.GetFileName(p)}", File.ReadAllText(p, Encoding.UTF8)));
        return f;
    }

    static readonly Regex[] AllowedFiles =
    {
        new("^student\\.yaml$"), new("^unit/(unit\\.yaml|skill\\.lua|card\\.md)$"),
        new("^item/(item\\.yaml|item\\.lua|card\\.md)$"), new("^tests/test_[a-z0-9_]+\\.lua$"),
        new("^avatar/[A-Za-z0-9_.-]+\\.vrm$"), new("^art/(front|back|left|right)\\.png$"),
    };

    void CheckLayout()
    {
        foreach (var p in Directory.GetFiles(Dir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(Dir, p).Replace('\\', '/');
            if (!AllowedFiles.Any(rx => rx.IsMatch(rel)))
                r.Warn(Rel(rel), 0, "決まった場所以外のファイルです（ゲームでは使われません）。テストは tests/test_〜.lua という名前にしてください。");
        }
    }

    string? ReadText(string sub, bool required)
    {
        var p = Path.Combine(Dir, sub);
        if (!File.Exists(p))
        {
            if (required) r.Error(Rel(sub), 0, "ファイルがありません。");
            return null;
        }
        var bytes = File.ReadAllBytes(p);
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            if (text.Length > 0 && text[0] == '﻿') text = text[1..];
            if (sub.EndsWith(".lua", StringComparison.Ordinal) && bytes.Length > rules.LuaSourceMaxBytes)
                r.Error(Rel(sub), 0, $"Luaファイルが大きすぎます（{bytes.Length}バイト、上限{rules.LuaSourceMaxBytes}バイト）。");
            return text.Replace("\r\n", "\n");
        }
        catch (DecoderFallbackException)
        {
            r.Error(Rel(sub), 0, "文字コードがUTF-8ではありません。UTF-8で保存してください。");
            return null;
        }
    }

    YamlMappingNode? ReadYaml(string sub, bool required)
    {
        var text = ReadText(sub, required);
        if (text == null) return null;
        try
        {
            var ys = new YamlStream();
            ys.Load(new StringReader(text));
            if (ys.Documents.Count != 1 || ys.Documents[0].RootNode is not YamlMappingNode m)
            {
                r.Error(Rel(sub), 0, "YAMLの形が正しくありません（「キー: 値」の形にしてください）。");
                return null;
            }
            var schema = Yaml.Scalar(m, "schema");
            if (schema != "1") r.Error(Rel(sub), Yaml.Line(m), "最初に schema: 1 を書いてください。");
            return m;
        }
        catch (YamlException e)
        {
            r.Error(Rel(sub), (int)e.Start.Line, $"YAMLの書き方に誤りがあります（{Short(e.Message)}）。インデントや「:」のあとの空白を確認してください。");
            return null;
        }
    }

    static string Short(string s) => s.Length > 120 ? s[..120] + "…" : s;

    void UnknownKeys(string sub, YamlMappingNode m, params string[] allowed)
    {
        foreach (var (k, v) in m.Children)
        {
            var key = (k as YamlScalarNode)?.Value ?? "?";
            if (!allowed.Contains(key))
                r.Error(Rel(sub), Yaml.Line(k), $"「{key}」という項目は使えません（つづりを確認してください）。使える項目: {string.Join(", ", allowed)}");
        }
    }

    bool Int(string sub, YamlNode? n, string label, out int value)
    {
        value = 0;
        if (n is YamlScalarNode s && s.Style == YamlDotNet.Core.ScalarStyle.Plain &&
            int.TryParse(s.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)) return true;
        r.Error(Rel(sub), n != null ? Yaml.Line(n) : 0, $"{label} は整数で書いてください。");
        return false;
    }

    string Text(string sub, YamlMappingNode m, string key, string label, int maxLen)
    {
        var n = Yaml.Node(m, key);
        if (n is not YamlScalarNode s || string.IsNullOrWhiteSpace(s.Value))
        {
            r.Error(Rel(sub), n != null ? Yaml.Line(n) : Yaml.Line(m), $"{label}（{key}）を書いてください。");
            return "";
        }
        var len = new StringInfo(s.Value!.Trim()).LengthInTextElements;
        if (len > maxLen) r.Error(Rel(sub), Yaml.Line(s), $"{label}が長すぎます（{len}文字）。{maxLen}文字までです。");
        return s.Value!.Trim();
    }

    void LoadStudentYaml()
    {
        const string sub = "student.yaml";
        var m = ReadYaml(sub, true);
        if (m == null) return;
        UnknownKeys(sub, m, "schema", "id", "avatar");
        var id = Yaml.Scalar(m, "id");
        if (id != Id) r.Error(Rel(sub), Yaml.Line(m), $"id はフォルダ名と同じ「{Id}」にしてください。");
        if (Yaml.Map(m, "avatar") is not { } av)
        {
            r.Error(Rel(sub), Yaml.Line(m), "avatar を書いてください（source: vroid_hub / vrm_private / vrm_file / none）。");
            return;
        }
        UnknownKeys(sub, av, "source", "vroid_hub_model_id", "file", "public", "pose");
        // REQ-0018: avatar.pose (the pose printed on the piece's walls) — rules shared with Tensei.Content
        if (Yaml.Node(av, "pose") is { } poseNode)
        {
            var poseErrors = Tensei.Content.AvatarPose.FromStudentYaml(File.ReadAllText(Path.Combine(Dir, sub)), out _);
            foreach (var msg in poseErrors) r.Error(Rel(sub), Yaml.Line(poseNode), msg);
        }
        switch (Yaml.Scalar(av, "source"))
        {
            case "vroid_hub":
                if (Yaml.Scalar(av, "vroid_hub_model_id") is not { } mid || !Regex.IsMatch(mid, "^[0-9]{5,25}$"))
                    r.Error(Rel(sub), Yaml.Line(av), "vroid_hub_model_id に VRoid Hub のモデル番号（数字）を書いてください。");
                break;
            case "vrm_private":
                // REQ-0014: the VRM was handed to the teacher (drive / private repo); nothing in the class repo
                break;
            case "vrm_file":
                // REQ-0014 / spec 1.5: the class repo is visible to everyone — a VRM goes here only when the student
                // agreed to publish it; otherwise hand it to the teacher (source: vrm_private)
                if (Yaml.Scalar(av, "public") != "true")
                    r.Error(Rel(sub), Yaml.Line(av), "VRMファイルはクラス全員から見えるリポジトリに置くことになります。公開してよい場合だけ public: true を書いてください。公開しない場合は source: vrm_private にして、VRMは先生に直接（ドライブなどで）渡してください。");
                var file = Yaml.Scalar(av, "file");
                if (file == null || !Regex.IsMatch(file, "^avatar/[A-Za-z0-9_.-]+\\.vrm$") || !File.Exists(Path.Combine(Dir, file)))
                    r.Error(Rel(sub), Yaml.Line(av), "file に avatar/〜.vrm を書き、そのファイルを追加してください。");
                break;
            case "none": break;
            default:
                r.Error(Rel(sub), Yaml.Line(av), "avatar.source は vroid_hub / vrm_private / vrm_file / none のどれかです。");
                break;
        }
    }

    UnitData? LoadUnit()
    {
        const string sub = "unit/unit.yaml";
        var m = ReadYaml(sub, true);
        if (m == null) return null;
        UnknownKeys(sub, m, "schema", "name", "stats", "skill");
        var u = new UnitData { Name = Text(sub, m, "name", "ユニット名", 20) };
        if (Yaml.Map(m, "stats") is { } st)
        {
            UnknownKeys(sub, st, "hp", "atk", "range", "speed");
            int sum = 0;
            foreach (var k in new[] { "hp", "atk", "range", "speed" })
            {
                var n = Yaml.Node(st, k);
                if (n == null) { r.Error(Rel(sub), Yaml.Line(st), $"stats に {k} がありません。"); continue; }
                if (!Int(sub, n, $"stats.{k}", out var v)) continue;
                if (v < rules.StatMin || v > rules.StatMax)
                    r.Error(Rel(sub), Yaml.Line(n), $"stats.{k} は {rules.StatMin}〜{rules.StatMax} です（いまは {v}）。");
                u.Stats[k] = v;
                sum += v;
            }
            if (u.Stats.Count == 4 && sum != rules.StatBudget)
                r.Error(Rel(sub), Yaml.Line(st), $"ステータスの合計は {rules.StatBudget} ちょうどにしてください（いまは {sum}）。");
        }
        else r.Error(Rel(sub), Yaml.Line(m), "stats（hp, atk, range, speed）を書いてください。");

        if (Yaml.Map(m, "skill") is { } sk)
        {
            UnknownKeys(sub, sk, "name", "trigger", "params", "preview");
            u.SkillName = Text(sub, sk, "name", "スキル名", 16);
            if (Yaml.Map(sk, "trigger") is { } tr) u.TriggerKind = CheckTrigger(sub, tr);
            else if (Yaml.Node(sk, "trigger") != null) r.Error(Rel(sub), Yaml.Line(sk), "trigger は { kind: … } の形で書いてください。");
            u.Params = LoadParams(sub, sk);
            if (Yaml.Map(sk, "preview") is { } pv) CheckPreview(sub, pv);
        }
        else r.Error(Rel(sub), Yaml.Line(m), "skill（name, trigger, params）を書いてください。");
        return u;
    }

    string CheckTrigger(string sub, YamlMappingNode tr)
    {
        var kind = Yaml.Scalar(tr, "kind") ?? "";
        if (!cat.Triggers.Contains(kind))
        {
            r.Error(Rel(sub), Yaml.Line(tr), $"trigger.kind「{kind}」はありません。使えるもの: {string.Join(", ", cat.Triggers)}");
            return kind;
        }
        var allowed = kind switch
        {
            "enemies_at_least" => new[] { "kind", "count", "range" },
            "ally_hurt" => new[] { "kind", "pct", "range" },
            "always" => new[] { "kind" },
            _ => new[] { "kind", "range" },
        };
        UnknownKeys(sub, tr, allowed);
        void Range(string key, decimal lo, decimal hi, bool required, bool integer)
        {
            var n = Yaml.Node(tr, key);
            if (n == null) { if (required) r.Error(Rel(sub), Yaml.Line(tr), $"trigger に {key} を書いてください。"); return; }
            if (n is not YamlScalarNode s || !decimal.TryParse(s.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v)
                || (integer && v != decimal.Truncate(v)))
            { r.Error(Rel(sub), Yaml.Line(n), $"trigger.{key} は{(integer ? "整数" : "数")}で書いてください。"); return; }
            if (v < lo || v > hi) r.Error(Rel(sub), Yaml.Line(n), $"trigger.{key} は {lo}〜{hi} です（いまは {v}）。");
        }
        if (kind == "enemies_at_least") Range("count", 2, 10, true, true);
        if (kind == "ally_hurt") Range("pct", 10, 99, true, true);
        if (kind != "always") Range("range", 0.5m, 12, false, false);
        return kind;
    }

    void CheckPreview(string sub, YamlMappingNode pv)
    {
        var shape = Yaml.Scalar(pv, "shape") ?? "";
        if (!Catalogue.PreviewShapes.Contains(shape))
        {
            r.Error(Rel(sub), Yaml.Line(pv), $"preview.shape は {string.Join(" / ", Catalogue.PreviewShapes)} のどれかです。");
            return;
        }
        var keys = shape switch
        {
            "circle" or "self_circle" => new[] { "shape", "radius" },
            "line" => new[] { "shape", "length", "width" },
            "cone" => new[] { "shape", "radius", "angle" },
            _ => new[] { "shape" },
        };
        UnknownKeys(sub, pv, keys);
        foreach (var k in keys.Skip(1))
        {
            var n = Yaml.Node(pv, k);
            if (n == null) r.Error(Rel(sub), Yaml.Line(pv), $"preview.{k} を書いてください。");
            else if (n is not YamlScalarNode s || !decimal.TryParse(s.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) || v <= 0 || v > 360)
                r.Error(Rel(sub), Yaml.Line(n), $"preview.{k} は正の数で書いてください。");
        }
    }

    List<Param> LoadParams(string sub, YamlMappingNode parent)
    {
        var list = new List<Param>();
        var pn = Yaml.Node(parent, "params");
        if (pn == null) return list;
        if (pn is not YamlMappingNode pm) { r.Error(Rel(sub), Yaml.Line(pn), "params は「名前: { type: …, value: … }」の形で書いてください。"); return list; }
        foreach (var (k, v) in pm.Children)
        {
            var name = (k as YamlScalarNode)?.Value ?? "";
            int line = Yaml.Line(k);
            if (!ParamName.IsMatch(name))
            {
                r.Error(Rel(sub), line, $"パラメータ名「{name}」は英小文字・数字・_ で、英小文字から始めてください（24文字まで）。");
                continue;
            }
            if (v is not YamlMappingNode spec)
            {
                r.Error(Rel(sub), line, $"パラメータ {name} は {{ type: …, value: … }} の形で書いてください。");
                continue;
            }
            UnknownKeys(sub, spec, "type", "value");
            var type = Yaml.Scalar(spec, "type") ?? "";
            if (!ParamTypes.TryGetValue(type, out var range))
            {
                r.Error(Rel(sub), line, $"パラメータ {name} の type「{type}」はありません。使えるもの: {string.Join(", ", ParamTypes.Keys)}");
                continue;
            }
            var vn = Yaml.Node(spec, "value");
            if (vn is not YamlScalarNode vs || vs.Style != YamlDotNet.Core.ScalarStyle.Plain ||
                !decimal.TryParse(vs.Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var val))
            {
                r.Error(Rel(sub), line, $"パラメータ {name} の value は数で書いてください。");
                continue;
            }
            if (decimal.Round(val, 2) != val)
                r.Error(Rel(sub), line, $"パラメータ {name} の小数は2けたまでです。");
            if (IntegerTypes.Contains(type) && val != decimal.Truncate(val))
                r.Error(Rel(sub), line, $"パラメータ {name}（{type}）は整数にしてください。");
            if (val < range.Min || val > range.Max)
                r.Error(Rel(sub), line, $"パラメータ {name}（{type}）は {range.Min}〜{range.Max} です（いまは {val}）。");
            list.Add(new Param(name, type, val, line));
        }
        return list;
    }

    ItemData? LoadItem()
    {
        const string sub = "item/item.yaml";
        var m = ReadYaml(sub, true);
        if (m == null) return null;
        UnknownKeys(sub, m, "schema", "name", "stats", "hooks", "timer_sec", "params");
        var it = new ItemData { Name = Text(sub, m, "name", "アイテム名", 16) };
        if (Yaml.Node(m, "stats") is { } stn)
        {
            if (stn is not YamlMappingNode st) r.Error(Rel(sub), Yaml.Line(stn), "stats は { speed: 2, hp: -1 } の形で書いてください。");
            else
            {
                UnknownKeys(sub, st, "hp", "atk", "range", "speed");
                int pos = 0;
                foreach (var (k, v) in st.Children)
                {
                    var key = (k as YamlScalarNode)?.Value ?? "";
                    if (!Int(sub, v, $"stats.{key}", out var d)) continue;
                    if (d < rules.ItemDeltaMin || d > rules.ItemDeltaMax)
                        r.Error(Rel(sub), Yaml.Line(v), $"アイテムの stats.{key} は {rules.ItemDeltaMin}〜+{rules.ItemDeltaMax} です（いまは {d}）。");
                    if (d > 0) pos += d;
                    it.Stats[key] = d;
                }
                if (pos > rules.ItemPositiveSumMax)
                    r.Error(Rel(sub), Yaml.Line(st), $"プラスの合計は {rules.ItemPositiveSumMax} までです（いまは +{pos}）。");
            }
        }
        if (Yaml.Node(m, "hooks") is { } hn)
        {
            if (hn is not YamlSequenceNode hs) r.Error(Rel(sub), Yaml.Line(hn), "hooks は [on_attack] のようなリストで書いてください。");
            else
                foreach (var h in hs.Children)
                {
                    var name = (h as YamlScalarNode)?.Value ?? "";
                    if (!Catalogue.Hooks.Contains(name))
                        r.Error(Rel(sub), Yaml.Line(h), $"hooks の「{name}」はありません。使えるもの: {string.Join(", ", Catalogue.Hooks)}");
                    else if (it.Hooks.Contains(name)) r.Error(Rel(sub), Yaml.Line(h), $"hooks に {name} が2回あります。");
                    else it.Hooks.Add(name);
                }
        }
        var tn = Yaml.Node(m, "timer_sec");
        if (it.Hooks.Contains("on_timer"))
        {
            if (tn == null) r.Error(Rel(sub), Yaml.Line(m), "on_timer を使うときは timer_sec（1〜30）を書いてください。");
            else if (Int(sub, tn, "timer_sec", out var ts))
            {
                if (ts < 1 || ts > 30) r.Error(Rel(sub), Yaml.Line(tn), $"timer_sec は 1〜30 です（いまは {ts}）。");
                it.TimerSec = ts;
            }
        }
        else if (tn != null) r.Error(Rel(sub), Yaml.Line(tn), "timer_sec は hooks に on_timer があるときだけ書きます。");
        it.Params = LoadParams(sub, m);
        return it;
    }
}
