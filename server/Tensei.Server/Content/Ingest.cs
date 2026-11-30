using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Infra;

namespace Tensei.Server.Services;

/// <summary>Content ingest (40-server §11): fetch the class repo into the mirror; every changed
/// `content/students/&lt;id&gt;/{unit,item}` tree becomes a `submitted` (or `invalid`) revision.</summary>
public sealed class IngestService(Db db, ContentStore content, IClock clock, AuditService audit, ILogger<IngestService> log)
{
    readonly SemaphoreSlim _gate = new(1, 1);

    public sealed record Result(string? Commit, int Added, int Invalid, List<string> Messages);

    public async Task<Result> RunAsync(string actor)
    {
        await _gate.WaitAsync();
        try
        {
            content.Fetch();
            var head = content.Head();
            if (head == null) return new Result(null, 0, 0, ["main ブランチが見つかりません"]);
            int added = 0, invalid = 0;
            var msgs = new List<string>();
            foreach (var sid in content.ListDir(head, "content/students"))
            {
                if (!StudentService.IdRe.IsMatch(sid)) continue;
                foreach (var kind in new[] { "unit", "item" })
                {
                    var path = $"content/students/{sid}/{kind}";
                    var tree = content.TreeId(head, path);
                    if (tree == null) continue;
                    var exists = db.Q(c => c.ExecuteScalar<long>("SELECT COUNT(*) FROM revisions WHERE student_id=@sid AND kind=@kind AND tree_id=@tree",
                        new { sid, kind, tree }));
                    if (exists > 0) continue;
                    var (spec, error) = Load(head, sid, kind);
                    db.Q(c => c.Execute("""
                        INSERT INTO revisions(student_id,kind,commit_sha,tree_id,status,ingested_at,error,spec_json)
                        VALUES(@sid,@kind,@head,@tree,@status,@now,@error,@spec)
                        """, new { sid, kind, head, tree, status = error == null ? "submitted" : "invalid", now = Jst.Iso(clock.Now), error, spec }));
                    if (error == null) added++; else { invalid++; msgs.Add($"{sid}/{kind}: {error}"); }
                }
            }
            audit.Log(actor, "content.ingest", new { commit = head, added, invalid });
            log.LogInformation("ingest {Commit}: {Added} added, {Invalid} invalid", head[..7], added, invalid);
            return new Result(head, added, invalid, msgs);
        }
        finally { _gate.Release(); }
    }

    (string? spec, string? error) Load(string commit, string sid, string kind)
    {
        var dir = $"content/students/{sid}/{kind}";
        var yamlText = content.Show(commit, $"{dir}/{kind}.yaml");
        var lua = content.Show(commit, $"{dir}/{(kind == "unit" ? "skill" : "item")}.lua") ?? "";
        var card = content.Show(commit, $"{dir}/card.md") ?? "";
        if (yamlText == null) return (null, $"{kind}.yaml がありません");
        JsonObject y;
        try { y = Yaml.ToJson(yamlText) as JsonObject ?? throw new InvalidDataException("YAML がオブジェクトではありません"); }
        catch (Exception e) { return (null, "YAML を読めません: " + Trim(e.Message)); }
        var spec = ContentSpec.ToSpecJson(y, lua, card);
        var err = Validate(kind, y, lua, card);
        return (spec, err);
    }

    static string Trim(string s) => s.Length > 200 ? s[..200] : s;

    /// <summary>Server-side sanity check (the PR gates do the full validation, 60-pr-gates §3).</summary>
    public static string? Validate(string kind, JsonObject y, string lua, string card)
    {
        if (y["schema"]?.ToString() != "1") return "schema: 1 がありません";
        var name = y["name"]?.ToString() ?? "";
        if (name.Length is < 1 or > 20) return "name が不正です";
        if (Encoding.UTF8.GetByteCount(lua) > 16384) return "Lua が 16KB を超えています";
        if (card.Trim().Length == 0) return "card.md がありません";
        var st = Stats.From(y["stats"]);
        if (kind == "unit")
        {
            var vals = Stats.Keys.Select(st.Get).ToArray();
            if (vals.Any(v => v is < 1 or > 10)) return "ステータスは各1〜10です";
            if (vals.Sum() != 20) return "ステータスの合計が20ではありません";
            if (y["skill"]?["name"] == null) return "skill.name がありません";
            if (!lua.Contains("function cast", StringComparison.Ordinal)) return "skill.lua に cast がありません";
        }
        else
        {
            var vals = Stats.Keys.Select(st.Get).ToArray();
            if (vals.Any(v => v is < -3 or > 3)) return "アイテムのステータス変化は−3〜+3です";
            if (vals.Where(v => v > 0).Sum() > 4) return "プラスの合計は4までです";
            if (!card.Contains("{{author}}", StringComparison.Ordinal)) return "card.md に {{author}} がありません";
        }
        return null;
    }
}
