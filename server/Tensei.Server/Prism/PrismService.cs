using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Tensei.Server.Avatars;
using Tensei.Server.Data;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Prism;

/// <summary>Options of a print job (REQ-0018 D9).</summary>
public sealed record PrismOptions(double Margin = 5, double Gap = 3, bool Guide = true, string Paper = "auto", bool ShareCuts = true)
{
    public PrismOptions Clamp() => this with
    {
        Margin = Math.Clamp(Margin, 3, 20), Gap = Math.Clamp(Gap, 0, 15),
        Paper = Paper is "portrait" or "landscape" ? Paper : "auto",
    };

    public IEnumerable<string> Args() =>
    [
        "--margin", Margin.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--gap", Gap.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--guide", Guide ? "on" : "off", "--paper", Paper, .. (ShareCuts ? Array.Empty<string>() : ["--no-share-cuts"]),
    ];
}

/// <summary>One unit as the prism pipeline sees it.</summary>
/// <summary>One unit as the prism pipeline sees it. Kind: student | extra (REQ-0019 extra piece outside the roster).
/// Unavailable: Japanese reason when the unit's private VRM cannot be used (missing/unreadable) — listed, never printed.</summary>
public sealed record PrismUnit(string Id, string DisplayName, int MarkerId, string? Vrm, JsonObject? Pose, string AvatarLabel,
    string Kind = "student", string? Unavailable = null);

public sealed class PrismJob
{
    public string Id { get; init; } = "";
    public string Ids { get; init; } = "";
    public PrismOptions Options { get; init; } = new();
    public string Key { get; init; } = "";
    public string Dir { get; init; } = "";
    public string Status { get; set; } = "queued";       // queued | running | done | failed
    public string Kind { get; init; } = "pdf";            // pdf | faces (thumbnails, REQ-0019)
    public double Progress { get; set; }
    public string Message { get; set; } = "順番待ち";
    public JsonObject? Result { get; set; }
    public List<string> Errors { get; } = [];
    /// <summary>Plan warnings (units left out, REQ-0019 D4) plus the tool's own warnings.</summary>
    public List<string> Warnings { get; } = [];
    public IEnumerable<string> AllWarnings() => Warnings.Concat(((Result?["warnings"] as JsonArray) ?? []).Select(w => w!.ToString())).Distinct();
    public DateTimeOffset Created { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? Finished { get; set; }
    public bool FromCache { get; set; }
    public string PdfPath => Path.Combine(Dir, "prism.pdf");
    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["status"] = Status, ["progress"] = Math.Round(Progress, 3), ["message"] = Message, ["ids"] = Ids,
        ["errors"] = new JsonArray(Errors.Select(e => (JsonNode)e).ToArray()), ["from_cache"] = FromCache,
        ["pages"] = Result?["pages"]?.DeepClone(), ["sheets"] = Result?["sheets"]?.DeepClone(), ["per_sheet"] = Result?["per_sheet"]?.DeepClone(),
        ["pieces"] = Result?["pieces"]?.DeepClone(), ["warnings"] = new JsonArray(AllWarnings().Select(w => (JsonNode)w).ToArray()),
    };
}

/// <summary>
/// Teacher-only print jobs for the character prism nets (REQ-0018): builds the unit list (nickname per spec 1.4,
/// marker id, the imported VRM when the licence policy allows piece printing, the pose from the class repo), runs
/// `tools/prism/prism.sh` (plan synchronously, make as a background job), one job at a time, never on a request
/// thread; finished PDFs are reused for an identical request (same units, avatars, poses, options).
/// </summary>
public sealed class PrismService(TenseiOptions opt, StudentService students, AvatarStore avatars, ContentStore content,
    PrismUnitStore extras, ILogger<PrismService> log) : BackgroundService
{
    readonly Channel<PrismJob> _queue = Channel.CreateUnbounded<PrismJob>();
    readonly ConcurrentDictionary<string, PrismJob> _jobs = new();
    public string Root => Path.Combine(opt.StatePath, "prism");
    public string FacesDir => Path.Combine(Root, "faces");

    public PrismJob? Get(string id) => _jobs.TryGetValue(id, out var j) ? j : null;
    public IReadOnlyList<PrismJob> Recent() => _jobs.Values.Where(j => j.Kind == "pdf").OrderByDescending(j => j.Created).Take(10).ToList();

    public List<PrismUnit> Units()
    {
        var head = SafeHead();
        var list = new List<PrismUnit>();
        foreach (var s in students.All(activeOnly: true).OrderBy(s => s.MarkerId))
        {
            string? vrm = null, unavailable = null;
            string label = "代わりの人形";
            if (File.Exists(avatars.ReportPath(s.Id)))   // a VRM was imported for this student
            {
                if (s.AvatarConsent == 0) label = "VRM（同意なし：代わりの人形）";
                else if (!File.Exists(avatars.VrmPath(s.Id)))
                { vrm = avatars.VrmPath(s.Id); label = "VRM（非公開）"; unavailable = AvatarStore.Unusable(vrm); }
                else
                {
                    var v = (string?)avatars.Report(s.Id)?["uses"]?[AvatarPolicy.PiecePrint]?["verdict"];
                    if (v is "allowed" or "warn") { vrm = avatars.VrmPath(s.Id); label = "VRM（非公開）"; unavailable = AvatarStore.Unusable(vrm); }
                    else label = "VRM（印刷は不可：代わりの人形）";
                }
            }
            JsonObject? pose = null;
            if (head != null)
                try
                {
                    var y = content.Show(head, $"content/students/{s.Id}/student.yaml");
                    pose = (y == null ? null : Yaml.ToJson(y)?["avatar"]?["pose"]?.DeepClone()) as JsonObject;
                }
                catch (Exception e) { log.LogWarning("prism: pose of {Id} unreadable: {Msg}", s.Id, e.Message); }
            list.Add(new PrismUnit(s.Id, StudentService.DisplayName(s, s.Id), (int)s.MarkerId, vrm, pose, label, "student", unavailable));
        }
        // REQ-0019: extra pieces (spare/test) outside the roster, VRM in the state dir
        foreach (var x in extras.All())
        {
            string? vrm = null, unavailable = null;
            string label = "追加の駒・代わりの人形";
            if (File.Exists(avatars.ExtraReportPath(x.Id)))
            {
                var v = (string?)avatars.ExtraReport(x.Id)?["uses"]?[AvatarPolicy.PiecePrint]?["verdict"];
                if (v is "allowed" or "warn") { vrm = avatars.ExtraVrmPath(x.Id); label = "追加の駒・VRM（非公開）"; unavailable = AvatarStore.Unusable(vrm); }
                else label = "追加の駒・VRM（印刷は不可）";
            }
            list.Add(new PrismUnit(x.Id, x.DisplayName, (int)x.MarkerId, vrm, null, label, "extra", unavailable));
        }
        return list.OrderBy(u => u.MarkerId).ToList();
    }

    /// <summary>Thumbnail of a unit is current when it exists and is newer than the unit's VRM (REQ-0019 D5).</summary>
    public bool ThumbnailCurrent(PrismUnit u)
    {
        var f = Path.Combine(FacesDir, u.Id + ".png");
        if (!File.Exists(f)) return false;
        return u.Vrm == null || !File.Exists(u.Vrm) || File.GetLastWriteTimeUtc(f) >= File.GetLastWriteTimeUtc(u.Vrm);
    }

    /// <summary>Queues one background thumbnail job for the units without a current thumbnail (never two at once).</summary>
    public void EnsureThumbnails(List<PrismUnit> units)
    {
        if (_jobs.Values.Any(j => j.Kind == "faces" && j.Status is "queued" or "running")) return;
        var missing = units.Where(u => u.Unavailable == null && !ThumbnailCurrent(u)).ToList();
        if (missing.Count == 0) return;
        var recentFail = _jobs.Values.Any(j => j.Kind == "faces" && j.Status == "failed" && j.Finished > DateTimeOffset.UtcNow.AddMinutes(-10));
        if (recentFail) return;   // do not loop on a broken renderer
        var id = Guid.NewGuid().ToString("N")[..12];
        var dir = Path.Combine(Root, "jobs", id);
        Private(Root); Private(Path.Combine(Root, "jobs")); Private(dir);
        WriteUnits(dir, missing);
        var job = new PrismJob { Id = id, Ids = string.Join(",", missing.Select(u => u.Id)), Dir = dir, Kind = "faces" };
        _jobs[id] = job;
        _queue.Writer.TryWrite(job);
    }

    string? SafeHead() { try { return content.Available ? content.Head() : null; } catch (Exception) { return null; } }

    static string PoseText(JsonObject? p)
    {
        if (p == null) return "立つ（標準）";
        var preset = (string?)p["preset"] ?? "stand";
        var ja = preset switch { "wave" => "手をふる", "point" => "指さす", "cheer" => "ばんざい", _ => "立つ" };
        var ex = (string?)p["expression"];
        return ex is null or "neutral" ? ja : $"{ja}・{ex}";
    }

    public static string PoseLabel(PrismUnit u) => PoseText(u.Pose);

    string WriteUnits(string dir, List<PrismUnit> units)
    {
        var arr = new JsonArray();
        foreach (var u in units)
            arr.Add(new JsonObject
            {
                ["id"] = u.Id, ["display_name"] = u.DisplayName, ["marker_id"] = u.MarkerId, ["vrm"] = u.Vrm, ["pose"] = u.Pose?.DeepClone(),
                ["unavailable"] = u.Unavailable,
            });
        var f = Path.Combine(dir, "units.json");
        File.WriteAllText(f, new JsonObject { ["format"] = "tensei-prism-units/1", ["units"] = arr }.ToJsonString());
        return f;
    }

    static void Private(string dir)
    {
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch (IOException) { }
    }

    /// <summary>Selection + sheet count without rendering (a few hundred ms). Errors are Japanese.</summary>
    public async Task<JsonObject> PlanAsync(string ids, PrismOptions o, CancellationToken ct)
    {
        Private(Root);
        var tmp = Path.Combine(Root, "tmp-" + Guid.NewGuid().ToString("N")[..10]);
        Private(tmp);
        try
        {
            var units = WriteUnits(tmp, Units());
            var (res, _) = await RunToolAsync(["plan", "--units", units, "--ids", ids, .. o.Clamp().Args()], null, TimeSpan.FromSeconds(60), useScope: false, ct);
            return res ?? new JsonObject { ["ok"] = false, ["errors"] = new JsonArray("印刷の計画を作れませんでした（ツールの応答なし）。") };
        }
        finally { try { Directory.Delete(tmp, true); } catch (IOException) { } }
    }

    /// <summary>Validates and queues a job (or returns the finished job of an identical earlier request).</summary>
    public async Task<(PrismJob? job, List<string> errors)> StartAsync(string ids, PrismOptions o, CancellationToken ct)
    {
        o = o.Clamp();
        var plan = await PlanAsync(ids, o, ct);
        if (plan["ok"]?.GetValue<bool>() != true)
            return (null, (plan["errors"] as JsonArray)?.Select(e => e!.ToString()).ToList() ?? ["入力を確認してください。"]);
        var selected = (plan["selected"] as JsonArray)!.Select(n => (string)n!["id"]!).ToHashSet();
        var units = Units().Where(u => selected.Contains(u.Id) && u.Unavailable == null).ToList();
        var key = RequestKey(units, o);
        var done = _jobs.Values.Where(j => j.Key == key && j.Status == "done" && File.Exists(j.PdfPath)).OrderByDescending(j => j.Created).FirstOrDefault();
        var id = Guid.NewGuid().ToString("N")[..12];
        var dir = Path.Combine(Root, "jobs", id);
        Private(Path.Combine(Root, "jobs"));
        Private(dir);
        var job = new PrismJob { Id = id, Ids = ids, Options = o, Key = key, Dir = dir };
        foreach (var w in (plan["warnings"] as JsonArray) ?? []) job.Warnings.Add(w!.ToString());
        if (done != null)
        {
            File.Copy(done.PdfPath, job.PdfPath);
            job.Result = done.Result?.DeepClone() as JsonObject;
            job.Status = "done"; job.Progress = 1; job.Message = "前回と同じ内容のため、作成済みのPDFを使いました"; job.FromCache = true; job.Finished = DateTimeOffset.UtcNow;
            _jobs[id] = job;
            return (job, []);
        }
        WriteUnits(dir, units);
        _jobs[id] = job;
        await _queue.Writer.WriteAsync(job, ct);
        return (job, []);
    }

    string RequestKey(List<PrismUnit> units, PrismOptions o)
    {
        var sb = new StringBuilder();
        foreach (var u in units.OrderBy(u => u.MarkerId))
            sb.Append(u.Id).Append('|').Append(u.DisplayName).Append('|').Append(u.MarkerId).Append('|')
              .Append(u.Vrm == null ? "standin" : File.GetLastWriteTimeUtc(u.Vrm).Ticks + ":" + new FileInfo(u.Vrm).Length).Append('|')
              .Append(u.Pose?.ToJsonString() ?? "").Append('\n');
        sb.Append(string.Join(" ", o.Args())).Append('|').Append(opt.PrismRenderer);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..32];
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(stop))
        {
            job.Status = "running"; job.Message = "開始"; job.Progress = 0.01;
            try
            {
                var args = job.Kind == "faces"
                    ? new List<string> { "faces", "--units", Path.Combine(job.Dir, "units.json"), "--ids", "all", "--faces-dir", FacesDir,
                        "--renderer", opt.PrismRenderer, "--cache", Paths.Expand(opt.PrismCacheDir), "--progress" }
                    : new List<string> { "make", "--units", Path.Combine(job.Dir, "units.json"), "--ids", "all", "--out", job.PdfPath,
                        "--renderer", opt.PrismRenderer, "--cache", Paths.Expand(opt.PrismCacheDir), "--faces-dir", FacesDir, "--progress", "--verify" };
                if (!string.IsNullOrEmpty(opt.PrismPlayer)) { args.Add("--player"); args.Add(Paths.Expand(opt.PrismPlayer)); }
                if (job.Kind == "pdf") args.AddRange(job.Options.Args());
                Private(FacesDir);
                var (res, code) = await RunToolAsync(args, job, TimeSpan.FromSeconds(opt.PrismTimeoutS), useScope: opt.PrismUseSystemdScope, stop);
                job.Result = res;
                if (res?["ok"]?.GetValue<bool>() == true && (job.Kind == "faces" || File.Exists(job.PdfPath)))
                { job.Status = "done"; job.Progress = 1; job.Message = "完了"; }
                else
                {
                    job.Status = "failed"; job.Message = "失敗しました";
                    foreach (var e in (res?["errors"] as JsonArray) ?? []) job.Errors.Add(e!.ToString());
                    foreach (var e in (res?["check"]?["errors"] as JsonArray) ?? []) job.Errors.Add("検査：" + e);
                    if (job.Errors.Count == 0) job.Errors.Add($"ツールが失敗しました（終了コード {code}）。");
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                job.Status = "failed"; job.Message = "失敗しました"; job.Errors.Add(e.Message);
                log.LogError(e, "prism job {Id}", job.Id);
            }
            job.Finished = DateTimeOffset.UtcNow;
            PruneOldJobs();
        }
    }

    void PruneOldJobs()
    {
        foreach (var j in _jobs.Values.Where(j => j.Finished != null).OrderByDescending(j => j.Created).Skip(30).ToList())
        {
            _jobs.TryRemove(j.Id, out _);
            try { Directory.Delete(j.Dir, true); } catch (IOException) { }
        }
    }

    bool? _scopeOk;

    /// <summary>Runs the CLI; parses `PROGRESS f msg` lines into the job and returns the final `RESULT {json}`.
    /// With useScope the tool runs in its own transient systemd user scope (own memory/CPU limits, outside the
    /// server's 1 GB cgroup); when systemd-run is unavailable it runs as a child process.</summary>
    async Task<(JsonObject? result, int code)> RunToolAsync(IEnumerable<string> toolArgs, PrismJob? job, TimeSpan timeout, bool useScope, CancellationToken ct)
    {
        var tool = Paths.Expand(opt.PrismTool);
        var psi = new ProcessStartInfo { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (useScope && _scopeOk != false && File.Exists("/usr/bin/systemd-run"))
        {
            psi.FileName = "/usr/bin/systemd-run";
            foreach (var a in new[] { "--user", "--scope", "--quiet", "--collect", "-p", "MemoryMax=" + opt.PrismMemoryMax, "-p", "CPUQuota=" + opt.PrismCpuQuota,
                         "--unit", "class-tensei-prism-" + (job?.Id ?? Guid.NewGuid().ToString("N")[..8]), "--", tool })
                psi.ArgumentList.Add(a);
        }
        else psi.FileName = tool;
        foreach (var a in toolArgs) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("tools/prism/prism.sh を起動できません");
        JsonObject? result = null;
        var err = new StringBuilder();
        var stderrTask = Task.Run(async () => { string? l; while ((l = await p.StandardError.ReadLineAsync(ct)) != null) if (err.Length < 20000) err.AppendLine(l); }, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            string? line;
            while ((line = await p.StandardOutput.ReadLineAsync(cts.Token)) != null)
            {
                if (line.StartsWith("PROGRESS ") && job != null)
                {
                    var parts = line.Split(' ', 3);
                    if (double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) job.Progress = f;
                    if (parts.Length > 2) job.Message = parts[2];
                }
                else if (line.StartsWith("RESULT ")) result = JsonNode.Parse(line[7..]) as JsonObject;
            }
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException("印刷ジョブが時間内に終わりませんでした。");
        }
        await stderrTask;
        if (result == null && psi.FileName.EndsWith("systemd-run") && _scopeOk == null)
        {
            // systemd-run could not create the scope (no user bus): remember and run directly
            log.LogWarning("prism: systemd-run failed ({Err}); running the tool as a child process", err.ToString()[..Math.Min(300, err.Length)]);
            _scopeOk = false;
            return await RunToolAsync(toolArgs, job, timeout, false, ct);
        }
        if (result != null && psi.FileName.EndsWith("systemd-run")) _scopeOk = true;
        if (result == null) log.LogWarning("prism tool exit {Code}: {Err}", p.ExitCode, err.ToString()[..Math.Min(2000, err.Length)]);
        return (result, p.ExitCode);
    }
}
