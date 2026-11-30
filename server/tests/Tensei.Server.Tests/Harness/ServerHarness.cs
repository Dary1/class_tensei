using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Tensei.FakeCabinet;
using Tensei.FakeVision;
using Tensei.Server.Data;
using Tensei.Server.Engine;
using Tensei.Server.Game;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Tests;

/// <summary>
/// A whole server in-process (real HTTP pipeline via TestServer) with a fake clock, the fake vision service and
/// the stub/scripted engine. State lives in a temp dir; reopening with the same dir simulates a restart.
/// </summary>
public sealed class ServerHarness : WebApplicationFactory<Program>
{
    public string Root { get; }
    public FakeClock Clock { get; }
    public FakeVisionState Vision { get; } = new();
    public ConcurrentQueue<string> LogLines { get; } = new();
    public Dictionary<string, string> Codes { get; } = new();
    readonly WebApplication _visionApp;
    readonly bool _devMode;
    readonly bool _ownsRoot;
    readonly string _engine;

    /// <summary>Monday 2027-04-12 09:00 JST.</summary>
    public static readonly DateTimeOffset Monday9 = new(2027, 4, 12, 9, 0, 0, Jst.Offset);

    public ServerHarness(string? root = null, DateTimeOffset? start = null, bool devMode = true, FakeVisionState? vision = null, string engine = "stub")
    {
        _engine = engine;
        _ownsRoot = root == null;
        Root = root ?? Path.Combine(Path.GetTempPath(), "tensei-test-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Root);
        if (!File.Exists(Path.Combine(Root, "cabinet_token"))) TestWorld.CreateStateTree(Root);
        Clock = new FakeClock(start ?? Monday9);
        if (vision != null) Vision = vision;
        _devMode = devMode;
        var vb = WebApplication.CreateBuilder();
        vb.WebHost.UseTestServer();
        vb.Logging.ClearProviders();
        _visionApp = vb.Build();
        FakeVisionApp.Map(_visionApp, Vision);
        _visionApp.StartAsync().GetAwaiter().GetResult();
    }

    public TenseiOptions Options => new()
    {
        StateDir = Path.Combine(Root, "state"), PrivateRepoPath = Path.Combine(Root, "private"), ContentRepoUrl = Path.Combine(Root, "classrepo"),
        CabinetTokenFile = Path.Combine(Root, "cabinet_token"), SimTokenFile = Path.Combine(Root, "sim_token"),
        ForgejoWebhookSecretFile = Path.Combine(Root, "webhook_secret"), VisionUrl = "http://vision.test", DevMode = _devMode,
        SchedulerEnabled = false, Season = "s1",
        // REQ-0018: the prism CLI of this checkout with the placeholder renderer (no GPU), no systemd scope
        PrismTool = TestWorld.PrismToolPath(), PrismRenderer = "placeholder", PrismUseSystemdScope = false, PrismCacheDir = Path.Combine(Root, "prismcache"),
    };


    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(l => { l.ClearProviders(); l.AddProvider(new CaptureLoggerProvider(LogLines)); l.SetMinimumLevel(LogLevel.Debug); });
        builder.ConfigureTestServices(s =>
        {
            s.RemoveAll<TenseiOptions>();
            s.AddSingleton(Options);
            s.RemoveAll<IClock>();
            s.AddSingleton<IClock>(Clock);
            s.AddDataProtection().UseEphemeralDataProtectionProvider();
            s.RemoveAll<IWaveEngine>();
            if (_engine == "core") s.AddSingleton<IWaveEngine>(sp => sp.GetRequiredService<CoreWaveEngine>());
            else s.AddSingleton<IWaveEngine>(sp => sp.GetRequiredService<StubWaveEngine>());
            s.AddHttpClient(VisionClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _visionApp.GetTestServer().CreateHandler());
        });
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();
    public Db Db => Get<Db>();
    public DayRunner Runner => Get<DayRunner>();
    public StubWaveEngine Engine => Get<StubWaveEngine>();
    public string CabinetToken => File.ReadAllText(Path.Combine(Root, "cabinet_token")).Trim();
    public string SimToken => File.ReadAllText(Path.Combine(Root, "sim_token")).Trim();

    /// <summary>Creates n students of the provisional class (ids aoi, ami, …), markers 0..n-1, and remembers their codes.</summary>
    public List<string> SeedStudents(int n)
    {
        var svc = Get<StudentService>();
        var ids = new List<string>();
        for (var i = 0; i < n; i++)
        {
            var (id, nick, reading) = Cli.ProvisionalClass[i];
            if (svc.Get(id) == null) Codes[id] = svc.Create(new StudentInput(id, nick, reading, i, true, true, null, null, null), "test");
            ids.Add(id);
        }
        return ids;
    }

    public async Task StartGameAsync()
    {
        var msg = await Get<AdminActions>().StartGameAsync("test");
        if (!msg.StartsWith("ゲームを開始", StringComparison.Ordinal)) throw new InvalidOperationException(msg);
    }

    public HttpClient CabinetHttp()
    {
        var c = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CabinetToken);
        return c;
    }

    public async Task<FakeCabinetClient> ConnectCabinetAsync(FakeCabinetOptions? o = null)
    {
        var cab = new FakeCabinetClient(CabinetHttp(), o);
        var wsc = Server.CreateWebSocketClient();
        wsc.ConfigureRequest = r => r.Headers.Authorization = "Bearer " + CabinetToken;
        await cab.ConnectAsync(ct => wsc.ConnectAsync(new Uri(Server.BaseAddress, "/ws/cabinet"), ct));
        var hub = Get<Cabinet.CabinetHub>();
        for (var i = 0; i < 200 && !hub.Connected; i++) await Task.Delay(10);
        if (!hub.Connected) throw new TimeoutException("cabinet did not connect");
        return cab;
    }

    /// <summary>Advances the fake clock by `step` and runs the day machine, until `done` or `maxSteps`.</summary>
    public async Task<bool> RunUntilAsync(Func<bool> done, int maxSteps = 200, TimeSpan? step = null)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            await Runner.StepAsync();
            if (done()) return true;
            await Task.Delay(15);
            if (done()) return true;
            Clock.Advance(step ?? TimeSpan.FromSeconds(1));
        }
        return done();
    }

    public DayRow? Today() => Get<GameService>().Today();

    public HttpClient Anonymous() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>A logged-in student browser (cookie jar).</summary>
    public async Task<HttpClient> LoginAsync(string sid)
    {
        var c = Anonymous();
        var r = await PostFormAsync(c, "/login", new() { ["code"] = LoginCodes.Format(Codes[sid]) });
        if (r.StatusCode != HttpStatusCode.Redirect) throw new InvalidOperationException($"login failed for {sid}: {r.StatusCode}");
        return c;
    }

    public async Task<HttpClient> LoginTeacherAsync()
    {
        var t = Get<TeacherService>();
        if (!t.HasPassword) t.SetPassword("teacher-password-123", "先生");
        var c = Anonymous();
        var r = await PostFormAsync(c, "/admin/login", new() { ["password"] = "teacher-password-123" });
        if (r.StatusCode != HttpStatusCode.Redirect) throw new InvalidOperationException("teacher login failed");
        return c;
    }

    static readonly Regex TokenRe = new("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"");

    public static async Task<string> AntiforgeryTokenAsync(HttpClient c, string pageUrl)
    {
        var html = await c.GetStringAsync(pageUrl);
        var m = TokenRe.Match(html);
        if (!m.Success) throw new InvalidOperationException("no antiforgery token on " + pageUrl);
        return WebUtility.HtmlDecode(m.Groups[1].Value);
    }

    /// <summary>GETs the page for its antiforgery token, then POSTs the form (like a browser).</summary>
    public static async Task<HttpResponseMessage> PostFormAsync(HttpClient c, string url, Dictionary<string, string> fields, string? pageUrl = null)
    {
        var token = await AntiforgeryTokenAsync(c, pageUrl ?? url.Split('?')[0]);
        var all = new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = token };
        return await c.PostAsync(url, new FormUrlEncodedContent(all));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _visionApp.StopAsync().GetAwaiter().GetResult();
            if (_ownsRoot) TryDelete(Root);
        }
    }

    public static void TryDelete(string dir)
    {
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { /* temp */ }
    }
}

public sealed class CaptureLoggerProvider(ConcurrentQueue<string> sink) : ILoggerProvider
{
    public ILogger CreateLogger(string name) => new L(sink, name);
    public void Dispose() { }
    sealed class L(ConcurrentQueue<string> sink, string name) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel l) => true;
        public void Log<TState>(LogLevel l, EventId id, TState s, Exception? e, Func<TState, Exception?, string> f)
        {
            sink.Enqueue($"{l} {name}: {f(s, e)} {e}");
            while (sink.Count > 20000) sink.TryDequeue(out _);
        }
    }
}
