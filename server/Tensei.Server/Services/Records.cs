using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Infra;

namespace Tensei.Server.Services;

/// <summary>Personal records and logs (spec 4.2 「戦績」「ログ」, 40-server §4, §10). Every query is filtered by the caller's own id.</summary>
public sealed class RecordsService(Db db, TenseiOptions opt)
{
    public sealed record WaveLine(WaveRow Wave, UnitStatRow? Mine);

    public List<WaveRow> PublishedWaves(int n = 200) => db.Q(c => c.Query<WaveRow>(
        "SELECT * FROM waves WHERE published_at IS NOT NULL ORDER BY id DESC LIMIT @n", new { n }).ToList());

    public WaveRow? Wave(long id) => db.Q(c => c.QuerySingleOrDefault<WaveRow>(
        "SELECT * FROM waves WHERE id=@id AND published_at IS NOT NULL", new { id }));

    public List<WaveLine> MyWaves(string sid)
    {
        var stats = db.Q(c => c.Query<UnitStatRow>("SELECT * FROM wave_unit_stats WHERE student_id=@sid", new { sid }).ToDictionary(x => x.WaveId));
        return PublishedWaves().Select(w => new WaveLine(w, stats.GetValueOrDefault(w.Id))).ToList();
    }

    public List<UnitStatRow> TopContributors(long waveId, int n) => db.Q(c => c.Query<UnitStatRow>(
        "SELECT * FROM wave_unit_stats WHERE wave_id=@waveId ORDER BY mvp_score DESC, student_id LIMIT @n", new { waveId, n }).ToList());

    public UnitStatRow Totals(string sid) => db.Q(c => c.QuerySingle<UnitStatRow>("""
        SELECT COALESCE(SUM(s.damage),0) damage, COALESCE(SUM(s.healing),0) healing, COALESCE(SUM(s.shield),0) shield, COALESCE(SUM(s.taken),0) taken,
               COALESCE(SUM(s.kills),0) kills, COALESCE(SUM(s.downs),0) downs, COALESCE(SUM(s.casts),0) casts, COALESCE(SUM(s.lua_errors),0) lua_errors,
               COALESCE(SUM(s.mvp_score),0) mvp_score
        FROM wave_unit_stats s JOIN waves w ON w.id=s.wave_id WHERE s.student_id=@sid AND w.published_at IS NOT NULL
        """, new { sid }));

    public int MvpCount(string sid) => db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM waves WHERE mvp_id=@sid AND published_at IS NOT NULL", new { sid }));

    public sealed record LogLine(long Tick, string Kind, string Text);

    /// <summary>My unit's log lines, warnings and Lua errors of a published wave (from result.json).</summary>
    public List<LogLine> MyLog(long waveId, string sid)
    {
        var f = Path.Combine(opt.StatePath, "waves", waveId.ToString(), "result.json");
        if (!File.Exists(f) || Wave(waveId) == null) return [];
        var res = JsonNode.Parse(File.ReadAllText(f))!.AsObject();
        var lines = new List<LogLine>();
        foreach (var l in res["log"]?.AsArray() ?? [])
        {
            var unit = l?["unit"]?.GetValue<string>() ?? l?["student"]?.GetValue<string>();
            if (unit != sid) continue;
            lines.Add(new LogLine(l!["tick"]?.GetValue<long>() ?? 0, l["kind"]?.GetValue<string>() ?? "", l["text"]?.GetValue<string>() ?? l["message"]?.GetValue<string>() ?? ""));
        }
        foreach (var e in res["errors"]?.AsArray() ?? [])
        {
            if (e?["unit"]?.GetValue<string>() != sid) continue;
            lines.Add(new LogLine(e["tick"]?.GetValue<long>() ?? 0, "lua_error",
                $"{e["script"]?.GetValue<string>()} {e["hook"]?.GetValue<string>()}: {e["message"]?.GetValue<string>()}"));
        }
        return lines.OrderBy(l => l.Tick).ToList();
    }

    public static string KindJa(string k) => k switch
    {
        "lua_log" => "ログ", "lua_warn" => "注意", "lua_error" => "エラー", "down" => "ダウン", "revive" => "復活",
        "boss_kill" => "ボス撃破", "leak" => "突破された", _ => k,
    };

    public static string OutcomeJa(string? o) => o == "win" ? "勝利" : o == "loss" ? "敗北" : "—";
    public static string TimeOfTick(long t) => $"{t / 20 / 60}:{t / 20 % 60:00}";
}
