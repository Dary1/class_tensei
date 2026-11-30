using System.Text.Json.Nodes;
using Tensei.Server.Engine;
using Tensei.Server.Game;
using Tensei.Server.Infra;
using Tensei.Server.Services;
using Xunit;

namespace Tensei.Server.Tests;

[Trait("Category", "Unit")]
public class UnitTests
{
    [Fact]
    public void LoginCode_alphabet_format_and_normalisation()
    {
        for (var i = 0; i < 200; i++)
        {
            var c = LoginCodes.Generate();
            Assert.Equal(8, c.Length);
            Assert.True(LoginCodes.WellFormed(c));
            Assert.DoesNotContain(c, ch => "01IOL".Contains(ch));
        }
        Assert.Equal("KM7Q4TZP", LoginCodes.Normalize(" km7q-4tzp "));
        Assert.Equal("KM7Q4TZP", LoginCodes.Normalize("ＫＭ７Ｑ－４ＴＺＰ"));   // full-width input from phones
        Assert.False(LoginCodes.WellFormed(LoginCodes.Normalize("KM7Q-4TZ")));
        Assert.False(LoginCodes.WellFormed("KM7Q4TZ1"));
        var h = LoginCodes.Hash("KM7Q4TZP");
        Assert.True(LoginCodes.Verify(h, "KM7Q4TZP"));
        Assert.False(LoginCodes.Verify(h, "KM7Q4TZQ"));
        Assert.DoesNotContain("KM7Q4TZP", h);
    }

    [Theory]
    [InlineData(1, true, 100)] [InlineData(1, false, 30)] [InlineData(6, true, 200)] [InlineData(6, false, 60)]
    [InlineData(15, true, 380)] [InlineData(15, false, 110)]
    public void Economy_rewards_follow_10_game_rules_13(int n, bool win, int gold) =>
        Assert.Equal(gold, new Economy(100, 100, 20, 30, 3).Reward(n, win));

    [Fact]
    public void Placement_px_to_lu_rounds_half_away_and_wraps_heading()
    {
        var p = Placement.FromScan("mina", 627.6, 974.4, 359.6);
        Assert.Equal(5230, p.X);           // 627.6 × 25/3 = 5230
        Assert.Equal(8120, p.Y);
        Assert.Equal(0, p.Facing);         // 359.6 → 360 → 0
        Assert.Equal(1, Placement.FromScan("a", 0.06, 0, 90.5).X);   // 0.5 lu → 1 (half away from zero)
        Assert.Equal(91, Placement.FromScan("a", 0, 0, 90.5).Facing);
        Assert.Equal(17999, Placement.FromScan("a", 2159.88, 0, 0).X);
    }

    [Fact]
    public void Jst_is_fixed_plus_nine_without_dst()
    {
        // UTC 2027-03-31T15:30Z is already April 1st in Japan; no DST shift in summer either.
        var t = new DateTimeOffset(2027, 3, 31, 15, 30, 0, TimeSpan.Zero);
        Assert.Equal(new DateOnly(2027, 4, 1), Jst.Date(t));
        Assert.Equal(new TimeOnly(0, 30), Jst.TimeOfDay(t));
        var summer = new DateTimeOffset(2027, 7, 1, 3, 0, 0, TimeSpan.Zero);
        Assert.Equal(new TimeOnly(12, 0), Jst.TimeOfDay(summer));
        Assert.Equal("2027-07-01T12:00:00+09:00", Jst.Iso(summer));
        Assert.Equal(1, Jst.IsoWeekday(new DateOnly(2027, 4, 12)));
        Assert.Equal(7, Jst.IsoWeekday(new DateOnly(2027, 4, 18)));
        Assert.Equal(new DateOnly(2027, 4, 12), Jst.WeekStart(new DateOnly(2027, 4, 18)));
    }

    [Fact]
    public void Schedule_settings_validation_and_school_days()
    {
        var s = new ScheduleSettings { Holidays = ["2027-04-14"] };
        Assert.True(s.IsSchoolDay(new DateOnly(2027, 4, 12)));
        Assert.False(s.IsSchoolDay(new DateOnly(2027, 4, 14)));
        Assert.False(s.IsSchoolDay(new DateOnly(2027, 4, 17)));
        Assert.Throws<ArgumentException>(() => SettingsService.Validate(new ScheduleSettings { ScanTime = "15:00:00", CatchupUntil = "12:00:00" }));
        Assert.Throws<ArgumentException>(() => SettingsService.Validate(new ScheduleSettings { RetryIntervalS = 1 }));
        Assert.ThrowsAny<FormatException>(() => SettingsService.Validate(new ScheduleSettings { ScanTime = "noon" }));
    }

    [Fact]
    public void Scan_error_texts_are_japanese_and_name_students()
    {
        Assert.Equal("駒が見つかりません：ミナ、ケン", DayRunner.ErrorText("MISSING_PIECES", ["ミナ", "ケン"], [], []));
        Assert.Contains("31", DayRunner.ErrorText("UNEXPECTED_PIECES", [], [31], []));
        Assert.Contains("カメラ", DayRunner.ErrorText("VISION_DOWN", [], [], []));
    }

    [Fact]
    public void Misplaced_detects_non_buildable_cells()
    {
        var stage = new StageFile("1-1", (JsonObject)Yaml.ToJson(TestWorld.StageYaml("1-1"))!, "x");
        Assert.False(DayRunner.Misplaced(stage, new Placement("a", 3500, 3500, 0)));   // '.'
        Assert.True(DayRunner.Misplaced(stage, new Placement("a", 8500, 3500, 0)));    // lane '='
        Assert.True(DayRunner.Misplaced(stage, new Placement("a", 3500, 5500, 0)));    // rock '#'
        Assert.True(DayRunner.Misplaced(stage, new Placement("a", 500, 500, 0)));      // keep-out ring
        Assert.True(DayRunner.Misplaced(stage, new Placement("a", -1, 500, 0)));
    }

    [Fact]
    public void Bundle_helpers_flatten_params_and_convert_seconds()
    {
        var p = (JsonObject)JsonNode.Parse("""{"slow_pct":{"type":"percent","value":40},"radius":{"type":"cells","value":2.5}}""")!;
        Assert.Equal("""{"radius":2.5,"slow_pct":40}""", BundleBuilder.FlatParams(p).ToJsonString());
        Assert.Equal(180, BundleBuilder.Ticks(9));
        Assert.Equal(67, BundleBuilder.Ticks(3.35));   // 67.0
        Assert.Equal(1, BundleBuilder.Ticks(0.01));
    }

    [Fact]
    public void Vision_result_parsing()
    {
        var r = Game.VisionClient.Parse("""
            {"api_version":"1","ok":false,"error_code":"MISSING_PIECES","pieces":[{"id":3,"x_px":421.9,"y_px":1359.5,"heading_deg":182.5,"upright":true}],
             "missing":[7,12],"unexpected":[],"duplicates":[],"not_upright":[]}
            """);
        Assert.False(r.Ok);
        Assert.Equal("MISSING_PIECES", r.ErrorCode);
        Assert.Equal([7, 12], r.Missing);
        Assert.Single(r.Pieces);
        Assert.Equal(182.5, r.Pieces[0].HeadingDeg);
    }

    [Fact]
    public void Yaml_scalars_are_typed()
    {
        var n = Yaml.ToJson("a: 2\nb: 2.5\nc: hello\nd: true\ne: [1, x]\nf: \"3\"")!;
        Assert.Equal(2, n["a"]!.GetValue<int>());
        Assert.Equal(2.5, n["b"]!.GetValue<double>());
        Assert.Equal("hello", n["c"]!.GetValue<string>());
        Assert.True(n["d"]!.GetValue<bool>());
        Assert.Equal("x", n["e"]![1]!.GetValue<string>());
        Assert.Equal("3", n["f"]!.GetValue<string>());
    }

    [Fact]
    public void Ingest_validation_rules()
    {
        var unit = (JsonObject)JsonNode.Parse("""{"schema":1,"name":"騎士","stats":{"hp":5,"atk":5,"range":5,"speed":5},"skill":{"name":"斬"}}""")!;
        Assert.Null(IngestService.Validate("unit", unit, "function cast(me) end", "# card"));
        unit["stats"]!["hp"] = 6;
        Assert.Contains("合計", IngestService.Validate("unit", unit, "function cast(me) end", "# card"));
        var item = (JsonObject)JsonNode.Parse("""{"schema":1,"name":"靴","stats":{"speed":3,"hp":2}}""")!;
        Assert.Contains("プラス", IngestService.Validate("item", item, "", "# x {{author}}"));
        item["stats"] = JsonNode.Parse("""{"speed":2}""");
        Assert.Contains("author", IngestService.Validate("item", item, "", "# x"));
        Assert.Null(IngestService.Validate("item", item, "", "# x {{author}}"));
    }

    [Fact]
    public void Stub_engine_is_deterministic()
    {
        var e = new StubWaveEngine();
        var b = """{"wave_id":3,"units":[{"id":"a","skill":{"name":"s"}},{"id":"b","skill":{"name":"t"}}],"placements":[{"unit":"a","x":1,"y":2,"facing":0}]}""";
        var r1 = e.Run(b, default); var r2 = e.Run(b, default);
        Assert.Equal(r1.ResultJson, r2.ResultJson);
        var res = JsonNode.Parse(r1.ResultJson)!;
        Assert.Equal(res["final_hash"]!.GetValue<string>(), res["checkpoints"]!.AsArray()[^1]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{16}$", res["final_hash"]!.GetValue<string>());
    }

    [Fact]
    public void Login_throttle_limits_per_ip_and_globally()
    {
        var clock = new FakeClock(DateTimeOffset.UnixEpoch);
        var t = new LoginThrottle(clock);
        for (var i = 0; i < 10; i++) Assert.True(t.TryAcquire("s", "1.1.1.1", 10, 60));
        Assert.False(t.TryAcquire("s", "1.1.1.1", 10, 60));
        Assert.True(t.TryAcquire("s", "2.2.2.2", 10, 60));
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(t.TryAcquire("s", "1.1.1.1", 10, 60));
        var g = new LoginThrottle(clock);
        for (var i = 0; i < 60; i++) Assert.True(g.TryAcquire("s", "10.0.0." + i, 10, 60));
        Assert.False(g.TryAcquire("s", "10.0.1.1", 10, 60));
    }
}
