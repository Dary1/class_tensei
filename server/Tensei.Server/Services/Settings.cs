using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Infra;

namespace Tensei.Server.Services;

/// <summary>Scheduler settings (40-server §8.1), stored in the `settings` table as JSON values.</summary>
public sealed class ScheduleSettings
{
    public string ScanTime { get; set; } = "12:00:00";
    public int[] SchoolDays { get; set; } = [1, 2, 3, 4, 5];
    public string[] Holidays { get; set; } = [];
    public int RetryIntervalS { get; set; } = 60;
    public int RetryWindowMin { get; set; } = 15;
    public string CatchupUntil { get; set; } = "15:00:00";
    public double ScanDurationS { get; set; } = 5.0;
    public int WeeklyAnnounceWeekday { get; set; } = 5;
    public bool PreviewEnabled { get; set; } = true;
    public int PreviewCooldownS { get; set; } = 120;
    public int PreviewBlackoutMin { get; set; } = 15;
    // `paused` of 40-server §8.1 is stored in game.paused (one source of truth).

    public TimeOnly ScanTimeOfDay => Jst.ParseTime(ScanTime);
    public TimeOnly CatchupTimeOfDay => Jst.ParseTime(CatchupUntil);

    public bool IsSchoolDay(DateOnly d) =>
        SchoolDays.Contains(Jst.IsoWeekday(d)) && !Holidays.Contains(Jst.DateStr(d));
}

public sealed class SettingsService(Db db)
{
    static readonly JsonSerializerOptions J = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public ScheduleSettings Load()
    {
        var s = new ScheduleSettings();
        var rows = db.Q(c => c.Query<(string Key, string ValueJson)>("SELECT key, value_json FROM settings").ToList());
        if (rows.Count == 0) return s;
        var obj = new JsonObject();
        foreach (var (k, v) in rows) obj[k] = JsonNode.Parse(v);
        var merged = JsonSerializer.SerializeToNode(s, J)!.AsObject();
        foreach (var kv in obj) merged[kv.Key] = kv.Value?.DeepClone();
        return merged.Deserialize<ScheduleSettings>(J) ?? s;
    }

    public void Save(ScheduleSettings s, string actor, AuditService audit)
    {
        Validate(s);
        var node = JsonSerializer.SerializeToNode(s, J)!.AsObject();
        db.Tx((c, tx) =>
        {
            foreach (var kv in node)
                c.Execute("INSERT INTO settings(key,value_json) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value_json=excluded.value_json",
                    new { k = kv.Key, v = kv.Value?.ToJsonString() ?? "null" }, tx);
        });
        audit.Log(actor, "settings.save", node);
    }

    public static void Validate(ScheduleSettings s)
    {
        _ = s.ScanTimeOfDay; _ = s.CatchupTimeOfDay;
        if (s.SchoolDays.Any(d => d is < 1 or > 7)) throw new ArgumentException("曜日は1〜7で指定してください");
        foreach (var h in s.Holidays) Jst.ParseDate(h);
        if (s.RetryIntervalS is < 10 or > 3600) throw new ArgumentException("再試行間隔は10〜3600秒です");
        if (s.RetryWindowMin is < 0 or > 180) throw new ArgumentException("再試行時間は0〜180分です");
        if (s.ScanDurationS is < 1 or > 30) throw new ArgumentException("スキャン時間は1〜30秒です");
        if (s.CatchupTimeOfDay <= s.ScanTimeOfDay) throw new ArgumentException("追いつき期限はスキャン時刻より後にしてください");
    }
}

public sealed class AuditService(Db db, IClock clock)
{
    public void Log(string actor, string action, object? detail = null)
    {
        var json = detail == null ? null : detail is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(detail);
        db.Q(c => c.Execute("INSERT INTO audit(at,actor,action,detail_json) VALUES(@at,@actor,@action,@json)",
            new { at = Jst.Iso(clock.Now), actor, action, json }));
    }

    public List<AuditRow> Recent(int n = 200) =>
        db.Q(c => c.Query<AuditRow>("SELECT * FROM audit ORDER BY id DESC LIMIT @n", new { n }).ToList());
}
