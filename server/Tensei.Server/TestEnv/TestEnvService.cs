using System.Diagnostics;
using System.Formats.Tar;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Dapper;
using Tensei.Content;
using Tensei.Core;
using Tensei.Library;
using Tensei.Server.Data;
using Tensei.Server.Engine;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.TestEnv;

public sealed class TestEnvException(string m) : Exception(m);

/// <summary>A test-wave request (30-content-format §9); positions in マス.</summary>
public sealed record TestRequest(string Source, string? Ref, string Map, string Wave, double X, double Y, int Facing,
    List<string> Items, List<string> Allies, List<(double X, double Y)> AlliesAt);

/// <summary>
/// The student test-wave environment (spec 4.3, 40-server §9). Only `content/test` maps/waves/allies are reachable;
/// production stages and the hidden cooldown table have no access path here (test bundles use the flat public cooldown).
/// One background worker; ≤ 1 queued run per student; ≤ 30 runs per student per day.
/// </summary>
public sealed class TestEnvService(Db db, IClock clock, ContentStore content, TenseiOptions opt, CoreWaveEngine engine, ShopService shop,
    Catalog catalog, StudentService students, ILogger<TestEnvService> log) : BackgroundService
{
    public const int PerDay = 30;
    readonly Channel<long> _queue = Channel.CreateUnbounded<long>();
    string RunsDir => Path.Combine(opt.StatePath, "test-runs");

    // ---------------------------------------------------------------- content export

    /// <summary>Extracts `paths` of a commit from the mirror into a cache dir (git archive); returns the root.</summary>
    string Export(string commit, string key, params string[] paths)
    {
        var dir = Path.Combine(opt.StatePath, "export", key + "-" + commit[..12]);
        if (Directory.Exists(dir)) return dir;
        paths = paths.Where(p => content.TreeId(commit, p) != null).ToArray();   // git archive fails on missing paths
        if (paths.Length == 0) throw new TestEnvException("内容がありません");
        var tmp = dir + ".tmp" + Environment.ProcessId;
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        Directory.CreateDirectory(tmp);
        var psi = new ProcessStartInfo("git") { WorkingDirectory = content.MirrorPath, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "archive", "--format=tar", commit, "--" }.Concat(paths)) psi.ArgumentList.Add(a);
        using (var p = Process.Start(psi)!)
        {
            using var ms = new MemoryStream();
            p.StandardOutput.BaseStream.CopyTo(ms);
            p.WaitForExit();
            if (p.ExitCode != 0) throw new TestEnvException("内容を取り出せませんでした");
            ms.Position = 0;
            TarFile.ExtractToDirectory(ms, tmp, overwriteFiles: true);
        }
        try { Directory.Move(tmp, dir); }
        catch (IOException) when (Directory.Exists(dir)) { try { Directory.Delete(tmp, true); } catch (IOException) { } }   // exported concurrently
        return dir;
    }

    public sealed record Env(TestEnvironment Value, string ContentRoot, string Commit);

    public Env? LoadEnv()
    {
        var head = content.Head();
        if (head == null || content.TreeId(head, "content/test") == null) return null;
        string root;
        try { root = Export(head, "test", "content/test", "content/rules"); }
        catch (TestEnvException e) { log.LogWarning("content/test export failed: {Err}", e.Message); return null; }
        var r = TestEnvironmentLoader.Load(Path.Combine(root, "content"));
        if (!r.Ok) { log.LogWarning("content/test invalid: {E}", string.Join("; ", r.Errors.Select(e => e.Code))); return null; }
        return new Env(r.Value, Path.Combine(root, "content"), head);
    }

    public List<string> Waves(Env env) =>
        Directory.Exists(Path.Combine(env.ContentRoot, "test", "waves"))
            ? Directory.GetFiles(Path.Combine(env.ContentRoot, "test", "waves"), "*.yaml").Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.Ordinal).ToList()
            : [];

    /// <summary>Sources a student may test: approved, main, and only their own branches refs/heads/&lt;id&gt;/*.</summary>
    public List<string> MyBranches(string sid) => content.Branches(sid + "/");

    (string Commit, string Label)? ResolveSource(string sid, string source, string? reference)
    {
        switch (source)
        {
            case "approved":
                var rev = db.Q(c => c.QueryFirstOrDefault<RevisionRow>("SELECT * FROM revisions WHERE student_id=@sid AND kind='unit' AND status='approved' ORDER BY id DESC LIMIT 1", new { sid }));
                return rev?.CommitSha is { Length: 40 } cs && content.Head(cs) != null ? (cs, "承認済み") : null;
            case "main":
                return content.Head() is { } h ? (h, "main") : null;
            case "branch":
                if (reference == null || !reference.StartsWith(sid + "/", StringComparison.Ordinal) || reference.Contains("..")) return null;
                return content.Head("refs/heads/" + reference) is { } b ? (b, reference) : null;
        }
        return null;
    }

    StudentContent LoadStudent(string sid, string commit)
    {
        if (content.TreeId(commit, $"content/students/{sid}") == null) throw new TestEnvException("そのソースにはあなたのフォルダがありません");
        var root = Export(commit, "student-" + sid, $"content/students/{sid}");
        var r = StudentFolder.Load(Path.Combine(root, "content", "students", sid));
        if (!r.Ok) throw new TestEnvException("読み込めません：" + string.Join("、", r.Errors.Take(3).Select(e => e.Message)));
        return r.Value;
    }

    // ---------------------------------------------------------------- queue

    public long Enqueue(string sid, TestRequest req, string kind = "wave")
    {
        var day = Jst.DateStr(Jst.Date(clock.Now));
        var today = db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM test_runs WHERE student_id=@sid AND created_at >= @day", new { sid, day }));
        if (today >= PerDay) throw new TestEnvException($"今日はもう{PerDay}回使いました。明日また試してください");
        var queued = db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM test_runs WHERE student_id=@sid AND status IN ('queued','running')", new { sid }));
        if (queued > 0) throw new TestEnvException("前のテストが終わるまで待ってください");
        Validate(req);
        var json = new JsonObject
        {
            ["kind"] = kind, ["student"] = sid, ["source"] = req.Source, ["ref"] = req.Ref, ["map"] = req.Map, ["wave"] = req.Wave,
            ["me"] = new JsonObject { ["x"] = req.X, ["y"] = req.Y, ["facing"] = req.Facing },
            ["items"] = new JsonArray(req.Items.Select(i => (JsonNode)i).ToArray()), ["allies"] = new JsonArray(req.Allies.Select(i => (JsonNode)i).ToArray()),
            ["allies_at"] = new JsonArray(req.AlliesAt.Select(a => (JsonNode)new JsonObject { ["x"] = a.X, ["y"] = a.Y }).ToArray()),
        };
        var id = db.Q(c => c.ExecuteScalar<long>("INSERT INTO test_runs(student_id,created_at,status,request_json) VALUES(@sid,@now,'queued',@j); SELECT last_insert_rowid();",
            new { sid, now = Jst.Iso(clock.Now), j = json.ToJsonString() }));
        _queue.Writer.TryWrite(id);
        // keep the result files of the latest 20 runs per student (frames are ~1 MB each)
        foreach (var old in db.Q(c => c.Query<(long Id, string? Path)>("SELECT id, result_path FROM test_runs WHERE student_id=@sid AND result_path IS NOT NULL ORDER BY id DESC LIMIT -1 OFFSET 20", new { sid }).ToList()))
        {
            try { if (old.Path != null && Directory.Exists(old.Path)) Directory.Delete(old.Path, true); } catch (IOException) { }
            db.Q(c => c.Execute("UPDATE test_runs SET result_path=NULL WHERE id=@id", new { id = old.Id }));
        }
        return id;
    }

    static readonly System.Text.RegularExpressions.Regex Name = new("^[a-z][a-z0-9_]{0,39}$");

    static void Validate(TestRequest r)
    {
        if (r.Source is not ("approved" or "main" or "branch")) throw new TestEnvException("ソースが正しくありません");
        if (!Name.IsMatch(r.Map) || (r.Wave != "" && !Name.IsMatch(r.Wave))) throw new TestEnvException("マップかテストウェーブが正しくありません");
        if (r.X is < 0 or >= 18 || r.Y is < 0 or >= 18) throw new TestEnvException("盤の外です");
        if (r.Allies.Count > 6 || r.Allies.Count != r.AlliesAt.Count || r.Allies.Any(a => !Name.IsMatch(a))) throw new TestEnvException("味方の指定が正しくありません");
        if (r.Items.Count > 3) throw new TestEnvException("アイテムは3つまでです");
    }

    public sealed class RunRow
    {
        public long Id { get; set; }
        public string StudentId { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string Status { get; set; } = "";
        public string? RequestJson { get; set; }
        public string? ResultPath { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>Status of a run without the owner check — for the worker's callers and tests, never for a web response.</summary>
    public string? StatusOf(long id) => db.Q(c => c.ExecuteScalar<string?>("SELECT status FROM test_runs WHERE id=@id", new { id }));

    /// <summary>Only the owner can read a run (authz).</summary>
    public RunRow? Run(long id, string sid) => db.Q(c => c.QuerySingleOrDefault<RunRow>("SELECT * FROM test_runs WHERE id=@id AND student_id=@sid", new { id, sid }));
    public List<RunRow> MyRuns(string sid) => db.Q(c => c.Query<RunRow>("SELECT * FROM test_runs WHERE student_id=@sid ORDER BY id DESC LIMIT 20", new { sid }).ToList());
    public string? ResultFile(RunRow r, string name) => r.ResultPath == null ? null : Path.Combine(r.ResultPath, name) is var f && File.Exists(f) ? f : null;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // runs left 'running' by a stopped server are queued again (Execute claims only 'queued' runs, REQ-0023)
        db.Q(c => c.Execute("UPDATE test_runs SET status='queued' WHERE status='running'"));
        foreach (var id in db.Q(c => c.Query<long>("SELECT id FROM test_runs WHERE status='queued' ORDER BY id").ToList())) _queue.Writer.TryWrite(id);
        await foreach (var id in _queue.Reader.ReadAllAsync(ct))
        {
            try { await RunIsolatedAsync(id, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "test run {Id}", id); }
        }
    }

    /// <summary>
    /// Runs a queued request OUT OF PROCESS (`Tensei.Server.dll test-run &lt;id&gt;`): untrusted student Lua can never take the
    /// server down. The child gets a GC heap hard limit, no path to the private repo, and is killed after the wall-clock limit.
    /// </summary>
    public async Task RunIsolatedAsync(long id, CancellationToken ct = default)
    {
        var dll = typeof(TenseiApp).Assembly.Location;
        var psi = new ProcessStartInfo(DotnetHost()) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(dll); psi.ArgumentList.Add("test-run"); psi.ArgumentList.Add(id.ToString());
        psi.WorkingDirectory = Path.GetDirectoryName(dll)!;
        psi.Environment["DOTNET_GCHeapHardLimit"] = "0x" + ((long)opt.TestRunHeapLimitMb * 1024 * 1024).ToString("X");
        psi.Environment["DOTNET_gcServer"] = "0";
        psi.Environment["Tensei__StateDir"] = opt.StatePath;
        psi.Environment["Tensei__ContentRepoUrl"] = opt.ContentRepoUrl;
        psi.Environment["Tensei__ContentMirror"] = opt.MirrorPath;
        psi.Environment["Tensei__PrivateRepoPath"] = Path.Combine(Path.GetTempPath(), "tensei-no-private-repo");   // defence in depth (40-server §9)
        psi.Environment["Tensei__DevMode"] = "false";
        psi.Environment["Tensei__SchedulerEnabled"] = "false";
        psi.Environment["Logging__LogLevel__Default"] = "Warning";
        using var p = Process.Start(psi)!;
        var outT = p.StandardOutput.ReadToEndAsync(ct);
        var errT = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(opt.TestRunTimeoutS));
        string? failure = null;
        try { await p.WaitForExitAsync(cts.Token); if (p.ExitCode != 0) failure = "メモリを使いすぎたか、実行に失敗しました"; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            failure = $"処理が長すぎます（{opt.TestRunTimeoutS}秒で止めました）";
        }
        if (failure != null)
        {
            log.LogWarning("test run {Id} child failed ({Code}): {Err}", id, p.HasExited ? p.ExitCode : -1, Trunc(await SafeAsync(errT)));
            db.Q(c => c.Execute("UPDATE test_runs SET status='error', error=@failure WHERE id=@id AND status IN ('queued','running')", new { failure, id }));
        }
    }

    static async Task<string> SafeAsync(Task<string> t) { try { return await t.WaitAsync(TimeSpan.FromSeconds(2)); } catch { return ""; } }
    static string Trunc(string s) => s.Length > 400 ? s[..400] : s;

    static string DotnetHost()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } h && File.Exists(h)) return h;
        var pp = Environment.ProcessPath;
        if (pp != null && Path.GetFileNameWithoutExtension(pp).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return pp;
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
        {
            var d = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(d)) return d;
        }
        return "dotnet";
    }

    /// <summary>Runs one queued request in this process — only ever called inside the isolated child (`test-run`).</summary>
    public void Execute(long id)
    {
        var row = db.Q(c => c.QuerySingleOrDefault<RunRow>("SELECT * FROM test_runs WHERE id=@id", new { id }));
        if (row == null) return;
        // atomic claim (REQ-0023): a run is executed once even when two runners pick up the same id — before, a second
        // runner set a finished run back to 'running' (seen as a flaky TestEnvTests.B in test_all)
        if (db.Q(c => c.Execute("UPDATE test_runs SET status='running' WHERE id=@id AND status='queued'", new { id })) == 0) return;
        var dir = Path.Combine(RunsDir, id.ToString());
        try
        {
            Directory.CreateDirectory(dir);
            var req = JsonNode.Parse(row.RequestJson!)!.AsObject();
            var env = LoadEnv() ?? throw new TestEnvException("テスト環境（content/test）がまだ用意されていません");
            var sid = row.StudentId;
            var src = ResolveSource(sid, req["source"]!.GetValue<string>(), req["ref"]?.GetValue<string>()) ?? throw new TestEnvException("そのソースは使えません");
            var me = LoadStudent(sid, src.Commit);
            if (req["kind"]?.GetValue<string>() == "tests")
            {
                var report = StudentTests.Run(Path.Combine(opt.StatePath, "export", "student-" + sid + "-" + src.Commit[..12], "content", "students", sid), env.ContentRoot,
                    new TestRunOptions { TotalTimeoutMs = 10000 });
                File.WriteAllText(Path.Combine(dir, "tests.json"), report.ToJson());
                File.WriteAllText(Path.Combine(dir, "tests.txt"), report.ToJapaneseText());
            }
            else RunWave(id, sid, req, env, me, src, dir);
            db.Q(c => c.Execute("UPDATE test_runs SET status='done', result_path=@dir WHERE id=@id", new { dir, id }));
        }
        catch (Exception e)
        {
            var msg = e is TestEnvException ? e.Message : "テストの実行に失敗しました（" + e.GetType().Name + "）";
            if (e is not TestEnvException) log.LogWarning(e, "test run {Id} failed", id);
            db.Q(c => c.Execute("UPDATE test_runs SET status='error', error=@msg, result_path=@dir WHERE id=@id", new { msg, dir, id }));
        }
    }

    void RunWave(long id, string sid, JsonObject req, Env env, StudentContent me, (string Commit, string Label) src, string dir)
    {
        var map = req["map"]!.GetValue<string>();
        if (!env.Value.Maps.TryGetValue(map, out var stageSpec)) throw new TestEnvException("そのマップはありません");
        var stage = BundleJson.Clone(new SimBundle { Stage = stageSpec }).Stage;
        var wave = req["wave"]?.GetValue<string>() ?? "";
        if (wave != "")
        {
            var wf = Path.Combine(env.ContentRoot, "test", "waves", wave + ".yaml");
            if (!File.Exists(wf)) throw new TestEnvException("そのテストウェーブはありません");
            var y = Yaml.ToJson(File.ReadAllText(wf));
            var groups = y is JsonArray a ? a : y?["groups"] as JsonArray ?? [];
            stage.Groups = CanonicalJson.Deserialize<List<SpawnGroup>>(groups.ToJsonString());
        }
        var st = students.Get(sid)!;
        var nick = StudentService.DisplayName(st, me.Unit.Name);
        // items: my own item (from the same source) and items I own in the shop (approved revisions)
        var itemSpecs = new List<ItemSpec>();
        var wanted = (req["items"] as JsonArray ?? []).Select(x => x!.GetValue<string>()).Distinct().Take(3).ToList();
        var owned = shop.Inventory(sid).Select(i => i.ItemId).ToHashSet();
        foreach (var itemId in wanted)
        {
            if (itemId == sid && me.Item != null) itemSpecs.Add(SpecFactory.ToItemSpec(me, nick, src.Label));
            else if (owned.Contains(itemId) && catalog.FindShopItem(itemId) is { } shopItem)
                itemSpecs.Add(CanonicalJson.Deserialize<ItemSpec>(BundleBuilder.ItemSpec(shopItem.Item, shopItem.AuthorName).ToJsonString()));
        }
        var units = new List<UnitSpec> { SpecFactory.ToUnitSpec(me, nick, src.Label, env.Value.CooldownTicks, itemSpecs.Select(i => i.Id).ToList()) };
        var placements = new List<Tensei.Core.Placement> { new() { Unit = sid, X = Lu(req["me"]!["x"]!), Y = Lu(req["me"]!["y"]!), Facing = req["me"]!["facing"]!.GetValue<int>() } };
        var allies = (req["allies"] as JsonArray ?? []).Select(x => x!.GetValue<string>()).ToList();
        var at = (req["allies_at"] as JsonArray ?? []).ToList();
        for (var i = 0; i < allies.Count; i++)
        {
            if (!env.Value.Allies.TryGetValue(allies[i], out var tmpl)) throw new TestEnvException("その味方はいません");
            var u = CanonicalJson.Deserialize<UnitSpec>(CanonicalJson.Serialize(tmpl, false));
            u.Id = $"zz_ally{i + 1}";   // sorts after student ids
            u.Skill.CooldownTicks = env.Value.CooldownTicks;
            units.Add(u);
            placements.Add(new Tensei.Core.Placement { Unit = u.Id, X = Lu(at[i]!["x"]!), Y = Lu(at[i]!["y"]!), Facing = 0 });
        }
        var bundle = new SimBundle
        {
            Mode = BundleModes.Test, WaveId = id, LibraryHash = engine.LibraryHash, CoreCommit = engine.CoreCommit, Rules = env.Value.Rules, Stage = stage,
            Units = units.OrderBy(u => u.Id, StringComparer.Ordinal).ToList(), Items = itemSpecs.OrderBy(i => i.Id, StringComparer.Ordinal).ToList(),
            Placements = placements.OrderBy(p => p.Unit, StringComparer.Ordinal).ToList(),
        };
        var output = engine.Run(BundleJson.Write(bundle), CancellationToken.None);
        File.WriteAllText(Path.Combine(dir, "result.json"), output.ResultJson);
        File.WriteAllBytes(Path.Combine(dir, "frames.json.gz"), output.FramesGz);
        File.WriteAllText(Path.Combine(dir, "map.json"), new JsonObject { ["rows"] = JsonNode.Parse(CanonicalJson.Serialize(stage.Map, false))!["rows"]!.DeepClone() }.ToJsonString());
    }

    static int Lu(JsonNode cells) => (int)Math.Round(cells.GetValue<double>() * 1000, MidpointRounding.AwayFromZero);
}
