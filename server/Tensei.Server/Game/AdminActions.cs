using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Cabinet;
using Tensei.Server.Data;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Game;

/// <summary>Teacher game actions shared by /admin/game and the admin JSON API (40-server §5, §8.3, §13).</summary>
public sealed class AdminActions(Db db, IClock clock, GameService game, StageProvider stages, TenseiOptions opt, CabinetHub hub,
    CabinetFeed feed, AuditService audit, DayRunner runner, AnnouncementService ann)
{
    /// <summary>「ゲーム開始」: started_at, stage 1-1, opening (40-server §8.3). Start gold is granted at account creation (10 §13).</summary>
    public async Task<string> StartGameAsync(string actor, CancellationToken ct = default)
    {
        var g = game.Get();
        if (g.Started) return "ゲームは開始済みです";
        if (!stages.Exists(opt.Season, "1-1")) return "ステージ 1-1 がありません（private repo を確認してください）";
        db.Q(c => c.Execute("""
            INSERT INTO game(id,started_at,current_stage,consecutive_losses,paused,season) VALUES(1,@now,'1-1',0,0,@season)
            ON CONFLICT(id) DO UPDATE SET started_at=excluded.started_at, current_stage='1-1', consecutive_losses=0, paused=0, season=excluded.season, cleared_at=NULL
            """, new { now = Jst.Iso(clock.Now), season = opt.Season }));
        audit.Log(actor, "game.start", new { season = opt.Season });
        await PlayOpeningAsync(actor, ct);
        if (feed.BoardMap() is { } bm) await hub.SendAsync("board_map", bm, ct);
        return "ゲームを開始しました（オープニングを再生します）";
    }

    public string SetPaused(bool paused, string actor)
    {
        if (!game.Get().Started) return "ゲームが開始されていません";
        game.SetPaused(paused);
        audit.Log(actor, paused ? "scheduler.pause" : "scheduler.resume");
        // the cabinet's data pane shows 「一時停止中」 instead of a countdown (REQ-0017): push the new state now
        if (feed.BoardMap() is { } bm) _ = hub.SendAsync("board_map", bm, CancellationToken.None);
        return paused ? "毎日のウェーブを一時停止しました" : "毎日のウェーブを再開しました";
    }

    public async Task<string> PlayOpeningAsync(string actor, CancellationToken ct = default)
    {
        hub.ClearDone("opening_done");
        await hub.SendAsync("opening_play", new JsonObject { ["roster_url"] = "/api/cabinet/roster", ["voice_base_url"] = "/api/cabinet/voice/" }, ct);
        audit.Log(actor, "cabinet.opening");
        return hub.Connected ? "オープニングを再生します" : "画面（筐体）がつながっていません";
    }

    public async Task<string> PlayEndingAsync(string actor, CancellationToken ct = default)
    {
        hub.ClearDone("ending_done");
        await hub.SendAsync("ending_play", new JsonObject { ["ending_url"] = "/api/cabinet/ending" }, ct);
        audit.Log(actor, "cabinet.ending");
        return hub.Connected ? "エンディングを再生します" : "画面（筐体）がつながっていません";
    }

    public async Task<string> ReplayAsync(long waveId, long fromTick, string actor, CancellationToken ct = default)
    {
        var exists = db.Q(c => c.ExecuteScalar<long>("SELECT COUNT(*) FROM waves WHERE id=@waveId AND published_at IS NOT NULL", new { waveId }));
        if (exists == 0) return "そのウェーブはありません";
        await hub.SendAsync("replay_play", new JsonObject { ["wave_id"] = waveId, ["from_tick"] = Math.Max(0, fromTick), ["bundle_url"] = $"/api/cabinet/waves/{waveId}/bundle" }, ct);
        audit.Log(actor, "cabinet.replay", new { waveId });
        return "リプレイを再生します";
    }

    public async Task<string> PostInfoAsync(string title, string body, DateTimeOffset? until, string actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 40) return "タイトルは1〜40文字です";
        if (body.Length > 400) return "本文は400文字までです";
        ann.Post("info", title.Trim(), body.Trim(), null, until);
        audit.Log(actor, "announce.info", new { title });
        await hub.SendAsync("announce", new JsonObject { ["kind"] = "info", ["title_ja"] = title.Trim(), ["body_ja"] = body.Trim(), ["until"] = until == null ? null : Jst.Iso(until.Value) }, ct);
        return "お知らせを出しました";
    }

    public Task<string> RunNowAsync(string actor, CancellationToken ct = default) => runner.RunNowAsync(actor, ct);
    public Task<string> RetryAsync(string actor, CancellationToken ct = default) => runner.RetryAsync(actor, ct);
    public Task<string> SkipAsync(string actor, CancellationToken ct = default) => runner.SkipAsync(actor, ct);
    public Task<string> ForceRunAsync(string actor, CancellationToken ct = default) => runner.ForceRunAsync(actor, ct);
    public string ScanNow(string actor) => runner.StartAdHocScan("manual", actor) ?? "確認用のスキャンを開始しました";
    public string PreviewNow(string actor) => runner.StartAdHocScan("preview", actor) ?? "配置の確認を開始しました";
}
