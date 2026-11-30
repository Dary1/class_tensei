using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Game;

public sealed class GameService(Db db, IClock clock, SettingsService settings, TenseiOptions opt)
{
    public GameRow Get() => db.Q(c => c.QuerySingleOrDefault<GameRow>("SELECT * FROM game WHERE id=1")) ?? new GameRow { Season = opt.Season };

    public DayRow? Day(DateOnly d) => db.Q(c => c.QuerySingleOrDefault<DayRow>("SELECT * FROM days WHERE date=@d", new { d = Jst.DateStr(d) }));
    public DayRow? Today() => Day(Jst.Date(clock.Now));
    public List<DayRow> RecentDays(int n = 30) => db.Q(c => c.Query<DayRow>("SELECT * FROM days ORDER BY date DESC LIMIT @n", new { n }).ToList());

    public string State(GameRow g) => !g.Started ? "not_started" : g.Cleared ? "cleared" : g.Paused == 1 ? "paused" : "running";

    public static string StateJa(string s) => s switch
    {
        "not_started" => "開始前", "cleared" => "クリア！", "paused" => "一時停止中", _ => "進行中",
    };

    public void SetPaused(bool paused) => db.Q(c => c.Execute("UPDATE game SET paused=@p WHERE id=1", new { p = paused ? 1 : 0 }));

    /// <summary>Attempt number of the current stage (1 + waves already published on it since it became current).</summary>
    public int Attempt(GameRow g)
    {
        if (g.CurrentStage == null) return 1;
        var lastOther = db.Q(c => c.ExecuteScalar<long?>("SELECT MAX(id) FROM waves WHERE published_at IS NOT NULL AND stage_id<>@s", new { s = g.CurrentStage })) ?? 0;
        var n = db.Q(c => c.ExecuteScalar<long>("SELECT COUNT(*) FROM waves WHERE published_at IS NOT NULL AND stage_id=@s AND id>@lastOther",
            new { s = g.CurrentStage, lastOther }));
        return (int)n + 1;
    }

    /// <summary>Next scheduled scan (school day, not yet played today), JST. Null when the game is not running — not
    /// started, cleared or PAUSED (a paused schedule has no next wave; pages show 「一時停止中」 instead, REQ-0017).</summary>
    public DateTimeOffset? NextWaveAt()
    {
        var g = Get();
        if (!g.Started || g.Cleared || g.Paused == 1) return null;
        var s = settings.Load();
        var now = clock.Now;
        var d = Jst.Date(now);
        for (var i = 0; i < 21; i++, d = d.AddDays(1))
        {
            if (!s.IsSchoolDay(d)) continue;
            if (i == 0)
            {
                var day = Day(d);
                if (day != null && day.Status is "published" or "skipped") continue;
                if (day == null && Jst.TimeOfDay(now) >= s.CatchupTimeOfDay) continue;
            }
            return Jst.At(d, s.ScanTimeOfDay);
        }
        return null;
    }
}
