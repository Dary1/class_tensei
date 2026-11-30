using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Infra;

namespace Tensei.Server.Services;

public sealed record Stats(int Hp, int Atk, int Range, int Speed)
{
    public static Stats From(JsonNode? n) => new(I(n, "hp"), I(n, "atk"), I(n, "range"), I(n, "speed"));
    static int I(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
    public int Get(string k) => k switch { "hp" => Hp, "atk" => Atk, "range" => Range, "speed" => Speed, _ => 0 };
    public static readonly string[] Keys = ["hp", "atk", "range", "speed"];
    public static readonly Dictionary<string, string> Ja = new() { ["hp"] = "体力", ["atk"] = "攻撃", ["range"] = "射程", ["speed"] = "速さ" };
}

/// <summary>A unit or item revision as stored in `revisions.spec_json`: {"yaml": {...}, "lua": "...", "card": "..."}.</summary>
public sealed class ContentSpec
{
    public required string Kind { get; init; }
    public required string StudentId { get; init; }
    public long? RevisionId { get; init; }
    public string Revision { get; init; } = "";
    public string Status { get; init; } = "approved";
    public bool IsDefault { get; init; }
    public required JsonObject Yaml { get; init; }
    public string Lua { get; init; } = "";
    public string Card { get; init; } = "";

    public string Name => Yaml["name"]?.GetValue<string>() ?? "";
    public Stats Stats => Stats.From(Yaml["stats"]);
    public string SkillName => Yaml["skill"]?["name"]?.GetValue<string>() ?? "";
    public JsonObject Params => (Kind == "unit" ? Yaml["skill"]?["params"] : Yaml["params"]) as JsonObject ?? new JsonObject();
    public string[] Hooks => (Yaml["hooks"] as JsonArray)?.Select(h => h!.GetValue<string>()).ToArray() ?? [];

    public static ContentSpec FromRow(RevisionRow r)
    {
        var o = JsonNode.Parse(r.SpecJson ?? "{}")!.AsObject();
        return new ContentSpec
        {
            Kind = r.Kind, StudentId = r.StudentId, RevisionId = r.Id, Status = r.Status,
            Revision = $"{(r.CommitSha ?? "")[..Math.Min(7, (r.CommitSha ?? "").Length)]}:{r.TreeId}",
            Yaml = o["yaml"] as JsonObject ?? new JsonObject(), Lua = o["lua"]?.GetValue<string>() ?? "", Card = o["card"]?.GetValue<string>() ?? "",
        };
    }

    public static string ToSpecJson(JsonObject yaml, string lua, string card) =>
        new JsonObject { ["yaml"] = yaml.DeepClone(), ["lua"] = lua, ["card"] = card }.ToJsonString();
}

public sealed record LevelInfo(int Level, bool Provisional);

/// <summary>Approved/pending content, levels, prices, card rendering (30 §6, 20-lua-api §10).</summary>
public sealed class Catalog(Db db, ContentStore content, RulesProvider rules)
{
    public ContentSpec? Approved(string studentId, string kind) => Rev(studentId, kind, "approved");
    /// <summary>The newest submitted revision that is NEWER than the approved one. A rework rejected in a session stays
    /// `submitted`; once a later rework is approved, the older rejected one must never come back for approval (it would roll
    /// the student's unit back — found by the semester simulation, REQ-0012).</summary>
    public ContentSpec? Pending(string studentId, string kind)
    {
        var r = db.Q(c => c.QueryFirstOrDefault<RevisionRow>(
            """
            SELECT * FROM revisions WHERE student_id=@sid AND kind=@kind AND status='submitted'
              AND id > COALESCE((SELECT MAX(id) FROM revisions WHERE student_id=@sid AND kind=@kind AND status='approved'), 0)
            ORDER BY id DESC LIMIT 1
            """, new { sid = studentId, kind }));
        return r == null ? null : ContentSpec.FromRow(r);
    }

    ContentSpec? Rev(string sid, string kind, string status)
    {
        var r = db.Q(c => c.QueryFirstOrDefault<RevisionRow>(
            "SELECT * FROM revisions WHERE student_id=@sid AND kind=@kind AND status=@status ORDER BY id DESC LIMIT 1", new { sid, kind, status }));
        return r == null ? null : ContentSpec.FromRow(r);
    }

    public ContentSpec? Revision(long id)
    {
        var r = db.Q(c => c.QuerySingleOrDefault<RevisionRow>("SELECT * FROM revisions WHERE id=@id", new { id }));
        return r == null ? null : ContentSpec.FromRow(r);
    }

    public List<RevisionRow> History(string sid) => db.Q(c => c.Query<RevisionRow>(
        "SELECT id,student_id,kind,commit_sha,tree_id,status,ingested_at,approved_at,session_id,error FROM revisions WHERE student_id=@sid ORDER BY id DESC", new { sid }).ToList());

    /// <summary>The unit a student fields: the approved revision or the default unit 「見習い」 (10-game-rules §4).</summary>
    public ContentSpec FieldedUnit(string sid) => Approved(sid, "unit") ?? DefaultUnit(sid);

    public ContentSpec DefaultUnit(string sid)
    {
        var head = content.Head();
        JsonObject? y = null; string? lua = null, card = null;
        if (head != null)
        {
            var t = content.Show(head, "content/default_unit/unit.yaml") ?? content.Show(head, "content/default_unit/unit/unit.yaml");
            if (t != null) y = Yaml.ToJson(t) as JsonObject;
            lua = content.Show(head, "content/default_unit/skill.lua") ?? content.Show(head, "content/default_unit/unit/skill.lua");
            card = content.Show(head, "content/default_unit/card.md") ?? content.Show(head, "content/default_unit/unit/card.md");
        }
        y ??= JsonNode.Parse("""
            {"schema": 1, "name": "見習い", "stats": {"hp": 5, "atk": 5, "range": 5, "speed": 5},
             "skill": {"name": "渾身の一撃", "trigger": {"kind": "enemy_in_range"},
                       "params": {"power": {"type": "power", "value": 200}}, "preview": {"shape": "none"}}}
            """)!.AsObject();
        lua ??= "function cast(me)\n  me:damage(me:find(\"most_advanced\"), { power = P.power })\nend\n";
        card ??= "# {{unit.name}}\n体力 {{value.hp}}・攻撃 {{value.atk}}・射程 {{value.range}}・速さ {{value.speed}}\n## スキル「{{skill.name}}」 {{cooldown}}\nいちばん進んだ敵に攻撃力の{{P.power}}%のダメージを与える。\n";
        return new ContentSpec { Kind = "unit", StudentId = sid, IsDefault = true, Revision = "default", Yaml = y, Lua = lua, Card = card };
    }

    public LevelInfo? Level(string sid, string measure)
    {
        var r = db.Q(c => c.QuerySingleOrDefault<(long Level, long Provisional)?>(
            "SELECT level, provisional FROM levels WHERE student_id=@sid AND measure=@measure", new { sid, measure }));
        return r == null ? null : new LevelInfo((int)r.Value.Level, r.Value.Provisional == 1);
    }

    /// <summary>Cooldown level used by the sim; the default unit uses level 5 (10-game-rules §4).</summary>
    public int CooldownLevel(string sid, ContentSpec unit) => unit.IsDefault ? 5 : Level(sid, "cooldown")?.Level ?? 5;

    public sealed record ShopItem(ContentSpec Item, string AuthorId, string AuthorName, int? PriceLevel, bool Provisional, int? Price, int Owners);

    /// <summary>Every approved item of every active student (incl. one's own), 10-game-rules §13.</summary>
    public List<ShopItem> ShopItems()
    {
        var rows = db.Q(c => c.Query<RevisionRow>("""
            SELECT r.* FROM revisions r JOIN students s ON s.id=r.student_id
            WHERE r.kind='item' AND r.status='approved' AND s.active=1 ORDER BY r.student_id
            """).ToList());
        var owners = db.Q(c => c.Query<(string ItemId, long N)>("SELECT item_id, COUNT(*) FROM inventory GROUP BY item_id").ToDictionary(x => x.ItemId, x => (int)x.N));
        var names = db.Q(c => c.Query<StudentRow>("SELECT * FROM students").ToDictionary(x => x.Id,
            x => StudentService.DisplayName(x, x.NamePublic == 1 ? null : FieldedUnit(x.Id).Name)));
        return rows.Select(r =>
        {
            var spec = ContentSpec.FromRow(r);
            var lv = Level(r.StudentId, "price");
            return new ShopItem(spec, r.StudentId, names.GetValueOrDefault(r.StudentId, r.StudentId), lv?.Level, lv?.Provisional ?? false,
                rules.Price(lv?.Level), owners.GetValueOrDefault(r.StudentId));
        }).ToList();
    }

    public ShopItem? FindShopItem(string itemId) => ShopItems().FirstOrDefault(i => i.AuthorId == itemId);

    // ---- card rendering (20-lua-api §10). Never renders seconds of cooldown. ----

    static readonly Dictionary<string, string> EffectJa = new()
    {
        ["damage"] = "ダメージ", ["dot"] = "継続ダメージ", ["heal"] = "回復", ["hot"] = "継続回復", ["shield"] = "シールド",
        ["slow"] = "スロー", ["stun"] = "スタン", ["knockback"] = "ノックバック", ["buff"] = "強化", ["weaken"] = "弱体",
        ["mark"] = "弱点", ["taunt"] = "挑発", ["cleanse"] = "浄化", ["hasten_revive"] = "復活を早める", ["cooldown_cut"] = "クールダウン短縮",
    };
    static readonly Dictionary<string, string> ShapeJa = new()
    {
        ["circle"] = "円", ["self_circle"] = "自分中心の円", ["line"] = "直線", ["cone"] = "扇形", ["all"] = "全体",
    };

    public static string Num(double v) => v == Math.Floor(v) ? ((long)v).ToString(CultureInfo.InvariantCulture)
        : Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);

    public static string DerivedValue(string key, int p) => key switch
    {
        "hp" => (100 + 50 * p).ToString(CultureInfo.InvariantCulture),
        "atk" => (5 + 3 * p).ToString(CultureInfo.InvariantCulture),
        "range" => Num((1000 + 250 * p) / 1000.0) + "マス",
        "speed" => Num(Math.Max(8, 32 - 2 * p) / 20.0) + "秒",
        _ => "",
    };

    public string RenderCardText(ContentSpec spec, string? authorName)
    {
        var cd = Level(spec.StudentId, "cooldown");
        var pr = Level(spec.StudentId, "price");
        string Resolve(string key)
        {
            if (key.StartsWith("P.", StringComparison.Ordinal))
                return spec.Params[key[2..]]?["value"] is JsonValue v && v.TryGetValue<double>(out var d) ? Num(d) : "？";
            if (key.StartsWith("stat.", StringComparison.Ordinal))
            {
                var s = spec.Stats.Get(key[5..]);
                return spec.Kind == "item" ? (s > 0 ? "+" + s : s.ToString(CultureInfo.InvariantCulture)) : s.ToString(CultureInfo.InvariantCulture);
            }
            if (key.StartsWith("value.", StringComparison.Ordinal)) return DerivedValue(key[6..], spec.Stats.Get(key[6..]));
            if (key.StartsWith("effect.", StringComparison.Ordinal)) return EffectJa.GetValueOrDefault(key[7..], key[7..]);
            if (key.StartsWith("shape.", StringComparison.Ordinal)) return ShapeJa.GetValueOrDefault(key[6..], key[6..]);
            return key switch
            {
                "cooldown" => spec.IsDefault ? "クールダウン Lv.5" : cd == null ? "未投票" : $"クールダウン Lv.{cd.Level}{(cd.Provisional ? "（仮）" : "")}",
                "price" => pr == null ? "未投票" : rules.Price(pr.Level) is { } g ? $"{g}G{(pr.Provisional ? "（仮）" : "")}" : $"価格 Lv.{pr.Level}",
                "author" => authorName ?? spec.StudentId,
                "unit.name" or "item.name" => spec.Name,
                "skill.name" => spec.SkillName,
                "timer" => spec.Yaml["timer_sec"]?.ToString() ?? "",
                _ => "？",
            };
        }
        return Regex.Replace(spec.Card, @"\{\{\s*([A-Za-z0-9_.]+)\s*\}\}", m => Resolve(m.Groups[1].Value));
    }

    /// <summary>Card markdown → safe HTML (headings + paragraphs only; everything escaped).</summary>
    public string RenderCardHtml(ContentSpec spec, string? authorName)
    {
        var sb = new StringBuilder("<div class=\"card-body\">");
        foreach (var raw in RenderCardText(spec, authorName).Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            if (line.StartsWith("## ", StringComparison.Ordinal)) sb.Append("<h4>").Append(WebUtility.HtmlEncode(line[3..])).Append("</h4>");
            else if (line.StartsWith("# ", StringComparison.Ordinal)) sb.Append("<h3>").Append(WebUtility.HtmlEncode(line[2..])).Append("</h3>");
            else sb.Append("<p>").Append(WebUtility.HtmlEncode(line.TrimStart('-', ' '))).Append("</p>");
        }
        return sb.Append("</div>").ToString();
    }

    public static string Json(object o) => JsonSerializer.Serialize(o);
}
