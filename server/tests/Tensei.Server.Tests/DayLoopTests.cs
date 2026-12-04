using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Tensei.FakeCabinet;
using Tensei.Server.Cabinet;
using Tensei.Server.Game;
using Tensei.Server.Infra;
using Tensei.Server.Services;
using Xunit;

namespace Tensei.Server.Tests;

/// <summary>The daily noon sequence end-to-end with fake vision + FakeCabinet, incl. every failure row of 00-overview §3.1.</summary>
[Trait("Category", "Integration")]
public class DayLoopTests
{
    static async Task<(ServerHarness h, FakeCabinetClient cab, List<string> ids)> SetupAsync(int students = 6, FakeCabinetOptions? cabOpt = null, bool connect = true)
    {
        var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(students);
        foreach (var id in ids) TestWorld.ApproveContent(h.Db, id);
        await h.StartGameAsync();
        var cab = connect ? await h.ConnectCabinetAsync(cabOpt) : null!;
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 11, 59, 58, Jst.Offset));
        return (h, cab, ids);
    }

    static long Balance(ServerHarness h, string id) => h.Get<ShopService>().Balance(id);

    [Fact]
    public async Task Full_day_scan_wave_publish_with_fake_cabinet()
    {
        var (h, cab, ids) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        var before = Balance(h, ids[0]);
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 120));
        var day = h.Today()!;
        Assert.Equal(1, day.Attempts);
        Assert.Equal("1-1", day.StageId);
        var w = h.Db.Q(c => c.QuerySingle<Data.WaveRow>("SELECT * FROM waves WHERE id=@id", new { id = day.WaveId }));
        Assert.Equal("win", w.Outcome);
        Assert.Equal(1, w.UnityHashOk);
        Assert.Equal(0, w.FallbackUsed);
        Assert.Equal(before + 100, Balance(h, ids[0]));                       // 1-1 win → +100 for everyone
        Assert.Equal("1-2", h.Get<GameService>().Get().CurrentStage);
        Assert.Equal(ids.Count, h.Db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM wave_unit_stats WHERE wave_id=@id", new { id = day.WaveId })));
        // protocol order on the cabinet
        await cab.WaitForAsync("result_show", TimeSpan.FromSeconds(2));
        await Task.Delay(100);
        var types = cab.Received.Select(m => m["type"]!.GetValue<string>()).Where(t => t is not ("ping" or "roster" or "announce")).ToList();
        var order = new[] { "scan_begin", "scan_end", "wave_play", "result_show", "board_map" };
        var idx = order.Select(t => types.LastIndexOf(t)).ToList();
        Assert.True(idx.SequenceEqual(idx.Order()), string.Join(",", types));
        var result = (JsonObject)(await cab.WaitForAsync("result_show", TimeSpan.FromSeconds(2)))["data"]!;
        Assert.Equal("1-2", result["next_stage_id"]!.GetValue<string>());
        Assert.Equal(100, result["gold"]!.GetValue<int>());
        var bm = (JsonObject)cab.OfType("board_map").Last()["data"]!;
        Assert.Equal("1-2", bm["stage"]!["id"]!.GetValue<string>());
        Assert.Null(bm["stage"]!["groups"]);                                  // enemy composition never shown in advance
        Assert.Empty(cab.Errors);
        // the scan used every active student as expected id (spec 4.4: absent students' pieces stay on the board)
        Assert.Equal(Enumerable.Range(0, ids.Count), h.Vision.LastExpected!.Order());
        // a second StepAsync does not run another wave the same day
        h.Clock.Advance(TimeSpan.FromHours(1));
        await h.Runner.StepAsync();
        Assert.Equal(1, h.Db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM waves")));
    }

    [Fact]
    public async Task Full_day_with_the_real_core_engine_stores_a_replayable_bundle()
    {
        using var h = new ServerHarness(engine: "core");
        _ = h.Server;
        var ids = h.SeedStudents(25);
        foreach (var id in ids.Take(10)) TestWorld.ApproveContent(h.Db, id);
        await h.StartGameAsync();
        await using var cab = await h.ConnectCabinetAsync();
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 12, 0, 0, Jst.Offset));
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 120));
        var day = h.Today()!;
        var dir = Path.Combine(h.Runner.WavesDir, day.WaveId.ToString()!);
        var bundleText = File.ReadAllText(Path.Combine(dir, "bundle.json"));
        var w = h.Db.Q(c => c.QuerySingle<Data.WaveRow>("SELECT * FROM waves"));
        Assert.Equal(Engine.CoreWaveEngine.Sha256(bundleText), w.BundleSha256);           // served bytes hash = announced hash
        var parsed = Tensei.Core.BundleJson.Parse(bundleText);
        var replay = Tensei.Core.Simulation.RunToEnd(parsed);
        Assert.Equal(w.FinalHash, replay.FinalHash);                                      // stored bundle reproduces the stored hash
        Assert.Equal(w.Outcome, replay.Outcome);
        Assert.Equal(25, replay.Units.Count);
        // REQ-0031: the stored result carries the log/error text digest and wave_play hands it to the cabinet
        var storedDigest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "result.json")))!["text_digest"]!.GetValue<string>();
        Assert.Equal(replay.TextDigest(), storedDigest);
        Assert.Matches("^[0-9a-f]{16}$", storedDigest);
        Assert.Equal(storedDigest, cab.OfType("wave_play").Single()["data"]!["text_digest"]!.GetValue<string>());
        Assert.Empty(cab.Errors);
    }

    [Fact]
    public async Task Equipment_is_locked_from_scan_start_until_publication()
    {
        var (h, cab, ids) = await SetupAsync(cabOpt: new FakeCabinetOptions { NeverFinishWave = true });
        await using var _c = cab; using var _h = h;
        var shop = h.Get<ShopService>();
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 11, 0, 0, Jst.Offset));
        shop.Buy(ids[0], ids[1]);
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 12, 0, 0, Jst.Offset));
        await h.Runner.StepAsync();
        Assert.Equal("scanning", h.Today()!.Status);
        Assert.Equal(ShopService.LockedMessage, Assert.Throws<ShopException>(() => shop.Equip(ids[0], 1, ids[1])).Message);
        Assert.Throws<ShopException>(() => shop.Buy(ids[0], ids[2]));
        // via HTTP too
        var browser = await h.LoginAsync(ids[0]);
        var r = await ServerHarness.PostFormAsync(browser, "/shop?handler=Buy&itemId=" + ids[2], [], "/shop");
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("ウェーブ中は変更できません", await r.Content.ReadAsStringAsync());
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "playing", 60));
        Assert.Throws<ShopException>(() => shop.Equip(ids[0], 1, ids[1]));
        // NeverFinishWave: published after end_tick/20 + 60 s with fallback
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 400, TimeSpan.FromSeconds(2)));
        shop.Equip(ids[0], 1, ids[1]);
        var w = h.Db.Q(c => c.QuerySingle<Data.WaveRow>("SELECT * FROM waves"));
        Assert.Equal(1, w.FallbackUsed);
        Assert.Null(w.UnityHashOk);
    }

    [Fact]
    public async Task Missing_piece_retries_every_minute_and_succeeds_when_fixed()
    {
        var (h, cab, ids) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        h.Vision.Hidden.Add(2);
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "scan_failed", 30));
        var d = h.Today()!;
        Assert.Equal("MISSING_PIECES", d.ErrorCode);
        var end = (JsonObject)(await cab.WaitForAsync("scan_end", TimeSpan.FromSeconds(2), x => x["ok"]?.GetValue<bool>() == false))["data"]!;
        Assert.Equal("駒が見つかりません：" + Cli.ProvisionalClass[2].Nick, end["message_ja"]!.GetValue<string>());
        Assert.Equal(2, end["missing"]![0]!["marker_id"]!.GetValue<int>());
        Assert.NotNull(end["retry_at"]);
        Assert.Contains(cab.OfType("error_show"), m => m["data"]!["code"]!.GetValue<string>() == "MISSING_PIECES");
        // still failing after 30 s (no retry before the interval)
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        await h.Runner.StepAsync();
        Assert.Equal(1, h.Today()!.Attempts);
        h.Vision.Hidden.Clear();                     // the student puts the piece back
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 120));
        Assert.Equal(2, h.Today()!.Attempts);
        Assert.Contains(cab.OfType("error_clear"), _ => true);
    }

    [Fact]
    public async Task Missing_piece_for_15_minutes_needs_teacher_then_force_run_uses_last_known_position()
    {
        var (h, cab, ids) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        h.Vision.Hidden.Add(1);
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "needs_teacher", 400, TimeSpan.FromSeconds(10)));
        var d = h.Today()!;
        Assert.Equal("MISSING_PIECES", d.ErrorCode);
        Assert.InRange(d.Attempts, 10, 16);           // every 60 s (+ scan time) within 15 min; coarse 10 s test steps
        Assert.Contains(h.Get<Alerts>().Recent(), a => a.Text.Contains("先生"));
        var msg = await h.Get<AdminActions>().ForceRunAsync("test");
        Assert.StartsWith("欠けた駒", msg);
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 60));
        var bundle = JsonNode.Parse(File.ReadAllText(Path.Combine(h.Runner.WavesDir, h.Today()!.WaveId.ToString()!, "bundle.json")))!;
        Assert.Equal(ids.Count, bundle["placements"]!.AsArray().Count);
    }

    [Fact]
    public async Task Unexpected_piece_cannot_be_forced_and_day_can_be_skipped_without_counting_a_loss()
    {
        var (h, cab, _) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        h.Vision.Extra.Add(31);
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "needs_teacher", 400, TimeSpan.FromSeconds(10)));
        Assert.Equal("UNEXPECTED_PIECES", h.Today()!.ErrorCode);
        var end = cab.OfType("scan_end").Last()["data"]!;
        Assert.Equal(31, end["unexpected"]![0]!.GetValue<int>());
        Assert.Contains("余分な駒", end["message_ja"]!.GetValue<string>());
        Assert.StartsWith("駒が足りないとき", await h.Get<AdminActions>().ForceRunAsync("test"));
        Assert.Contains("スキップ", await h.Get<AdminActions>().SkipAsync("test"));
        Assert.Equal("skipped", h.Today()!.Status);
        Assert.Equal(0, h.Get<GameService>().Get().ConsecutiveLosses);
        Assert.False(h.Get<LockState>().IsLocked());
    }

    [Fact]
    public async Task Toppled_piece_and_board_not_found_and_camera_errors_map_to_codes()
    {
        var (h, cab, _) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        h.Vision.Toppled.Add(0);
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "scan_failed", 30));
        Assert.Equal("PIECE_NOT_UPRIGHT", h.Today()!.ErrorCode);
        h.Vision.Toppled.Clear(); h.Vision.BoardVisible = false;
        Assert.True(await h.RunUntilAsync(() => h.Today()?.ErrorCode == "BOARD_NOT_FOUND", 90));
        h.Vision.BoardVisible = true; h.Vision.Calibrated = false;
        Assert.True(await h.RunUntilAsync(() => h.Today()?.ErrorCode == "NOT_CALIBRATED", 90));
        h.Vision.Calibrated = true; h.Vision.Down = true;
        Assert.True(await h.RunUntilAsync(() => h.Today()?.ErrorCode == "VISION_DOWN", 90));
        h.Vision.Down = false;
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 120));
        Assert.Equal(5, h.Today()!.Attempts);
    }

    [Fact]
    public async Task Unity_offline_and_slow_display_fail_with_their_codes()
    {
        var (h, _, _) = await SetupAsync(connect: false);
        using var _h = h;
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "scan_failed", 90));
        Assert.Equal("UNITY_OFFLINE", h.Today()!.ErrorCode);
        await using var cab = await h.ConnectCabinetAsync(new FakeCabinetOptions { SlowDisplay = true });
        Assert.True(await h.RunUntilAsync(() => h.Today()?.ErrorCode == "DISPLAY_TIMEOUT", 120));
        cab.Options.SlowDisplay = false;
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 120));
    }

    [Fact]
    public async Task Hash_mismatch_is_recorded_and_fallback_frames_are_served()
    {
        var (h, cab, _) = await SetupAsync(cabOpt: new FakeCabinetOptions { HashMismatch = true });
        await using var _c = cab; using var _h = h;
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 120));
        var w = h.Db.Q(c => c.QuerySingle<Data.WaveRow>("SELECT * FROM waves"));
        Assert.Equal(0, w.UnityHashOk);
        Assert.Equal(1, w.FallbackUsed);
        Assert.Empty(cab.Errors);
    }

    [Fact]
    public async Task Simulation_exception_needs_teacher_and_pays_no_gold()
    {
        var (h, cab, ids) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        h.Engine.Throw = _ => true;
        var before = Balance(h, ids[0]);
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "needs_teacher", 60));
        Assert.Equal("SIM_ERROR", h.Today()!.ErrorCode);
        Assert.Equal(before, Balance(h, ids[0]));
        Assert.Equal(0, h.Db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM waves")));
        h.Engine.Throw = _ => false;
        Assert.Equal("再スキャンを開始しました", await h.Get<AdminActions>().RetryAsync("test"));
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 60));
    }

    [Fact]
    public async Task Catch_up_after_downtime_until_15_and_skip_after()
    {
        var (h, cab, _) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        // server was down at noon and comes back at 13:20 → runs immediately
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 13, 20, 0, Jst.Offset));
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 60));
        // next day: down until 15:30 → skipped, no loss counted
        h.Clock.Set(new DateTimeOffset(2027, 4, 13, 15, 30, 0, Jst.Offset));
        await h.Runner.StepAsync();
        Assert.Equal("skipped", h.Today()!.Status);
        Assert.Equal(0, h.Get<GameService>().Get().ConsecutiveLosses);
        Assert.Equal(1, h.Db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM waves")));
    }

    [Fact]
    public async Task Weekends_holidays_and_pause_do_not_start_a_wave_and_scan_time_is_configurable()
    {
        var (h, cab, _) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        var settings = h.Get<SettingsService>();
        var s = settings.Load();
        s.Holidays = ["2027-04-12"];
        s.ScanTime = "12:30:00";
        settings.Save(s, "test", h.Get<AuditService>());
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 12, 40, 0, Jst.Offset));
        await h.Runner.StepAsync();
        Assert.Null(h.Today());                                               // holiday
        h.Clock.Set(new DateTimeOffset(2027, 4, 17, 12, 40, 0, Jst.Offset));  // Saturday
        await h.Runner.StepAsync();
        Assert.Null(h.Today());
        h.Get<GameService>().SetPaused(true);
        h.Clock.Set(new DateTimeOffset(2027, 4, 19, 12, 40, 0, Jst.Offset));  // Monday, paused
        await h.Runner.StepAsync();
        Assert.Null(h.Today());
        h.Get<GameService>().SetPaused(false);
        h.Clock.Set(new DateTimeOffset(2027, 4, 20, 12, 29, 59, Jst.Offset)); // before the configured time
        await h.Runner.StepAsync();
        Assert.Null(h.Today());
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 60));
        Assert.Equal(new DateTimeOffset(2027, 4, 21, 12, 30, 0, Jst.Offset), h.Get<GameService>().NextWaveAt());
    }

    [Fact]
    public async Task Restart_in_the_middle_of_a_sequence_resumes_and_finishes_once()
    {
        var root = Path.Combine(Path.GetTempPath(), "tensei-restart-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var start = new DateTimeOffset(2027, 4, 12, 11, 59, 58, Jst.Offset);
            List<string> ids;
            using (var h1 = new ServerHarness(root, start))
            {
                _ = h1.Server;
                ids = h1.SeedStudents(4);
                await h1.StartGameAsync();
                await using var cab1 = await h1.ConnectCabinetAsync(new FakeCabinetOptions { SlowDisplay = true });
                h1.Clock.Set(new DateTimeOffset(2027, 4, 12, 12, 0, 0, Jst.Offset));
                await h1.Runner.StepAsync();
                Assert.Equal("wait_display", h1.Today()!.Phase);       // crash while the scan screen is up
            }
            using var h2 = new ServerHarness(root, new DateTimeOffset(2027, 4, 12, 12, 3, 0, Jst.Offset));
            _ = h2.Server;
            await using var cab2 = await h2.ConnectCabinetAsync();
            Assert.True(await h2.RunUntilAsync(() => h2.Today()?.Status == "published", 60));
            Assert.Equal(1, h2.Db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM waves")));
            Assert.Contains(h2.Get<AuditService>().Recent(), a => a.Action == "day.resume_after_restart");
            // restart while playing: the wave is re-sent to the cabinet after reconnect
        }
        finally { ServerHarness.TryDelete(root); }
    }

    [Fact]
    public async Task Restart_while_playing_resends_wave_play_and_publishes_once()
    {
        var root = Path.Combine(Path.GetTempPath(), "tensei-restart2-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using (var h1 = new ServerHarness(root, new DateTimeOffset(2027, 4, 12, 11, 0, 0, Jst.Offset)))
            {
                _ = h1.Server;
                h1.SeedStudents(4);
                await h1.StartGameAsync();
                await using var cab1 = await h1.ConnectCabinetAsync(new FakeCabinetOptions { NeverFinishWave = true });
                h1.Clock.Set(new DateTimeOffset(2027, 4, 12, 12, 0, 0, Jst.Offset));
                Assert.True(await h1.RunUntilAsync(() => h1.Today()?.Status == "playing", 30));
            }
            using var h2 = new ServerHarness(root, new DateTimeOffset(2027, 4, 12, 12, 1, 0, Jst.Offset));
            _ = h2.Server;
            await using var cab2 = await h2.ConnectCabinetAsync();
            Assert.True(await h2.RunUntilAsync(() => h2.Today()?.Status == "published", 30));
            Assert.Single(cab2.OfType("wave_play"));
            Assert.Equal(0, h2.Db.Q(c => c.ExecuteScalar<int>("SELECT fallback_used FROM waves")));
            Assert.Equal(4 * 2, h2.Db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM gold_ledger")));   // start + one wave each
        }
        finally { ServerHarness.TryDelete(root); }
    }

    [Fact]
    public async Task Three_losses_open_a_represent_request_and_a_win_resets_the_counter()
    {
        var (h, cab, ids) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        h.Engine.Outcome = _ => "loss";
        for (var day = 12; day <= 14; day++)
        {
            h.Clock.Set(new DateTimeOffset(2027, 4, day, 12, 0, 0, Jst.Offset));
            Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 60));
            Assert.Equal("1-1", h.Get<GameService>().Get().CurrentStage);    // failed stage comes again
        }
        Assert.Equal(3, h.Get<GameService>().Get().ConsecutiveLosses);
        Assert.Equal(1, h.Db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM represent_requests WHERE closed_at IS NULL")));
        Assert.Contains(h.Get<AnnouncementService>().Active(), a => a.Kind == "represent");
        Assert.True((await cab.WaitForAsync("result_show", TimeSpan.FromSeconds(2), skip: 2))["data"]!["represent_opened"]!.GetValue<bool>());
        Assert.Equal(100 + 3 * 30, Balance(h, ids[0]));                       // loss on 1-1 pays 30
        Assert.Equal(3, h.Get<GameService>().Attempt(h.Get<GameService>().Get()) - 1);
        h.Engine.Outcome = _ => "win";
        h.Clock.Set(new DateTimeOffset(2027, 4, 15, 12, 0, 0, Jst.Offset));
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 60));
        Assert.Equal(0, h.Get<GameService>().Get().ConsecutiveLosses);
        Assert.Equal("1-2", h.Get<GameService>().Get().CurrentStage);
    }

    [Fact]
    public async Task Clearing_3_5_ends_the_game_and_plays_the_ending()
    {
        var (h, cab, _) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        h.Db.Q(c => c.Execute("UPDATE game SET current_stage='3-5'"));
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 60));
        var g = h.Get<GameService>().Get();
        Assert.True(g.Cleared);
        Assert.True((await cab.WaitForAsync("result_show", TimeSpan.FromSeconds(2)))["data"]!["cleared"]!.GetValue<bool>());
        await cab.WaitForAsync("ending_play", TimeSpan.FromSeconds(2));
        h.Clock.Set(new DateTimeOffset(2027, 4, 13, 12, 0, 0, Jst.Offset));
        await h.Runner.StepAsync();
        Assert.Null(h.Today());                                               // no more waves after the clear
    }

    [Fact]
    public async Task Weekly_top_item_is_announced_on_friday_with_ties()
    {
        var (h, cab, ids) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        var shop = h.Get<ShopService>();
        h.Clock.Set(new DateTimeOffset(2027, 4, 13, 10, 0, 0, Jst.Offset));
        foreach (var id in ids) h.Db.Q(c => c.Execute("INSERT INTO gold_ledger(student_id,delta,reason,created_at) VALUES(@id,500,'admin','2027-04-13T10:00:00+09:00')", new { id }));
        shop.Buy(ids[0], ids[1]); shop.Buy(ids[2], ids[1]); shop.Buy(ids[0], ids[3]); shop.Buy(ids[2], ids[3]); shop.Buy(ids[4], ids[5]);
        h.Clock.Set(new DateTimeOffset(2027, 4, 16, 12, 0, 0, Jst.Offset));      // Friday
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 60));
        await h.Runner.StepAsync();
        var a = h.Get<AnnouncementService>().Active().Single(x => x.Kind == "weekly_top_item");
        Assert.Contains($"{ids[1]}の靴（作：{Cli.ProvisionalClass[1].Nick}）2個", a.Body);
        Assert.Contains($"{ids[3]}の靴（作：{Cli.ProvisionalClass[3].Nick}）2個", a.Body);
        Assert.DoesNotContain(ids[5] + "の靴", a.Body);
        var ann = await cab.WaitForAsync("announce", TimeSpan.FromSeconds(2), d => d["kind"]?.GetValue<string>() == "weekly_top_item");
        Assert.Equal("今週いちばん買われたアイテム", ann["data"]!["title_ja"]!.GetValue<string>());
        await h.Runner.StepAsync();
        Assert.Single(h.Get<AnnouncementService>().Recent(), x => x.Kind == "weekly_top_item");   // once per week
    }

    [Fact]
    public async Task Weekly_announcement_without_purchases_or_wave_comes_at_15()
    {
        var (h, cab, _) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        var s = h.Get<SettingsService>().Load();
        s.Holidays = ["2027-04-16"];
        h.Get<SettingsService>().Save(s, "test", h.Get<AuditService>());
        h.Clock.Set(new DateTimeOffset(2027, 4, 16, 14, 59, 0, Jst.Offset));
        await h.Runner.StepAsync();
        Assert.DoesNotContain(h.Get<AnnouncementService>().Recent(), x => x.Kind == "weekly_top_item");
        h.Clock.Set(new DateTimeOffset(2027, 4, 16, 15, 0, 0, Jst.Offset));
        await h.Runner.StepAsync();
        Assert.Equal("今週は購入がありませんでした", h.Get<AnnouncementService>().Recent().Single(x => x.Kind == "weekly_top_item").Body);
    }

    [Fact]
    public async Task Precheck_ten_minutes_before_warns_when_camera_is_down()
    {
        var (h, cab, _) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        h.Vision.Down = true;
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 11, 50, 0, Jst.Offset));
        await h.Runner.StepAsync();
        var e = await cab.WaitForAsync("error_show", TimeSpan.FromSeconds(2), d => d["code"]?.GetValue<string>() == "PRECHECK");
        Assert.Contains("カメラ", e["data"]!["message_ja"]!.GetValue<string>());
        Assert.Contains(h.Get<Alerts>().Recent(), a => a.Text.StartsWith("ウェーブ前の点検"));
    }

    [Fact]
    public async Task Preview_scan_shows_ranges_flags_misplaced_and_has_a_cooldown()
    {
        var (h, cab, ids) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 10, 0, 0, Jst.Offset));
        h.Vision.Pieces[0] = (8 * 120 + 60, 3 * 120 + 60, 90);                  // on the lane → misplaced
        var browser = await h.LoginAsync(ids[0]);
        var r = await ServerHarness.PostFormAsync(browser, "/preview", []);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var show = await cab.WaitForAsync("preview_show", TimeSpan.FromSeconds(5));
        var pl = show["data"]!["placements"]!.AsArray();
        Assert.Equal(ids.Count, pl.Count);
        Assert.True(pl.Single(p => p!["unit"]!.GetValue<string>() == ids[0])!["misplaced"]!.GetValue<bool>());
        Assert.Equal(60, show["data"]!["duration_s"]!.GetValue<int>());
        await Task.Delay(200);
        var again = await ServerHarness.PostFormAsync(browser, "/preview", []);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("待ってください", await again.Content.ReadAsStringAsync());
        // blackout 15 min before the wave
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 11, 50, 0, Jst.Offset));
        Assert.Equal("ウェーブ直前は使えません", h.Runner.PreviewBlockedReason(h.Get<SettingsService>().Load()));
    }

    [Fact]
    public async Task Cabinet_protocol_envelopes_and_hello_state_match_I5()
    {
        var (h, cab, _) = await SetupAsync();
        await using var _c = cab; using var _h = h;
        var ack = await cab.WaitForAsync("hello_ack", TimeSpan.FromSeconds(2));
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\+09:00$", ack["ts"]!.GetValue<string>());
        Assert.True(ack["seq"]!.GetValue<long>() >= 1);
        foreach (var k in new[] { "server_version", "library_hash", "fid_white", "scan_bg", "board_px" }) Assert.NotNull(ack["data"]![k]);
        var roster = (await cab.WaitForAsync("roster", TimeSpan.FromSeconds(2)))["data"]!["units"]!.AsArray();
        foreach (var k in new[] { "id", "display_name", "unit_name", "marker_id", "skill_name", "preview", "face_url", "equipped" }) Assert.NotNull(roster[0]![k]);
        Assert.True(roster[0]!.AsObject().ContainsKey("avatar_url"));   // null until a VRM is imported and allowed (REQ-0014)
        var bm = (await cab.WaitForAsync("board_map", TimeSpan.FromSeconds(2)))["data"]!;
        foreach (var k in new[] { "stage", "next_wave_at", "attempt", "consecutive_losses", "game_state" }) Assert.True(bm.AsObject().ContainsKey(k), k);
        Assert.Equal(18, bm["stage"]!["map"]!["rows"]!.AsArray().Count);
        await h.RunUntilAsync(() => h.Today()?.Status == "published", 60);
        var seqs = cab.Received.Select(m => m["seq"]!.GetValue<long>()).ToList();
        Assert.Equal(seqs.Order(), seqs);
        var play = cab.OfType("wave_play").Single()["data"]!;
        foreach (var k in new[] { "wave_id", "bundle_url", "bundle_sha256", "final_hash", "checkpoints_url", "speed" }) Assert.NotNull(play[k]);
        Assert.True(play.AsObject().ContainsKey("text_digest"));   // REQ-0031: null here (the stub engine writes no digest) → hash-only check
        var res = cab.OfType("result_show").Single()["data"]!.AsObject();
        foreach (var k in new[] { "wave_id", "stage_id", "outcome", "temple_hp", "gold", "mvp", "next_stage_id", "represent_opened", "cleared" }) Assert.True(res.ContainsKey(k), k);
        var scanBegin = cab.OfType("scan_begin").Single()["data"]!;
        Assert.Matches(@"^\d{8}T\d{6}-[0-9a-f]{4}$", scanBegin["scan_id"]!.GetValue<string>());
        Assert.Equal("daily", scanBegin["reason"]!.GetValue<string>());
        // REST endpoints of §12.2 with the cabinet token
        var http = h.CabinetHttp();
        var id = play["wave_id"]!.GetValue<long>();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/cabinet/waves/{id}/frames")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/cabinet/roster")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/cabinet/avatars/aoi.vrm")).StatusCode);
    }

    [Fact]
    public async Task New_cabinet_connection_replaces_the_old_one()
    {
        var (h, cab, _) = await SetupAsync();
        using var _h = h;
        await using var cab2 = await h.ConnectCabinetAsync();
        for (var i = 0; i < 100 && cab.IsOpen; i++) await Task.Delay(20);
        Assert.False(cab.IsOpen);
        Assert.True(h.Get<CabinetHub>().Connected);
        await cab.DisposeAsync();
    }
}
