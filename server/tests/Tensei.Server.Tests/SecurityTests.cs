using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Tensei.Server.Infra;
using Tensei.Server.Services;
using Xunit;

namespace Tensei.Server.Tests;

/// <summary>Security pass (REQ-0006/0007): personal data, brute force, cookies, CSRF, authz on every endpoint, hidden data, logs.</summary>
[Trait("Category", "Security")]
public class SecurityTests
{
    static readonly string[] StudentPages = ["/", "/unit", "/shop", "/equip", "/records", "/logs", "/waves", "/preview", "/vote", "/test"];
    static readonly string[] AdminPages = ["/admin", "/admin/students", "/admin/content", "/admin/game", "/admin/schedule", "/admin/announcements", "/admin/vision", "/admin/audit", "/admin/sessions", "/admin/ending"];

    [Fact]
    public void Students_table_holds_only_nickname_level_data()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var cols = h.Db.Q(c => c.Query<string>("SELECT name FROM pragma_table_info('students')").ToList());
        Assert.Equal(new[] { "id", "nickname", "nickname_reading", "marker_id", "login_code_hash", "login_code_index", "name_public", "avatar_consent",
            "seat_label", "seat_x", "seat_y", "active", "created_at", "auth_epoch" }.Order(), cols.Order());
        // no other table stores names, ips, emails or attendance
        var all = h.Db.Q(c => c.Query<string>("SELECT sql FROM sqlite_master WHERE type='table'").ToList());
        foreach (var bad in new[] { "email", "real_name", "ip", "attendance", "birthday", "phone", "address" })
            Assert.DoesNotContain(all, s => System.Text.RegularExpressions.Regex.IsMatch(s, $@"\b{bad}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task Login_codes_are_hashed_and_never_logged()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(3);
        var c = await h.LoginAsync(ids[0]);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/")).StatusCode);
        byte[] dbBytes;
        using (var fs = new FileStream(h.Db.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { using var ms = new MemoryStream(); fs.CopyTo(ms); dbBytes = ms.ToArray(); }
        foreach (var code in h.Codes.Values)
        {
            Assert.DoesNotContain(h.LogLines, l => l.Contains(code) || l.Contains(LoginCodes.Format(code)));
            Assert.DoesNotContain(code, Encoding.UTF8.GetString(dbBytes));
        }
        Assert.DoesNotContain(h.LogLines, l => l.Contains(h.CabinetToken));
    }

    [Fact]
    public async Task Login_is_rate_limited_per_ip()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        h.SeedStudents(1);
        var c = h.Anonymous();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++)
            statuses.Add((await ServerHarness.PostFormAsync(c, "/login", new() { ["code"] = "AAAA-AAAA" })).StatusCode);
        Assert.Equal(10, statuses.Count(s => s == HttpStatusCode.OK));          // wrong code → page again
        Assert.Equal(2, statuses.Count(s => s == (HttpStatusCode)429));
        // even the right code is refused while throttled
        var ok = await ServerHarness.PostFormAsync(c, "/login", new() { ["code"] = h.Codes["aoi"] });
        Assert.Equal((HttpStatusCode)429, ok.StatusCode);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Redirect, (await ServerHarness.PostFormAsync(c, "/login", new() { ["code"] = h.Codes["aoi"] })).StatusCode);
        // Cloudflare client IP is used only when the peer is loopback: a forged header from another IP does not reset the bucket
    }

    [Fact]
    public async Task Teacher_login_is_rate_limited_and_failures_are_audited_without_ip()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        h.Get<TeacherService>().SetPassword("teacher-password-123");
        var c = h.Anonymous();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 7; i++) codes.Add((await ServerHarness.PostFormAsync(c, "/admin/login", new() { ["password"] = "wrong-password!!" })).StatusCode);
        Assert.Contains((HttpStatusCode)429, codes);
        var audit = h.Get<AuditService>().Recent();
        Assert.Contains(audit, a => a.Action == "teacher.login_failed");
        Assert.All(audit.Where(a => a.Action == "teacher.login_failed"), a => Assert.Null(a.DetailJson));
    }

    [Fact]
    public async Task Session_cookie_flags_and_code_reset_and_deactivation_invalidate_sessions()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(2);
        var c = h.Anonymous();
        var r = await ServerHarness.PostFormAsync(c, "/login", new() { ["code"] = h.Codes[ids[0]] });
        var setCookie = string.Join("\n", r.Headers.GetValues("Set-Cookie"));
        Assert.Contains("tensei_auth=", setCookie);
        Assert.Contains("httponly", setCookie.ToLowerInvariant());
        Assert.Contains("samesite=lax", setCookie.ToLowerInvariant());
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/records")).StatusCode);
        h.Get<StudentService>().RegenerateCode(ids[0], "test");
        var after = await c.GetAsync("/records");
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.Equal("/login", after.Headers.Location!.OriginalString);
        var c2 = await h.LoginAsync(ids[1]);
        h.Get<StudentService>().SetActive(ids[1], false, "test");
        Assert.Equal(HttpStatusCode.Redirect, (await c2.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task Csrf_tokens_are_required_on_every_form_and_json_post()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(2);
        TestWorld.ApproveContent(h.Db, ids[1]);
        var c = await h.LoginAsync(ids[0]);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/shop?handler=Buy&itemId=" + ids[1], new FormUrlEncodedContent([]))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/equip?handler=Set", new FormUrlEncodedContent(new Dictionary<string, string> { ["slot"] = "1" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/api/preview", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/logout", null)).StatusCode);
        Assert.Equal(100, h.Get<ShopService>().Balance(ids[0]));
        var t = await h.LoginTeacherAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await t.PostAsync("/admin/students?handler=RegenAll", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await t.PostAsync("/api/admin/game/pause", null)).StatusCode);
    }

    [Fact]
    public async Task Anonymous_and_students_cannot_reach_teacher_or_cabinet_endpoints()
    {
        using var h = new ServerHarness(devMode: false);
        _ = h.Server;
        var ids = h.SeedStudents(2);
        var anon = h.Anonymous();
        foreach (var p in StudentPages)
        {
            var r = await anon.GetAsync(p);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            Assert.Equal("/login", r.Headers.Location!.OriginalString);
        }
        var s = await h.LoginAsync(ids[0]);
        foreach (var p in AdminPages.Append("/admin/students/codes?batch=x"))
        {
            var r = await s.GetAsync(p);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            Assert.StartsWith("/admin/login", r.Headers.Location!.OriginalString);
        }
        string[] api = ["/api/admin/state", "/api/cabinet/roster", "/api/cabinet/waves/1/bundle", "/api/cabinet/waves/1/frames", "/api/cabinet/waves/1/checkpoints", "/api/cabinet/ending"];
        foreach (var p in api)
        {
            Assert.True((await anon.GetAsync(p)).StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound, p);
            Assert.True((await s.GetAsync(p)).StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound, p);
        }
        var tokenS = await ServerHarness.AntiforgeryTokenAsync(s, "/");
        foreach (var p in new[] { "/api/admin/game/start", "/api/admin/game/wave", "/api/admin/ingest", "/api/admin/clock", "/api/admin/step" })
        {
            var req = new HttpRequestMessage(HttpMethod.Post, p);
            req.Headers.Add("RequestVerificationToken", tokenS);
            Assert.Equal(HttpStatusCode.Unauthorized, (await s.SendAsync(req)).StatusCode);
        }
        // the sim token is refused outside dev mode
        var sim = h.Anonymous();
        sim.DefaultRequestHeaders.Authorization = new("Bearer", h.SimToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await sim.GetAsync("/api/admin/state")).StatusCode);
        // a student cookie is no cabinet token for the WebSocket either
        var wsc = h.Server.CreateWebSocketClient();
        await Assert.ThrowsAnyAsync<Exception>(() => wsc.ConnectAsync(new Uri(h.Server.BaseAddress, "/ws/cabinet"), default));
        // the teacher cannot use student pages as a student
        var t = await h.LoginTeacherAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await t.GetAsync("/records")).StatusCode);
    }

    [Fact]
    public async Task A_student_sees_only_own_records_and_logs()
    {
        var (h, cab, ids) = await DayLoopHelpers.PlayedDayAsync();
        await using var _c = cab; using var _h = h;
        var a = await h.LoginAsync(ids[0]);
        var records = await a.GetStringAsync("/records");
        var waveId = h.Today()!.WaveId!.Value;
        var mine = h.Db.Q(c => c.QuerySingle<Data.UnitStatRow>("SELECT * FROM wave_unit_stats WHERE wave_id=@waveId AND student_id=@sid", new { waveId, sid = ids[0] }));
        var other = h.Db.Q(c => c.QuerySingle<Data.UnitStatRow>("SELECT * FROM wave_unit_stats WHERE wave_id=@waveId AND student_id=@sid", new { waveId, sid = ids[1] }));
        Assert.Contains($">{mine.Damage}<", records);
        if (other.Damage != mine.Damage) Assert.DoesNotContain($">{other.Damage}<", records);
        // the ledger of B is not on A's page (B bought something A did not)
        var shop = h.Get<ShopService>();
        h.Clock.Advance(TimeSpan.FromHours(2));
        shop.Buy(ids[1], ids[2]);
        records = await a.GetStringAsync("/records");
        Assert.DoesNotContain(ids[2] + "の靴", records);
        // no student page takes a student id parameter that could be swapped
        foreach (var p in new[] { "/records?sid=" + ids[1], "/records?id=" + ids[1], "/logs?student=" + ids[1], "/unit?id=" + ids[1] })
            Assert.DoesNotContain(ids[2] + "の靴", await a.GetStringAsync(p));
        Assert.Contains(h.Get<StudentService>().Get(ids[0])!.Nickname, await a.GetStringAsync("/unit?id=" + ids[1]));
    }

    [Fact]
    public async Task Hidden_cooldown_seconds_and_production_stages_never_reach_students()
    {
        var (h, cab, ids) = await DayLoopHelpers.PlayedDayAsync();
        await using var _c = cab; using var _h = h;
        var a = await h.LoginAsync(ids[0]);
        var hidden = TestWorld.HiddenCooldown.Select(d => d.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var ticks = TestWorld.HiddenCooldown.Select(d => ((int)Math.Round(d * 20)).ToString()).ToList();
        var waveId = h.Today()!.WaveId!.Value;
        var pages = new[] { "/", "/unit", "/shop", "/equip", "/records", "/logs", "/waves", $"/waves/{waveId}", $"/items/{ids[1]}", "/preview", "/vote", "/test", "/api/vote/state" };
        foreach (var p in pages)
        {
            var html = await a.GetStringAsync(p);
            foreach (var s in hidden) Assert.DoesNotContain(s, html);
            Assert.DoesNotContain("cooldown_ticks", html);
            Assert.DoesNotContain("groups", html);
            Assert.DoesNotMatch(@"クールダウン(?!はテストでは全段階6秒)[^<]{0,20}\d+(\.\d+)?秒", html);   // the flat public test cooldown is the only allowed mention
        }
        // the production bundle exists only behind the cabinet token
        Assert.Equal(HttpStatusCode.Unauthorized, (await a.GetAsync($"/api/cabinet/waves/{waveId}/bundle")).StatusCode);
        var bundle = await h.CabinetHttp().GetStringAsync($"/api/cabinet/waves/{waveId}/bundle");
        Assert.Contains("cooldown_ticks", bundle);
        Assert.Contains(ticks[3], bundle);                                        // level 4 → 9.65 s → 193 ticks is in the bundle
        // static files cannot leak state
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync("/tensei.db")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync("/waves/1/bundle.json")).StatusCode);
    }

    [Fact]
    public async Task Webhook_requires_a_valid_hmac_signature()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var c = h.Anonymous();
        var body = """{"ref":"refs/heads/feature"}""";
        var bad = new StringContent(body, Encoding.UTF8, "application/json");
        bad.Headers.Add("X-Forgejo-Signature", "00");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsync("/api/hooks/forgejo", bad)).StatusCode);
        var sig = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("webhook-secret-0123456789"), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        var good = new StringContent(body, Encoding.UTF8, "application/json");
        good.Headers.Add("X-Forgejo-Signature", sig);
        var r = await c.PostAsync("/api/hooks/forgejo", good);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("ignored", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Security_headers_are_set()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var r = await h.Anonymous().GetAsync("/login");
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("default-src 'self'", r.Headers.GetValues("Content-Security-Policy").Single());
        var html = await r.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script>", html);                                  // CSP: no inline scripts
        Assert.DoesNotContain(" style=\"", html);
    }
}

public static class DayLoopHelpers
{
    /// <summary>A server with 6 students, approved content, and one published winning wave on Monday.</summary>
    public static async Task<(ServerHarness, Tensei.FakeCabinet.FakeCabinetClient, List<string>)> PlayedDayAsync(int n = 6)
    {
        var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(n);
        foreach (var id in ids) TestWorld.ApproveContent(h.Db, id);
        await h.StartGameAsync();
        var cab = await h.ConnectCabinetAsync();
        h.Clock.Set(new DateTimeOffset(2027, 4, 12, 12, 0, 0, Jst.Offset));
        if (!await h.RunUntilAsync(() => h.Today()?.Status == "published", 120)) throw new InvalidOperationException("day did not publish");
        return (h, cab, ids);
    }
}
