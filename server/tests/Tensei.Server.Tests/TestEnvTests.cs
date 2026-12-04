using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Ending;
using Tensei.Server.TestEnv;
using Xunit;

namespace Tensei.Server.Tests;

/// <summary>Test-wave environment (spec 4.3, 40-server §9) through the real pipeline, incl. hostile Lua run out of process.</summary>
[Trait("Category", "Integration")]
public class TestEnvTests
{
    const string GoodSkill = "function cast(me)\n  me:damage(me:find(\"most_advanced\"), { power = P.power })\n  me:log(\"えい！\")\nend\n";

    static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
    }

    /// <summary>A class repo with content/test (one map, one wave, one ally) and the student's folder on main and on a branch.</summary>
    internal static void CreateClassRepo(string root, string sid, string mainSkill, string? branchSkill = null)
    {
        var repo = Path.Combine(root, "classrepo");
        if (!Directory.Exists(repo)) Git(root, "init", "-q", "-b", "main", repo);
        var t = Path.Combine(repo, "content", "test");
        Directory.CreateDirectory(Path.Combine(t, "maps")); Directory.CreateDirectory(Path.Combine(t, "waves"));
        Directory.CreateDirectory(Path.Combine(t, "allies", "test_tank", "unit"));
        File.WriteAllText(Path.Combine(t, "test_rules.yaml"), "schema: 1\ncooldown_seconds_all_levels: 6\n");
        File.WriteAllText(Path.Combine(t, "maps", "test_line.yaml"), TestWorld.StageYaml("1-1").Replace("id: \"1-1\"", "id: \"test_line\"").Split("groups:")[0] + "groups: []\n");
        File.WriteAllText(Path.Combine(t, "waves", "grunts_5.yaml"), "- { at_s: 1.0, enemy: grunt, count: 5, interval_s: 1.0, lane: A, level: 1 }\n");
        File.WriteAllText(Path.Combine(t, "allies", "test_tank", "unit", "unit.yaml"), "schema: 1\nname: テスト用タンク\nstats: { hp: 9, atk: 3, range: 3, speed: 5 }\nskill:\n  name: 挑発\n  trigger: { kind: enemy_in_range }\n  params: {}\n");
        File.WriteAllText(Path.Combine(t, "allies", "test_tank", "unit", "skill.lua"), "function cast(me)\nend\n");
        WriteStudent(repo, sid, mainSkill);
        Git(repo, "add", "-A"); Git(repo, "-c", "user.email=t@t", "-c", "user.name=t", "commit", "-q", "-m", "main");
        if (branchSkill != null)
        {
            Git(repo, "checkout", "-q", "-b", sid + "/try");
            WriteStudent(repo, sid, branchSkill);
            Git(repo, "add", "-A"); Git(repo, "-c", "user.email=t@t", "-c", "user.name=t", "commit", "-q", "-m", "branch");
            Git(repo, "checkout", "-q", "main");
        }
    }

    static void WriteStudent(string repo, string sid, string skill)
    {
        var d = Path.Combine(repo, "content", "students", sid, "unit");
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(repo, "content", "students", sid, "student.yaml"), $"schema: 1\nid: {sid}\navatar:\n  source: none\n");
        File.WriteAllText(Path.Combine(d, "unit.yaml"), "schema: 1\nname: 試しの騎士\nstats: { hp: 5, atk: 5, range: 5, speed: 5 }\nskill:\n  name: 斬撃\n  trigger: { kind: enemy_in_range }\n  params:\n    power: { type: power, value: 150 }\n");
        File.WriteAllText(Path.Combine(d, "skill.lua"), skill);
        File.WriteAllText(Path.Combine(d, "card.md"), "# {{unit.name}}\n攻撃力の{{P.power}}%\n");
    }

    static async Task<long> RunAsync(ServerHarness h, HttpClient c, object body)
    {
        var tok = await ServerHarness.AntiforgeryTokenAsync(c, "/test");
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/test/runs") { Content = JsonContent.Create(body) };
        req.Headers.Add("RequestVerificationToken", tok);
        var r = await c.SendAsync(req);
        var j = await r.Content.ReadFromJsonAsync<JsonObject>();
        Assert.True(r.IsSuccessStatusCode, j?.ToJsonString());
        var id = j!["id"]!.GetValue<long>();
        var svc = h.Get<TestEnvService>();
        await svc.RunIsolatedAsync(id);
        // the server's own worker may have claimed the run first (REQ-0023): wait until whoever runs it has finished
        // timing-ok: liveness deadline (the run normally ends in seconds; 120 s only catches a run that never ends)
        var t0 = DateTime.UtcNow;
        while (svc.StatusOf(id) is "queued" or "running" && DateTime.UtcNow - t0 < TimeSpan.FromSeconds(120)) await Task.Delay(100);
        return id;
    }

    static object Body(string source = "main", string? reference = null, string kind = "wave") => new
    {
        kind, source, @ref = reference, map = "test_line", wave = "grunts_5", me = new { x = 9.5, y = 6.5, facing = 270 },
        items = Array.Empty<string>(), allies = new[] { "test_tank" }, allies_at = new[] { new { x = 7.5, y = 9.5 } },
    };

    [Fact]
    public async Task A_test_wave_runs_out_of_process_with_the_flat_public_cooldown_and_a_replay()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(2);
        CreateClassRepo(h.Root, ids[0], GoodSkill, GoodSkill.Replace("えい！", "ブランチ版！"));
        await h.Get<Services.IngestService>().RunAsync("test");
        var c = await h.LoginAsync(ids[0]);
        var pr = await c.GetAsync("/test");
        Assert.True(pr.IsSuccessStatusCode, string.Join(" | ", h.LogLines.Where(l => l.StartsWith("Error")).Take(3)));
        var page = await pr.Content.ReadAsStringAsync();
        Assert.Contains("test_line", page);
        Assert.Contains(ids[0] + "/try", page);                                 // own branch offered
        var id = await RunAsync(h, c, Body());
        var run = h.Get<TestEnvService>().Run(id, ids[0])!;
        Assert.True(run.Status == "done", run.Error);
        var res = JsonNode.Parse(File.ReadAllText(Path.Combine(run.ResultPath!, "result.json")))!;
        Assert.Contains(res["log"]!.AsArray(), l => l!["text"]?.GetValue<string>() == "えい！");
        Assert.True(res["units"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == ids[0])!["casts"]!.GetValue<int>() > 0);
        var html = await c.GetStringAsync($"/test/runs/{id}");
        Assert.Contains("リプレイ", html);
        var frames = await c.GetAsync($"/api/test/runs/{id}/frames");
        Assert.Equal(HttpStatusCode.OK, frames.StatusCode);
        Assert.Equal("gzip", frames.Content.Headers.ContentEncoding.Single());
        using var gz = new System.IO.Compression.GZipStream(await frames.Content.ReadAsStreamAsync(), System.IO.Compression.CompressionMode.Decompress);
        var doc = JsonNode.Parse(gz)!;
        Assert.True(doc["frames"]!.AsArray().Count > 10);
        // test cooldown is the flat public 6 s (120 ticks), never the hidden table
        Assert.All(doc["frames"]!.AsArray(), f => Assert.Equal(120, f!["u"]![0]![7]!.GetValue<int>()));
        // the branch source runs the branch's script
        var bid = await RunAsync(h, c, Body("branch", ids[0] + "/try"));
        var bres = JsonNode.Parse(File.ReadAllText(Path.Combine(h.Get<TestEnvService>().Run(bid, ids[0])!.ResultPath!, "result.json")))!;
        Assert.Contains(bres["log"]!.AsArray(), l => l!["text"]?.GetValue<string>() == "ブランチ版！");
        // another student cannot read the run nor use my branch
        var other = await h.LoginAsync(ids[1]);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/test/runs/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/test/runs/{id}/frames")).StatusCode);
        Assert.DoesNotContain("リプレイ", await other.GetStringAsync($"/test/runs/{id}"));
        var steal = await RunAsync(h, other, Body("branch", ids[0] + "/try"));
        Assert.Equal("そのソースは使えません", h.Get<TestEnvService>().Run(steal, ids[1])!.Error);
    }

    [Fact]
    public async Task B_hostile_scripts_and_limits_never_take_the_server_down()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(1);
        CreateClassRepo(h.Root, ids[0], "function cast(me)\n  while true do end\nend\n",
            "local t = {}\nfunction cast(me)\n  while true do t[#t + 1] = string.rep(\"x\", 1000) end\nend\n");
        await h.Get<Services.IngestService>().RunAsync("test");
        var c = await h.LoginAsync(ids[0]);
        var loop = await RunAsync(h, c, Body());
        var r1 = h.Get<TestEnvService>().Run(loop, ids[0])!;
        Assert.Equal("done", r1.Status);                                         // instruction limit → lua_error, wave continues
        Assert.NotEmpty(JsonNode.Parse(File.ReadAllText(Path.Combine(r1.ResultPath!, "result.json")))!["errors"]!.AsArray());
        var bomb = await RunAsync(h, c, Body("branch", ids[0] + "/try"));
        Assert.Contains(h.Get<TestEnvService>().Run(bomb, ids[0])!.Status, new[] { "done", "error" });
        // wall-clock kill and heap limit of the child process
        var opt = h.Get<Infra.TenseiOptions>();
        opt.TestRunTimeoutS = 0;
        var killed = await RunAsync(h, c, Body());
        Assert.Equal("処理が長すぎます（0秒で止めました）", h.Get<TestEnvService>().Run(killed, ids[0])!.Error);
        opt.TestRunTimeoutS = 60; opt.TestRunHeapLimitMb = 1;
        var oom = await RunAsync(h, c, Body());
        Assert.Equal("error", h.Get<TestEnvService>().Run(oom, ids[0])!.Status);
        opt.TestRunHeapLimitMb = 512;
        Assert.Equal(HttpStatusCode.OK, (await h.Anonymous().GetAsync("/healthz")).StatusCode);    // server alive
        // own tests button runs the student's tests/*.lua (none here → reported, not crashed)
        var tests = await RunAsync(h, c, Body(kind: "tests"));
        Assert.Contains(h.Get<TestEnvService>().Run(tests, ids[0])!.Status, new[] { "done", "error" });
    }

    [Fact]
    public async Task C_limits_queue_and_production_stages_are_unreachable()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(1);
        CreateClassRepo(h.Root, ids[0], GoodSkill);
        await h.Get<Services.IngestService>().RunAsync("test");
        var t = h.Get<TestEnvService>();
        Assert.Throws<TestEnvException>(() => t.Enqueue(ids[0], new TestRequest("main", null, "1-1", "", 5.5, 5.5, 0, [], [], [])));   // a production stage id
        var prod = t.Enqueue(ids[0], new TestRequest("main", null, "stage_1_1", "", 5.5, 5.5, 0, [], [], []));
        t.Execute(prod);
        Assert.Equal("そのマップはありません", t.Run(prod, ids[0])!.Error);
        Assert.Throws<TestEnvException>(() => t.Enqueue(ids[0], new TestRequest("main", null, "../../private", "", 5.5, 5.5, 0, [], [], [])));
        var q = t.Enqueue(ids[0], new TestRequest("main", null, "test_line", "", 5.5, 5.5, 0, [], [], []));
        Assert.Equal("前のテストが終わるまで待ってください", Assert.Throws<TestEnvException>(() => t.Enqueue(ids[0], new TestRequest("main", null, "test_line", "", 5.5, 5.5, 0, [], [], []))).Message);
        t.Execute(q);
        h.Db.Q(c => c.Execute("UPDATE test_runs SET status='done'"));
        for (var i = 0; i < 28; i++) h.Db.Q(c => c.Execute("INSERT INTO test_runs(student_id,created_at,status) VALUES(@s,'2027-04-12T10:00:00+09:00','done')", new { s = ids[0] }));
        Assert.Contains("30回", Assert.Throws<TestEnvException>(() => t.Enqueue(ids[0], new TestRequest("main", null, "test_line", "", 5.5, 5.5, 0, [], [], []))).Message);
    }

    [Fact]
    public async Task D_ending_json_on_a_seeded_database()
    {
        var (h, cab, ids) = await DayLoopHelpers.PlayedDayAsync();
        await using var _c = cab; using var _h = h;
        h.Clock.Advance(TimeSpan.FromHours(3));
        h.Get<Services.ShopService>().Buy(ids[2], ids[1]); h.Get<Services.ShopService>().Buy(ids[3], ids[1]); h.Get<Services.ShopService>().Buy(ids[3], ids[4]);
        h.Engine.Outcome = b => b["stage"]!["id"]!.GetValue<string>() == "1-2" ? "loss" : "win";
        h.Clock.Set(new DateTimeOffset(2027, 4, 13, 12, 0, 0, Infra.Jst.Offset));
        Assert.True(await h.RunUntilAsync(() => h.Today()?.Status == "published", 120));
        var e = await h.Get<EndingService>().BuildAsync();
        Assert.Equal(2, e["waves"]!.GetValue<int>());
        Assert.Equal(1, e["wins"]!.GetValue<int>());
        Assert.Equal("1-1", e["mvp_wave"]!["stage_id"]!.GetValue<string>());
        Assert.Equal(ids[1], e["popular_items"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(2, e["popular_items"]![0]!["purchases"]!.GetValue<int>());
        Assert.Equal(6, e["students"]!.AsArray().Count);
        Assert.Equal(1, e["stages"]!.AsArray().Count(s => s!["cleared_at"] != null));
        var json = await h.CabinetHttp().GetStringAsync("/api/cabinet/ending");
        Assert.Contains("popular_items", json);
        Assert.Equal(HttpStatusCode.Unauthorized, (await (await h.LoginAsync(ids[0])).GetAsync("/api/cabinet/ending")).StatusCode);
    }
}
