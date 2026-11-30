using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Tensei.FakeCabinet;
using Tensei.FakeVision;
using Tensei.Server.Infra;
using Tensei.Server.Services;
using Tensei.Server.Tests;
using Xunit;

namespace Tensei.Server.E2E;

/// <summary>
/// A real Kestrel server on a free port (dev mode: fake clock via /api/admin/clock, sim token), the fake vision service on
/// another port, the fake cabinet over a real WebSocket, and one headless Chromium (phone viewport 390×844).
/// </summary>
public sealed class E2EServer : IAsyncLifetime
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "tensei-e2e-" + Guid.NewGuid().ToString("N")[..8]);
    public string BaseUrl { get; private set; } = "";
    public FakeVisionState Vision { get; } = new();
    public Dictionary<string, string> Codes { get; } = new();
    public WebApplication App { get; private set; } = null!;
    WebApplication _vision = null!;
    public IPlaywright Pw { get; private set; } = null!;
    public IBrowser Browser { get; private set; } = null!;
    public FakeCabinetClient Cabinet { get; private set; } = null!;
    public HttpClient Sim { get; private set; } = null!;
    public static string? ShotsDir => Environment.GetEnvironmentVariable("TENSEI_E2E_SHOTS");

    static string WebRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var w = Path.Combine(d.FullName, "server", "Tensei.Server", "wwwroot");
            if (Directory.Exists(w)) return w;
        }
        throw new DirectoryNotFoundException("server/Tensei.Server/wwwroot");
    }

    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Root);
        TestWorld.CreateStateTree(Root);
        var vport = FreePort();
        var vb = WebApplication.CreateBuilder([$"--Kestrel:Endpoints:Http:Url=http://127.0.0.1:{vport}"]);
        vb.Logging.ClearProviders();
        _vision = vb.Build();
        FakeVisionApp.Map(_vision, Vision);
        await _vision.StartAsync();

        var port = FreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        App = TenseiApp.Build([
            $"--Kestrel:Endpoints:Http:Url={BaseUrl}", $"--Tensei:StateDir={Root}/state", $"--Tensei:PrivateRepoPath={Root}/private",
            $"--Tensei:ContentRepoUrl={Root}/classrepo", $"--Tensei:CabinetTokenFile={Root}/cabinet_token", $"--Tensei:SimTokenFile={Root}/sim_token",
            $"--Tensei:VisionUrl=http://127.0.0.1:{vport}", "--Tensei:DevMode=true", "--Tensei:SchedulerEnabled=false", "--Tensei:Engine=core",
            "--Logging:LogLevel:Default=Warning", "--Tensei:LoginPerIpPerMinute=300", "--Tensei:LoginGlobalPerMinute=600", $"--webroot={WebRoot()}",
            $"--Tensei:PrismTool={TestWorld.PrismToolPath()}", "--Tensei:PrismRenderer=placeholder", "--Tensei:PrismUseSystemdScope=false",
            $"--Tensei:PrismCacheDir={Root}/prismcache",
        ]);
        await App.StartAsync();

        Sim = new HttpClient { BaseAddress = new Uri(BaseUrl) };
        Sim.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(Path.Combine(Root, "sim_token")).Trim());
        await SetClockAsync(new DateTimeOffset(2027, 4, 12, 9, 0, 0, Jst.Offset));

        var students = App.Services.GetRequiredService<StudentService>();
        for (var i = 0; i < 25; i++)
        {
            var (id, nick, reading) = Cli.ProvisionalClass[i];
            Codes[id] = LoginCodes.Format(students.Create(new StudentInput(id, nick, reading, i, true, true, $"{(char)('A' + i / 5)}-{i % 5 + 1}", null, null), "e2e"));
        }
        foreach (var id in Codes.Keys.Take(8)) TestWorld.ApproveContent(App.Services.GetRequiredService<Data.Db>(), id, cooldownLevel: 3 + id.Length % 5, priceLevel: 1 + id.Length % 3);
        App.Services.GetRequiredService<TeacherService>().SetPassword("teacher-password-e2e", "先生");

        var token = File.ReadAllText(Path.Combine(Root, "cabinet_token")).Trim();
        var rest = new HttpClient { BaseAddress = new Uri(BaseUrl) };
        rest.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Cabinet = new FakeCabinetClient(rest);
        await Cabinet.ConnectAsync(ct => FakeCabinetClient.ConnectClientWebSocket(new Uri(BaseUrl.Replace("http", "ws") + "/ws/cabinet"), token, ct));

        var pwPath = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        if (Microsoft.Playwright.Program.Main(["install", "chromium"]) != 0) throw new InvalidOperationException("playwright install failed (" + pwPath + ")");
        Pw = await Playwright.CreateAsync();
        Browser = await Pw.Chromium.LaunchAsync(new() { Headless = true });
    }

    public async Task SetClockAsync(DateTimeOffset t) =>
        (await Sim.PostAsJsonAsync("/api/admin/clock", new { set = t.ToString("o") })).EnsureSuccessStatusCode();

    public async Task<JsonObject> AdminAsync(string path)
    {
        var r = await Sim.PostAsync("/api/admin/" + path, null);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    public async Task<JsonObject> StateAsync() => (await Sim.GetFromJsonAsync<JsonObject>("/api/admin/state"))!;

    /// <summary>A fresh phone browser context (own cookies) — one "student phone".</summary>
    public async Task<IPage> PhoneAsync()
    {
        var ctx = await Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = 390, Height = 844 }, DeviceScaleFactor = 2, IsMobile = true, HasTouch = true, Locale = "ja-JP",
            TimezoneId = "Asia/Tokyo", BaseURL = BaseUrl,
        });
        return await ctx.NewPageAsync();
    }

    public async Task<IPage> LoginAsync(string id)
    {
        var p = await PhoneAsync();
        await p.GotoAsync("/login");
        await p.FillAsync("#code", Codes[id]);
        await p.ClickAsync("button[type=submit]");
        for (var i = 0; i < 100 && p.Url != BaseUrl + "/"; i++) await Task.Delay(100);
        if (p.Url != BaseUrl + "/") { await ShotAsync(p, "login-failed-" + id); throw new InvalidOperationException($"login {id} stayed at {p.Url}"); }
        await p.Locator("nav.tabs").WaitForAsync();
        return p;
    }

    public async Task<IPage> TeacherAsync(int width = 390)
    {
        var ctx = await Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = 844 }, DeviceScaleFactor = 2, Locale = "ja-JP", BaseURL = BaseUrl });
        var p = await ctx.NewPageAsync();
        await p.GotoAsync("/admin/login");
        await p.FillAsync("#password", "teacher-password-e2e");
        await p.ClickAsync("form button");
        await UntilUrlAsync(p, u => u == BaseUrl + "/admin");
        return p;
    }

    /// <summary>Polls the page URL (Playwright's WaitForURL can miss a navigation that completed before it subscribed).</summary>
    public static async Task UntilUrlAsync(IPage p, Func<string, bool> ok)
    {
        for (var i = 0; i < 150 && !ok(p.Url); i++) await Task.Delay(100);
        if (!ok(p.Url)) throw new TimeoutException("url stayed at " + p.Url);
        await p.Locator("main").WaitForAsync();
    }

    public static async Task ShotAsync(IPage p, string name)
    {
        if (ShotsDir == null) return;
        Directory.CreateDirectory(ShotsDir);
        await p.ScreenshotAsync(new() { Path = Path.Combine(ShotsDir, name + ".png"), FullPage = true });
    }

    public async Task DisposeAsync()
    {
        try { await Browser.DisposeAsync(); Pw.Dispose(); } catch { }
        try { await Cabinet.DisposeAsync(); } catch { }
        try { await App.StopAsync(); await App.DisposeAsync(); } catch { }
        try { await _vision.StopAsync(); } catch { }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, true); } catch { }
    }
}

[CollectionDefinition("e2e")]
public sealed class E2ECollection : ICollectionFixture<E2EServer>;
