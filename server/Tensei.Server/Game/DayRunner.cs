using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Cabinet;
using Tensei.Server.Data;
using Tensei.Server.Engine;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Game;

/// <summary>In-memory admin alerts (pre-check failures, needs_teacher, …); also written to the audit log.</summary>
public sealed class Alerts(IClock clock)
{
    readonly List<(DateTimeOffset At, string Text)> _items = [];
    public void Add(string text) { lock (_items) { _items.Add((clock.Now, text)); if (_items.Count > 50) _items.RemoveAt(0); } }
    public List<(DateTimeOffset At, string Text)> Recent() { lock (_items) return _items.AsEnumerable().Reverse().ToList(); }
}

/// <summary>
/// Daily noon sequence (00-overview §3, 40-server §8.2) as a persisted state machine.
/// `StepAsync` is idempotent and driven every second by <see cref="SchedulerService"/> (or directly by tests with a fake clock).
/// idle → scanning → (scan_failed ↺) → simulating → playing → published | skipped | needs_teacher
/// </summary>
public sealed class DayRunner
{
    readonly Db _db; readonly IClock _clock; readonly GameService _game; readonly SettingsService _settings; readonly StageProvider _stages;
    readonly StudentService _students; readonly Catalog _catalog; readonly BundleBuilder _bundles; readonly IWaveEngine _engine;
    readonly CabinetHub _hub; readonly CabinetFeed _feed; readonly VisionClient _vision; readonly AuditService _audit; readonly AnnouncementService _ann;
    readonly RulesProvider _rules; readonly TenseiOptions _opt; readonly Alerts _alerts; readonly LockState _locks; readonly ILogger<DayRunner> _log;
    readonly IEnumerable<IBusyState> _busy;

    readonly SemaphoreSlim _gate = new(1, 1);
    Task<VisionScanResult>? _visionTask; string? _visionScanId;
    bool _firstStep = true;
    volatile bool _resendPlay;
    string? _prechecked;
    public TimeSpan SimTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public DayRunner(Db db, IClock clock, GameService game, SettingsService settings, StageProvider stages, StudentService students,
        Catalog catalog, BundleBuilder bundles, IWaveEngine engine, CabinetHub hub, CabinetFeed feed, VisionClient vision, AuditService audit,
        AnnouncementService ann, RulesProvider rules, TenseiOptions opt, Alerts alerts, LockState locks, ILogger<DayRunner> log, IEnumerable<IBusyState> busy)
    {
        (_db, _clock, _game, _settings, _stages, _students, _catalog, _bundles, _engine, _hub, _feed, _vision, _audit, _ann, _rules, _opt, _alerts, _locks, _log, _busy)
            = (db, clock, game, settings, stages, students, catalog, bundles, engine, hub, feed, vision, audit, ann, rules, opt, alerts, locks, log, busy);
        _hub.HelloReceived += () => _resendPlay = true;
    }

    public string WavesDir => Path.Combine(_opt.StatePath, "waves");

    public async Task StepAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { await StepCoreAsync(ct); }
        finally { _gate.Release(); }
    }

    async Task StepCoreAsync(CancellationToken ct)
    {
        var now = _clock.Now;
        var g = _game.Get();
        var s = _settings.Load();
        var today = Jst.Date(now);
        var tod = Jst.TimeOfDay(now);
        var running = g.Started && !g.Cleared;

        if (running && g.Paused == 0 && s.IsSchoolDay(today)) await PrecheckAsync(today, tod, s, ct);

        var day = _game.Day(today);
        if (_firstStep)
        {
            _firstStep = false;
            if (day is { Status: "scanning", Phase: "wait_display" or "vision" or "wait_unity" })
            {
                // Restarted in the middle of a scan: the in-flight attempt is lost; start a fresh attempt.
                SetDay(today, new { phase = "start" });
                _audit.Log("scheduler", "day.resume_after_restart", new { date = Jst.DateStr(today), day.Phase });
                day = _game.Day(today);
            }
            if (day is { Status: "playing" }) _resendPlay = true;
        }

        if (day == null)
        {
            if (!running || g.Paused == 1 || !s.IsSchoolDay(today) || tod < s.ScanTimeOfDay) { await WeeklyCheckAsync(today, tod, s, ct); return; }
            if (tod >= s.CatchupTimeOfDay)
            {
                InsertDay(today, "skipped", g.CurrentStage, "サーバーが動いていなかったため、この日のウェーブは実行しませんでした");
                _audit.Log("scheduler", "day.missed", new { date = Jst.DateStr(today) });
                _alerts.Add($"{Jst.DisplayDate(today)} のウェーブは実行できませんでした（サーバー停止）");
                await WeeklyCheckAsync(today, tod, s, ct);
                return;
            }
            InsertDay(today, "scanning", g.CurrentStage, null);
            _db.Q(c => c.Execute("UPDATE days SET phase='start', first_attempt_at=@now WHERE date=@d", new { now = Jst.Iso(now), d = Jst.DateStr(today) }));
            _audit.Log("scheduler", "day.start", new { date = Jst.DateStr(today), stage = g.CurrentStage });
            day = _game.Day(today)!;
        }

        switch (day.Status)
        {
            case "scanning": await StepScanAsync(day, s, ct); break;
            case "scan_failed":
                if (day.NextAttemptAt != null && now >= Jst.Parse(day.NextAttemptAt))
                {
                    SetDay(today, new { status = "scanning", phase = "start" });
                    await StepScanAsync(_game.Day(today)!, s, ct);
                }
                break;
            case "simulating": await SimulateAsync(_game.Day(today)!, ct); break;
            case "playing": await StepPlayingAsync(day, ct); break;
        }
        await WeeklyCheckAsync(today, Jst.TimeOfDay(_clock.Now), s, ct);
    }

    // ---------------------------------------------------------------- scanning

    async Task StepScanAsync(DayRow day, ScheduleSettings s, CancellationToken ct)
    {
        var now = _clock.Now;
        var date = Jst.ParseDate(day.Date);
        switch (day.Phase)
        {
            case null or "start":
            {
                var scanId = NewScanId(now);
                _db.Q(c => c.Execute("INSERT INTO scans(date,reason,started_at,scan_id) VALUES(@d,'daily',@now,@scanId)",
                    new { d = day.Date, now = Jst.Iso(now), scanId }));
                if (_hub.Connected)
                {
                    SetDay(date, new { phase = "wait_display", attempts = day.Attempts + 1, scan_id = scanId, deadline = Jst.Iso(now.AddSeconds(5)) });
                    await _hub.SendAsync("scan_begin", new JsonObject { ["scan_id"] = scanId, ["reason"] = "daily" }, ct);
                }
                else
                {
                    SetDay(date, new { phase = "wait_unity", attempts = day.Attempts + 1, scan_id = scanId, deadline = Jst.Iso(now.AddSeconds(60)) });
                }
                break;
            }
            case "wait_unity":
                if (_hub.Connected)
                {
                    SetDay(date, new { phase = "wait_display", deadline = Jst.Iso(now.AddSeconds(5)) });
                    await _hub.SendAsync("scan_begin", new JsonObject { ["scan_id"] = day.ScanId, ["reason"] = "daily" }, ct);
                }
                else if (now >= Jst.Parse(day.Deadline!)) await FailAsync(day, s, "UNITY_OFFLINE", null, ct);
                break;
            case "wait_display":
                if (_hub.IsDisplayReady(day.ScanId!))
                {
                    var expected = _students.All(activeOnly: true).Select(x => (int)x.MarkerId).ToList();
                    _visionScanId = day.ScanId;
                    _visionTask = _vision.ScanAsync(expected, s.ScanDurationS, ct);
                    SetDay(date, new { phase = "vision" });
                    await Task.WhenAny(_visionTask, Task.Delay(50, ct));
                    if (_visionTask.IsCompleted) await StepScanAsync(_game.Day(date)!, s, ct);
                }
                else if (now >= Jst.Parse(day.Deadline!)) await FailAsync(day, s, "DISPLAY_TIMEOUT", null, ct);
                break;
            case "vision":
                if (_visionTask == null || _visionScanId != day.ScanId) { SetDay(date, new { phase = "start" }); break; }
                if (!_visionTask.IsCompleted) break;
                var r = await _visionTask;
                _visionTask = null;
                if (!r.Ok) { await FailAsync(day, s, r.ErrorCode ?? "VISION_DOWN", r, ct); break; }
                _db.Q(c => c.Execute("UPDATE scans SET finished_at=@now, ok=1, result_json=@j WHERE scan_id=@sid",
                    new { now = Jst.Iso(_clock.Now), j = r.RawJson, sid = day.ScanId }));
                await _hub.SendAsync("scan_end", new JsonObject { ["scan_id"] = day.ScanId, ["ok"] = true }, ct);
                await _hub.SendAsync("error_clear", new JsonObject(), ct);
                SetDay(date, new { status = "simulating", phase = (string?)null, error_code = (string?)null });
                _audit.Log("scheduler", "scan.ok", new { date = day.Date, scan_id = day.ScanId });
                await SimulateAsync(_game.Day(date)!, ct);
                break;
        }
    }

    async Task FailAsync(DayRow day, ScheduleSettings s, string code, VisionScanResult? r, CancellationToken ct)
    {
        var now = _clock.Now;
        var date = Jst.ParseDate(day.Date);
        var first = day.FirstAttemptAt != null ? Jst.Parse(day.FirstAttemptAt) : now;
        var retryAt = now.AddSeconds(s.RetryIntervalS);
        var giveUp = retryAt > first.AddMinutes(s.RetryWindowMin);
        var byMarker = _students.All(activeOnly: true).ToDictionary(x => (int)x.MarkerId);
        var missing = new JsonArray((r?.Missing ?? []).Select(m => (JsonNode)new JsonObject
        {
            ["marker_id"] = m,
            ["display_name"] = byMarker.TryGetValue(m, out var st) ? StudentService.DisplayName(st, _catalog.FieldedUnit(st.Id).Name) : $"#{m}",
        }).ToArray());
        var unexpected = (r?.Unexpected ?? []).Concat(r?.Duplicates ?? []).Distinct().ToList();
        var msg = ErrorText(code, missing.Select(m => m!["display_name"]!.GetValue<string>()).ToList(), unexpected, r?.NotUpright ?? []);
        _db.Q(c => c.Execute("UPDATE scans SET finished_at=@now, ok=0, error_code=@code, result_json=@j WHERE scan_id=@sid",
            new { now = Jst.Iso(now), code, j = r?.RawJson, sid = day.ScanId }));
        if (giveUp)
        {
            SetDay(date, new { status = "needs_teacher", phase = (string?)null, error_code = code, next_attempt_at = (string?)null });
            _alerts.Add($"スキャンに失敗し続けています（{code}）。先生の対応が必要です：再試行／欠けた駒を前回位置で実行／この日をスキップ");
        }
        else SetDay(date, new { status = "scan_failed", phase = (string?)null, error_code = code, next_attempt_at = Jst.Iso(retryAt) });
        _audit.Log("scheduler", "scan.failed", new { date = day.Date, scan_id = day.ScanId, code, attempt = day.Attempts, give_up = giveUp });
        await _hub.SendAsync("scan_end", new JsonObject
        {
            ["scan_id"] = day.ScanId, ["ok"] = false, ["error_code"] = code, ["message_ja"] = msg, ["missing"] = missing,
            ["unexpected"] = new JsonArray(unexpected.Select(u => (JsonNode)u).ToArray()), ["retry_at"] = giveUp ? null : Jst.Iso(retryAt),
        }, ct);
        await _hub.SendAsync("error_show", new JsonObject { ["code"] = code, ["message_ja"] = giveUp ? msg + "（先生を呼んでください）" : msg }, ct);
    }

    public static string ErrorText(string code, IReadOnlyList<string> missingNames, IReadOnlyList<int> unexpected, IReadOnlyList<int> notUpright) => code switch
    {
        "MISSING_PIECES" => "駒が見つかりません：" + string.Join("、", missingNames),
        "UNEXPECTED_PIECES" or "DUPLICATE_ID" => "余分な駒があります：マーカー " + string.Join("、", unexpected) + "（取り除いてください）",
        "PIECE_NOT_UPRIGHT" => "倒れている駒があります：マーカー " + string.Join("、", notUpright),
        "BOARD_NOT_FOUND" => "盤が見つかりません（カメラの位置を確認してください）",
        "CAMERA_UNAVAILABLE" => "カメラに接続できません",
        "NOT_CALIBRATED" => "カメラの調整（キャリブレーション）が必要です",
        "VISION_DOWN" => "カメラのサービスに接続できません",
        "UNITY_OFFLINE" => "画面（筐体）がつながっていません",
        "DISPLAY_TIMEOUT" => "スキャン画面が表示されませんでした",
        "TOO_FEW_FRAMES" => "カメラの映像が足りませんでした",
        "SCAN_IN_PROGRESS" => "別のスキャンが実行中です",
        _ => "スキャンに失敗しました（" + code + "）",
    };

    static string NewScanId(DateTimeOffset now) =>
        Jst.ToJst(now).ToString("yyyyMMdd'T'HHmmss") + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant();

    // ---------------------------------------------------------------- simulating

    async Task SimulateAsync(DayRow day, CancellationToken ct)
    {
        var date = Jst.ParseDate(day.Date);
        var g = _game.Get();
        var stage = _stages.Load(g.Season ?? _opt.Season, day.StageId ?? g.CurrentStage ?? "1-1");
        if (stage == null) { await NeedsTeacherAsync(date, "STAGE_MISSING", "ステージファイルがありません（private repo）", ct); return; }

        var scan = _db.Q(c => c.QueryFirstOrDefault<ScanRow>(
            "SELECT * FROM scans WHERE date=@d AND ok=1 AND reason IN('daily','manual') ORDER BY id DESC LIMIT 1", new { d = day.Date }));
        if (scan?.ResultJson == null) { SetDay(date, new { status = "scanning", phase = "start" }); return; }
        var result = VisionClient.Parse(scan.ResultJson);
        var byMarker = _students.All(activeOnly: true).ToDictionary(x => (int)x.MarkerId, x => x.Id);
        var placements = result.Pieces.Where(p => byMarker.ContainsKey(p.Id))
            .Select(p => Placement.FromScan(byMarker[p.Id], p.XPx, p.YPx, p.HeadingDeg)).ToList();

        var waveId = _db.Q(c => c.ExecuteScalar<long>("""
            INSERT INTO waves(date,stage_id,stage_sha256,created_at) VALUES(@d,@s,@sha,@now); SELECT last_insert_rowid();
            """, new { d = day.Date, s = stage.Id, sha = stage.Sha256, now = Jst.Iso(_clock.Now) }));
        string bundleJson;
        EngineOutput output;
        var sw = Stopwatch.StartNew();
        try
        {
            bundleJson = _bundles.BuildProd(waveId, stage, placements).ToJsonString();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(SimTimeout);
            output = await Task.Run(() => _engine.Run(bundleJson, cts.Token), cts.Token).WaitAsync(SimTimeout, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _db.Q(c => c.Execute("DELETE FROM waves WHERE id=@waveId", new { waveId }));
            _log.LogError(e, "simulation failed for {Date}", day.Date);
            var code = e is BundleException ? "BUNDLE_ERROR" : e is TimeoutException ? "SIM_TIMEOUT" : "SIM_ERROR";
            await NeedsTeacherAsync(date, code, "ウェーブの計算に失敗しました（" + Trunc(e.Message, 120) + "）", ct);
            return;
        }
        sw.Stop();
        var res = JsonNode.Parse(output.ResultJson)!.AsObject();
        bundleJson = output.CanonicalBundle ?? bundleJson;
        var dir = Path.Combine(WavesDir, waveId.ToString());
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "bundle.json"), bundleJson, ct);
        await File.WriteAllTextAsync(Path.Combine(dir, "result.json"), output.ResultJson, ct);
        await File.WriteAllBytesAsync(Path.Combine(dir, "frames.json.gz"), output.FramesGz, ct);
        var bundleSha = Sha256(bundleJson);
        var endTick = res["end_tick"]?.GetValue<long>() ?? 0;
        _db.Q(c => c.Execute("""
            UPDATE waves SET bundle_sha256=@bundleSha, outcome=@outcome, temple_hp=@hp, end_tick=@endTick, final_hash=@fh, sim_ms=@ms, mvp_id=@mvp WHERE id=@waveId
            """, new
        {
            bundleSha, outcome = res["outcome"]?.GetValue<string>(), hp = res["temple_hp"]?.GetValue<long>() ?? 0, endTick,
            fh = res["final_hash"]?.GetValue<string>(), ms = sw.ElapsedMilliseconds, mvp = res["mvp"]?.GetValue<string>(), waveId,
        }));
        var deadline = _clock.Now.AddSeconds(endTick / 20.0 / _opt.WaveSpeed + 60);
        SetDay(date, new { status = "playing", wave_id = waveId, deadline = Jst.Iso(deadline) });
        _audit.Log("scheduler", "wave.simulated", new { date = day.Date, wave_id = waveId, outcome = res["outcome"]?.GetValue<string>(), ms = sw.ElapsedMilliseconds });
        await SendWavePlayAsync(waveId, ct);
    }

    /// <summary>The log/error text digest stored in the wave's result.json (REQ-0031); null for results recorded before it
    /// (and for the stub engine) — the cabinet then checks the state hash only.</summary>
    string? StoredTextDigest(long waveId)
    {
        try
        {
            var rp = Path.Combine(WavesDir, waveId.ToString(), "result.json");
            var d = File.Exists(rp) ? JsonNode.Parse(File.ReadAllText(rp))?["text_digest"]?.GetValue<string>() : null;
            return string.IsNullOrEmpty(d) ? null : d;
        }
        catch (Exception) { return null; }
    }

    async Task SendWavePlayAsync(long waveId, CancellationToken ct)
    {
        var w = _db.Q(c => c.QuerySingle<WaveRow>("SELECT * FROM waves WHERE id=@waveId", new { waveId }));
        await _hub.SendAsync("wave_play", new JsonObject
        {
            ["wave_id"] = waveId, ["bundle_url"] = $"/api/cabinet/waves/{waveId}/bundle", ["bundle_sha256"] = w.BundleSha256,
            ["final_hash"] = w.FinalHash, ["checkpoints_url"] = $"/api/cabinet/waves/{waveId}/checkpoints", ["speed"] = _opt.WaveSpeed,
            ["text_digest"] = StoredTextDigest(waveId),
        }, ct);
    }

    async Task NeedsTeacherAsync(DateOnly date, string code, string message, CancellationToken ct)
    {
        SetDay(date, new { status = "needs_teacher", phase = (string?)null, error_code = code, note = message });
        _alerts.Add(message);
        _audit.Log("scheduler", "day.needs_teacher", new { date = Jst.DateStr(date), code });
        await _hub.SendAsync("error_show", new JsonObject { ["code"] = code, ["message_ja"] = "先生を呼んでください：" + message }, ct);
    }

    // ---------------------------------------------------------------- playing / publishing

    async Task StepPlayingAsync(DayRow day, CancellationToken ct)
    {
        var waveId = day.WaveId!.Value;
        if (_resendPlay && _hub.Connected)
        {
            _resendPlay = false;
            if (_hub.WavePlayed(waveId) == null) await SendWavePlayAsync(waveId, ct);
        }
        var played = _hub.WavePlayed(waveId);
        if (played != null) await PublishAsync(day, played, ct);
        else if (_clock.Now >= Jst.Parse(day.Deadline!)) await PublishAsync(day, null, ct);
    }

    async Task PublishAsync(DayRow day, JsonObject? played, CancellationToken ct)
    {
        var date = Jst.ParseDate(day.Date);
        var waveId = day.WaveId!.Value;
        var res = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(WavesDir, waveId.ToString(), "result.json"), ct))!.AsObject();
        var win = res["outcome"]?.GetValue<string>() == "win";
        var g = _game.Get();
        var stage = _stages.Load(g.Season ?? _opt.Season, day.StageId!)!;
        var reward = _rules.Economy().Reward(stage.Number, win);
        var now = Jst.Iso(_clock.Now);
        bool representOpened = false, cleared = false;
        string? nextStage = day.StageId;
        bool? hashOk = played?["hash_ok"]?.GetValue<bool>();
        var fallback = played == null || (played["fallback_used"]?.GetValue<bool>() ?? false);

        _db.Tx((c, tx) =>
        {
            foreach (var st in c.Query<string>("SELECT id FROM students WHERE active=1 ORDER BY id", transaction: tx))
                c.Execute("INSERT INTO gold_ledger(student_id,delta,reason,ref,created_at) VALUES(@st,@reward,'wave',@r,@now)",
                    new { st, reward, r = "wave:" + waveId, now }, tx);
            foreach (var u in res["units"]?.AsArray() ?? [])
                c.Execute("""
                    INSERT OR REPLACE INTO wave_unit_stats(wave_id,student_id,damage,healing,shield,taken,kills,downs,casts,lua_errors,mvp_score)
                    VALUES(@waveId,@id,@damage,@healing,@shield,@taken,@kills,@downs,@casts,@lua,@mvp)
                    """, new
                {
                    waveId, id = u!["id"]!.GetValue<string>(), damage = L(u, "damage"), healing = L(u, "healing"), shield = L(u, "shield"),
                    taken = L(u, "taken"), kills = L(u, "kills"), downs = L(u, "downs"), casts = L(u, "casts"), lua = L(u, "lua_errors"), mvp = L(u, "mvp_score"),
                }, tx);
            c.Execute("UPDATE waves SET published_at=@now, unity_hash_ok=@h, fallback_used=@f WHERE id=@waveId",
                new { now, h = hashOk == null ? (int?)null : hashOk.Value ? 1 : 0, f = fallback ? 1 : 0, waveId }, tx);
            if (win)
            {
                nextStage = StageProvider.Next(day.StageId!);
                if (nextStage == null) { cleared = true; c.Execute("UPDATE game SET cleared_at=@now, consecutive_losses=0 WHERE id=1", new { now }, tx); }
                else c.Execute("UPDATE game SET current_stage=@nextStage, consecutive_losses=0 WHERE id=1", new { nextStage }, tx);
            }
            else
            {
                var losses = g.ConsecutiveLosses + 1;
                c.Execute("UPDATE game SET consecutive_losses=@losses WHERE id=1", new { losses }, tx);
                var open = c.ExecuteScalar<long>("SELECT COUNT(*) FROM represent_requests WHERE closed_at IS NULL", transaction: tx);
                if (losses % 3 == 0 && open == 0)
                {
                    c.Execute("INSERT INTO represent_requests(stage_id,opened_at) VALUES(@s,@now)", new { s = day.StageId, now }, tx);
                    representOpened = true;
                }
            }
            c.Execute("UPDATE days SET status='published', phase=NULL, updated_at=@now WHERE date=@d", new { now, d = day.Date }, tx);
        });
        _audit.Log("scheduler", "wave.published", new { date = day.Date, wave_id = waveId, outcome = win ? "win" : "loss", reward, fallback, hash_ok = hashOk });

        if (representOpened)
        {
            _ann.Post("represent", "再発表のコマを開きます", $"{StageProvider.Label(day.StageId!)}で3回続けて負けました。再発表でスキルを見直そう。", null, null);
            _alerts.Add("同じステージで3連敗：再発表のコマを開いてください（投票セッション「再発表」）");
        }
        if (cleared) _ann.Post("cleared", "ゲームクリア！", "全15ステージを守り切りました！", null, null);

        var mvpId = res["mvp"]?.GetValue<string>();
        var mvpStudent = mvpId == null ? null : _students.Get(mvpId);
        await _hub.SendAsync("result_show", new JsonObject
        {
            ["wave_id"] = waveId, ["stage_id"] = day.StageId, ["outcome"] = win ? "win" : "loss", ["temple_hp"] = res["temple_hp"]?.GetValue<long>() ?? 0,
            ["gold"] = reward,
            ["mvp"] = mvpStudent == null ? null : new JsonObject { ["id"] = mvpId, ["display_name"] = StudentService.DisplayName(mvpStudent, _catalog.FieldedUnit(mvpId!).Name) },
            ["next_stage_id"] = cleared ? null : nextStage, ["represent_opened"] = representOpened, ["cleared"] = cleared,
        }, ct);
        if (!cleared && _feed.BoardMap() is { } bm) await _hub.SendAsync("board_map", bm, ct);
        if (representOpened)
            await _hub.SendAsync("announce", new JsonObject { ["kind"] = "represent", ["title_ja"] = "再発表のコマを開きます", ["body_ja"] = "3連敗しました", ["until"] = null }, ct);
        if (cleared)
        {
            await _hub.SendAsync("announce", new JsonObject { ["kind"] = "cleared", ["title_ja"] = "ゲームクリア！", ["body_ja"] = "全15ステージを守り切りました！", ["until"] = null }, ct);
            await _hub.SendAsync("ending_play", new JsonObject { ["ending_url"] = "/api/cabinet/ending" }, ct);
        }
        await _hub.SendAsync("roster", _feed.Roster(), ct);
    }

    static long L(JsonNode u, string k) => u[k]?.GetValue<long>() ?? 0;

    // ---------------------------------------------------------------- pre-check, weekly

    async Task PrecheckAsync(DateOnly today, TimeOnly tod, ScheduleSettings s, CancellationToken ct)
    {
        var key = Jst.DateStr(today);
        if (_prechecked == key) return;
        var t = s.ScanTimeOfDay;
        if (tod < t.AddMinutes(-10) || tod >= t) return;
        _prechecked = key;
        var problems = new List<string>();
        if (!_hub.Connected) problems.Add("画面（筐体）がつながっていません");
        var h = await _vision.HealthAsync(ct);
        if (h == null) problems.Add("カメラのサービスに接続できません");
        else
        {
            if (h["ok"]?.GetValue<bool>() != true) problems.Add("カメラの映像が届いていません");
            if (h["calibrated"]?.GetValue<bool>() != true) problems.Add("カメラの調整（キャリブレーション）が必要です");
        }
        if (problems.Count == 0) return;
        var msg = "ウェーブ前の点検：" + string.Join("、", problems);
        _alerts.Add(msg);
        _audit.Log("scheduler", "precheck.failed", new { date = key, problems });
        await _hub.SendAsync("error_show", new JsonObject { ["code"] = "PRECHECK", ["message_ja"] = msg }, ct);
    }

    /// <summary>Weekly most-bought item (spec 2.5, 40-server §10): on the configured weekday after publication, or 15:00 without a wave.</summary>
    async Task WeeklyCheckAsync(DateOnly today, TimeOnly tod, ScheduleSettings s, CancellationToken ct)
    {
        var g = _game.Get();
        if (!g.Started || Jst.IsoWeekday(today) != s.WeeklyAnnounceWeekday) return;
        var day = _game.Day(today);
        var waveDone = day?.Status is "published";
        var inProgress = day?.Status is "scanning" or "scan_failed" or "simulating" or "playing";
        if (inProgress || (!waveDone && tod < new TimeOnly(15, 0))) return;
        var week = Jst.DateStr(Jst.WeekStart(today));
        if (_ann.Exists("weekly_top_item", $"\"week\":\"{week}\"")) return;
        var (title, body) = WeeklyTop(Jst.WeekStart(today));
        var until = NextSchoolDayScan(today, s);
        _ann.Post("weekly_top_item", title, body, new JsonObject { ["week"] = week }, until);
        _audit.Log("scheduler", "weekly.announce", new { week, body });
        await _hub.SendAsync("announce", new JsonObject { ["kind"] = "weekly_top_item", ["title_ja"] = title, ["body_ja"] = body, ["until"] = until == null ? null : Jst.Iso(until.Value) }, ct);
    }

    public (string Title, string Body) WeeklyTop(DateOnly weekStart)
    {
        var from = Jst.Iso(Jst.At(weekStart, TimeOnly.MinValue));
        var to = Jst.Iso(Jst.At(weekStart.AddDays(7), TimeOnly.MinValue));
        var counts = _db.Q(c => c.Query<(string ItemId, long N)>(
            "SELECT item_id, COUNT(*) AS n FROM inventory WHERE bought_at >= @from AND bought_at < @to GROUP BY item_id ORDER BY n DESC, item_id",
            new { from, to }).ToList());
        const string title = "今週いちばん買われたアイテム";
        if (counts.Count == 0) return (title, "今週は購入がありませんでした");
        var top = counts[0].N;
        var shop = _catalog.ShopItems().ToDictionary(i => i.AuthorId);
        var parts = counts.Where(x => x.N == top).Select(x =>
        {
            var name = shop.TryGetValue(x.ItemId, out var it) ? it.Item.Name : x.ItemId;
            var st = _students.Get(x.ItemId);
            var author = st == null ? x.ItemId : StudentService.DisplayName(st, _catalog.FieldedUnit(st.Id).Name);
            return $"{name}（作：{author}）{x.N}個";
        });
        return (title, string.Join("、", parts));
    }

    DateTimeOffset? NextSchoolDayScan(DateOnly today, ScheduleSettings s)
    {
        for (var d = today.AddDays(1); d <= today.AddDays(14); d = d.AddDays(1))
            if (s.IsSchoolDay(d)) return Jst.At(d, s.ScanTimeOfDay);
        return null;
    }

    // ---------------------------------------------------------------- teacher actions (/admin/game)

    public async Task<string> RunNowAsync(string actor, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var g = _game.Get();
            if (!g.Started) return "ゲームが開始されていません";
            if (g.Cleared) return "ゲームはクリア済みです";
            var today = Jst.Date(_clock.Now);
            var day = _game.Day(today);
            if (day != null && day.Status is "published") return "今日のウェーブは実行済みです";
            if (day != null && day.Status is "scanning" or "simulating" or "playing") return "実行中です";
            if (day == null) InsertDay(today, "scanning", g.CurrentStage, "先生が今すぐ実行");
            _db.Q(c => c.Execute("UPDATE days SET status='scanning', phase='start', first_attempt_at=@now, stage_id=COALESCE(stage_id,@s) WHERE date=@d",
                new { now = Jst.Iso(_clock.Now), s = g.CurrentStage, d = Jst.DateStr(today) }));
            _audit.Log(actor, "day.run_now", new { date = Jst.DateStr(today) });
        }
        finally { _gate.Release(); }
        await StepAsync(ct);
        return "スキャンを開始しました";
    }

    public async Task<string> RetryAsync(string actor, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var today = Jst.Date(_clock.Now);
            var day = _game.Day(today);
            if (day == null || day.Status is not ("needs_teacher" or "scan_failed")) return "再試行できる状態ではありません";
            SetDay(today, new { status = "scanning", phase = "start", first_attempt_at = Jst.Iso(_clock.Now) });
            _audit.Log(actor, "day.retry", new { date = day.Date });
        }
        finally { _gate.Release(); }
        await StepAsync(ct);
        return "再スキャンを開始しました";
    }

    public async Task<string> SkipAsync(string actor, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var today = Jst.Date(_clock.Now);
            var day = _game.Day(today);
            var g = _game.Get();
            if (day?.Status is "published") return "実行済みの日はスキップできません";
            if (day?.Status is "simulating" or "playing") return "ウェーブ中はスキップできません";
            if (day == null) InsertDay(today, "skipped", g.CurrentStage, "先生がスキップ");
            else SetDay(today, new { status = "skipped", phase = (string?)null, note = "先生がスキップ" });
            _audit.Log(actor, "day.skip", new { date = Jst.DateStr(today) });
            await _hub.SendAsync("error_clear", new JsonObject(), ct);
            return "今日のウェーブをスキップしました（負けには数えません）";
        }
        finally { _gate.Release(); }
    }

    /// <summary>needs_teacher after MISSING_PIECES only: run with the last scan plus last-known positions for the missing ids.</summary>
    public async Task<string> ForceRunAsync(string actor, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var today = Jst.Date(_clock.Now);
            var day = _game.Day(today);
            if (day?.Status != "needs_teacher" || day.ErrorCode != "MISSING_PIECES") return "駒が足りないときだけ使えます（余分な駒は取り除いてください）";
            var last = _db.Q(c => c.QueryFirstOrDefault<ScanRow>("SELECT * FROM scans WHERE date=@d AND reason='daily' AND result_json IS NOT NULL ORDER BY id DESC LIMIT 1", new { d = day.Date }));
            if (last?.ResultJson == null) return "前回のスキャン結果がありません";
            var r = VisionClient.Parse(last.ResultJson);
            if (r.Unexpected.Count > 0 || r.Duplicates.Count > 0 || r.NotUpright.Count > 0) return "余分な駒・倒れた駒があるため実行できません";
            var known = LastKnownPositions();
            var pieces = r.Pieces.Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["x_px"] = p.XPx, ["y_px"] = p.YPx, ["heading_deg"] = p.HeadingDeg, ["upright"] = true }).ToList();
            foreach (var m in r.Missing)
            {
                var (x, y, h) = known.GetValueOrDefault(m, (0, 0, 0));
                pieces.Add(new JsonObject { ["id"] = m, ["x_px"] = x, ["y_px"] = y, ["heading_deg"] = h, ["upright"] = true, ["forced"] = true });
            }
            var synth = new JsonObject { ["ok"] = true, ["forced"] = true, ["pieces"] = new JsonArray(pieces.ToArray()), ["missing"] = new JsonArray(), ["unexpected"] = new JsonArray() };
            var now = Jst.Iso(_clock.Now);
            _db.Q(c => c.Execute("INSERT INTO scans(date,reason,started_at,finished_at,ok,result_json,scan_id) VALUES(@d,'manual',@now,@now,1,@j,@sid)",
                new { d = day.Date, now, j = synth.ToJsonString(), sid = "forced-" + NewScanId(_clock.Now) }));
            SetDay(today, new { status = "simulating", note = "欠けた駒は前回の位置で実行" });
            _audit.Log(actor, "day.force_run", new { date = day.Date, missing = r.Missing });
        }
        finally { _gate.Release(); }
        await StepAsync(ct);
        return "欠けた駒を前回の位置にしてウェーブを実行しました";
    }

    /// <summary>marker id → last known (x_px, y_px, heading) from previous successful scans.</summary>
    Dictionary<int, (double, double, double)> LastKnownPositions()
    {
        var map = new Dictionary<int, (double, double, double)>();
        var rows = _db.Q(c => c.Query<string>("SELECT result_json FROM scans WHERE ok=1 AND result_json IS NOT NULL ORDER BY id DESC LIMIT 60").ToList());
        foreach (var j in rows)
            foreach (var p in VisionClient.Parse(j).Pieces)
                map.TryAdd(p.Id, (p.XPx, p.YPx, p.HeadingDeg));
        return map;
    }

    // ---------------------------------------------------------------- preview / manual scans (40-server §8.4)

    DateTimeOffset _lastPreview = DateTimeOffset.MinValue;
    int _adhocRunning;

    public string? PreviewBlockedReason(ScheduleSettings s)
    {
        var now = _clock.Now;
        if (!s.PreviewEnabled) return "配置の確認は今は使えません";
        if (_adhocRunning == 1) return "スキャン中です";
        var tod = Jst.TimeOfDay(now);
        var today = Jst.Date(now);
        if (s.IsSchoolDay(today) && tod >= s.ScanTimeOfDay.AddMinutes(-s.PreviewBlackoutMin) && tod < s.ScanTimeOfDay)
            return "ウェーブ直前は使えません";
        if (_locks.IsLocked()) return "ウェーブ中は使えません";
        foreach (var b in _busy) if (b.BusyReason() is { } r) return r;
        var wait = _lastPreview.AddSeconds(s.PreviewCooldownS) - now;
        if (wait > TimeSpan.Zero) return $"あと{Math.Ceiling(wait.TotalSeconds)}秒待ってください";
        return null;
    }

    /// <summary>Starts a preview (students) or manual (teacher) scan in the background. Returns an error message or null.</summary>
    public string? StartAdHocScan(string reason, string actor)
    {
        var s = _settings.Load();
        if (reason == "preview" && PreviewBlockedReason(s) is { } why) return why;
        if (reason == "manual" && (_locks.IsLocked() || _adhocRunning == 1)) return "スキャン中またはウェーブ中です";
        if (!_hub.Connected) return "画面（筐体）がつながっていません";
        if (Interlocked.CompareExchange(ref _adhocRunning, 1, 0) != 0) return "スキャン中です";
        _lastPreview = _clock.Now;
        if (reason == "preview") _locks.PreviewActive = true;
        _audit.Log(actor, "scan." + reason);
        _ = Task.Run(async () =>
        {
            try { await AdHocScanAsync(reason, s, CancellationToken.None); }
            catch (Exception e) { _log.LogError(e, "ad-hoc scan failed"); }
            finally { _locks.PreviewActive = false; Interlocked.Exchange(ref _adhocRunning, 0); }
        });
        return null;
    }

    public Task? LastAdHoc { get; private set; }

    async Task AdHocScanAsync(string reason, ScheduleSettings s, CancellationToken ct)
    {
        var now = _clock.Now;
        var scanId = NewScanId(now);
        var date = Jst.DateStr(Jst.Date(now));
        _db.Q(c => c.Execute("INSERT INTO scans(date,reason,started_at,scan_id) VALUES(@date,@reason,@now,@scanId)", new { date, reason, now = Jst.Iso(now), scanId }));
        await _hub.SendAsync("scan_begin", new JsonObject { ["scan_id"] = scanId, ["reason"] = reason }, ct);
        var sw = Stopwatch.StartNew();
        while (!_hub.IsDisplayReady(scanId) && sw.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(50, ct);
        VisionScanResult r;
        if (!_hub.IsDisplayReady(scanId)) r = new VisionScanResult(false, "DISPLAY_TIMEOUT", null, [], [], [], [], [], "{}");
        else r = await _vision.ScanAsync(_students.All(activeOnly: true).Select(x => (int)x.MarkerId), s.ScanDurationS, ct);
        _db.Q(c => c.Execute("UPDATE scans SET finished_at=@now, ok=@ok, error_code=@code, result_json=@j WHERE scan_id=@scanId",
            new { now = Jst.Iso(_clock.Now), ok = r.Ok ? 1 : 0, code = r.ErrorCode, j = r.RawJson, scanId }));
        var byMarker = _students.All(activeOnly: true).ToDictionary(x => (int)x.MarkerId);
        var missingNames = r.Missing.Select(m => byMarker.TryGetValue(m, out var st) ? StudentService.DisplayName(st, _catalog.FieldedUnit(st.Id).Name) : $"#{m}").ToList();
        await _hub.SendAsync("scan_end", new JsonObject
        {
            ["scan_id"] = scanId, ["ok"] = r.Ok, ["error_code"] = r.ErrorCode,
            ["message_ja"] = r.Ok ? null : ErrorText(r.ErrorCode!, missingNames, r.Unexpected.Concat(r.Duplicates).ToList(), r.NotUpright),
            ["missing"] = new JsonArray(r.Missing.Select(m => (JsonNode)new JsonObject { ["marker_id"] = m, ["display_name"] = byMarker.TryGetValue(m, out var st) ? StudentService.DisplayName(st, _catalog.FieldedUnit(st.Id).Name) : $"#{m}" }).ToArray()),
            ["unexpected"] = new JsonArray(r.Unexpected.Select(u => (JsonNode)u).ToArray()), ["retry_at"] = null,
        }, ct);
        // Preview shows whatever was found (also with missing pieces), flagged against the current stage map.
        var g = _game.Get();
        var stage = _stages.Load(g.Season ?? _opt.Season, g.CurrentStage ?? "1-1");
        var placements = new JsonArray();
        foreach (var p in r.Pieces.Where(p => byMarker.ContainsKey(p.Id)).OrderBy(p => byMarker[p.Id].Id, StringComparer.Ordinal))
        {
            var pl = Placement.FromScan(byMarker[p.Id].Id, p.XPx, p.YPx, p.HeadingDeg);
            placements.Add(new JsonObject { ["unit"] = pl.Unit, ["x"] = pl.X, ["y"] = pl.Y, ["facing"] = pl.Facing, ["misplaced"] = stage != null && Misplaced(stage, pl) });
        }
        if (reason == "preview" && placements.Count > 0)
            await _hub.SendAsync("preview_show", new JsonObject { ["placements"] = placements, ["duration_s"] = 60 }, ct);
        LastAdHocResult = (reason, r.Ok, r.ErrorCode, placements.Count);
    }

    public (string Reason, bool Ok, string? Code, int Pieces)? LastAdHocResult { get; private set; }

    /// <summary>10-game-rules §2: a unit is misplaced when the cell under its point is not buildable ('.') or off-board.</summary>
    public static bool Misplaced(StageFile stage, Placement p)
    {
        if (p.X < 0 || p.Y < 0 || p.X >= 18000 || p.Y >= 18000) return true;
        var rows = stage.Json["map"]?["rows"] as JsonArray;
        if (rows == null || rows.Count != 18) return false;
        var row = rows[(int)(p.Y / 1000)]!.GetValue<string>();
        return row.Length != 18 || row[(int)(p.X / 1000)] != '.';
    }

    // ---------------------------------------------------------------- helpers

    void InsertDay(DateOnly d, string status, string? stage, string? note) =>
        _db.Q(c => c.Execute("INSERT INTO days(date,status,stage_id,note,updated_at) VALUES(@d,@status,@stage,@note,@now)",
            new { d = Jst.DateStr(d), status, stage, note, now = Jst.Iso(_clock.Now) }));

    void SetDay(DateOnly d, object fields)
    {
        var props = fields.GetType().GetProperties();
        var sets = string.Join(",", props.Select(p => $"{p.Name}=@{p.Name}"));
        var args = new DynamicParameters(fields);
        args.Add("__d", Jst.DateStr(d));
        args.Add("__now", Jst.Iso(_clock.Now));
        _db.Q(c => c.Execute($"UPDATE days SET {sets}, updated_at=@__now WHERE date=@__d", args));
    }

    static string Sha256(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    static string Trunc(string s, int n) => s.Length > n ? s[..n] : s;
}

/// <summary>Features that block preview scans while active (open vote, opening/ending).</summary>
public interface IBusyState
{
    string? BusyReason();
}

/// <summary>Production driver: steps the day machine every second.</summary>
public sealed class SchedulerService(DayRunner runner, TenseiOptions opt, ILogger<SchedulerService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!opt.SchedulerEnabled) return;
        while (!ct.IsCancellationRequested)
        {
            try { await runner.StepAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogError(e, "scheduler step failed"); }
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
        }
    }
}
