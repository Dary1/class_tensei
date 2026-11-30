using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Tensei.Server.Avatars;
using Xunit;

namespace Tensei.Server.Tests;

/// <summary>Recorded/mock transport for the VRoid Hub client: answers by "METHOD path" with canned responses shaped
/// like the documented API v11 (https://developer.vroid.com/en/api/), and records every request.</summary>
public sealed class MockVroidHub : IVroidHubTransport
{
    public readonly List<(HttpRequestMessage Req, string Body)> Log = new();
    readonly Dictionary<string, Queue<Func<HttpResponseMessage>>> _routes = new();

    public MockVroidHub On(string key, Func<HttpResponseMessage> r)
    {
        if (!_routes.TryGetValue(key, out var q)) _routes[key] = q = new();
        q.Enqueue(r);
        return this;
    }

    public MockVroidHub Set(string key, Func<HttpResponseMessage> r) { _routes.Remove(key); return On(key, r); }

    public static HttpResponseMessage Json(HttpStatusCode s, string json) => new(s) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Log.Add((req, req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct)));
        var key = $"{req.Method} {req.RequestUri!.GetLeftPart(UriPartial.Path)}";
        if (_routes.TryGetValue(key, out var q) && q.Count > 0) return q.Count == 1 ? q.Peek()() : q.Dequeue()();
        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
    }
}

/// <summary>Suite `vroid-hub-client-mock` (REQ-0014 scope 7): OAuth (PKCE S256 + state), token refresh, model
/// availability, download licence → presigned URL without the bearer token, rate limit, size limit.</summary>
public class VroidHubTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("vroid").FullName;
    string TokenFile => Path.Combine(_dir, "token.json");
    static readonly VroidHubCredentials Creds = new("app-id-123", "app-secret", "http://127.0.0.1:8920/admin/vroid/callback");
    const string H = VroidHubClient.Base;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    static HttpResponseMessage Token(string at = "AT1", string rt = "RT1", int exp = 3600) =>
        MockVroidHub.Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = at, ["token_type"] = "bearer", ["expires_in"] = exp, ["refresh_token"] = rt }.ToJsonString());

    static HttpResponseMessage Model(bool available = true) => MockVroidHub.Json(HttpStatusCode.OK, new JsonObject
    {
        ["data"] = new JsonObject
        {
            ["character_model"] = new JsonObject
            {
                ["id"] = "1234567890", ["name"] = "ミナ", ["is_private"] = false, ["is_downloadable"] = false, ["is_other_users_available"] = available,
                ["latest_character_model_version"] = new JsonObject
                {
                    ["spec_version"] = "1.0",
                    ["vrm_meta"] = new JsonObject { ["avatarPermission"] = "onlyAuthor", ["commercialUsage"] = "personalNonProfit", ["creditNotation"] = "required" },
                },
            },
        },
        ["error"] = null,
    }.ToJsonString());

    async Task<VroidHubClient> LoggedIn(MockVroidHub m)
    {
        m.On($"POST {H}/oauth/token", () => Token());
        var c = new VroidHubClient(m, Creds, TokenFile);
        var p = VroidHubClient.NewPkce();
        await c.ExchangeCodeAsync("CODE", p, p.State);
        return c;
    }

    [Fact]
    public async Task Authorize_url_and_code_exchange_follow_the_documented_oauth_with_pkce()
    {
        var m = new MockVroidHub().On($"POST {H}/oauth/token", () => Token());
        var c = new VroidHubClient(m, Creds, TokenFile);
        var p = VroidHubClient.NewPkce();
        Assert.InRange(p.Verifier.Length, 43, 128);
        Assert.Matches("^[A-Za-z0-9._~-]+$", p.Verifier);
        var u = new Uri(c.AuthorizeUrl(p));
        Assert.Equal("/oauth/authorize", u.AbsolutePath);
        var q = System.Web.HttpUtility.ParseQueryString(u.Query);
        Assert.Equal("code", q["response_type"]); Assert.Equal("app-id-123", q["client_id"]); Assert.Equal(Creds.RedirectUri, q["redirect_uri"]);
        Assert.Equal("default", q["scope"]); Assert.Equal(p.State, q["state"]); Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal(p.Challenge, q["code_challenge"]);
        var expect = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(p.Verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expect, p.Challenge);
        // a forged state is refused before any request
        await Assert.ThrowsAsync<VroidHubException>(() => c.ExchangeCodeAsync("CODE", p, "forged"));
        Assert.Empty(m.Log);
        await c.ExchangeCodeAsync("CODE", p, p.State);
        var (req, body) = m.Log.Single();
        Assert.Equal("11", req.Headers.GetValues("X-Api-Version").Single());
        var f = System.Web.HttpUtility.ParseQueryString(body);
        Assert.Equal("authorization_code", f["grant_type"]); Assert.Equal("CODE", f["code"]); Assert.Equal(p.Verifier, f["code_verifier"]);
        Assert.Equal("app-secret", f["client_secret"]);
        Assert.True(File.Exists(TokenFile));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(TokenFile));
    }

    [Fact]
    public async Task Download_issues_a_licence_follows_the_presigned_url_without_the_token_and_revokes()
    {
        var vrm = AvatarTests.Vrm10();
        var m = new MockVroidHub()
            .On($"GET {H}/api/character_models/1234567890", () => Model())
            .On($"POST {H}/api/download_licenses", () => MockVroidHub.Json(HttpStatusCode.OK, """{"data":{"id":"LIC9","character_model_id":"1234567890","expires_at":"2027-04-20T00:00:00Z"}}"""))
            .On($"GET {H}/api/download_licenses/LIC9/download", () => { var r = new HttpResponseMessage(HttpStatusCode.Found); r.Headers.Location = new Uri("https://s3.example.invalid/model.vrm?X-Amz-Signature=abc"); return r; })
            .On("GET https://s3.example.invalid/model.vrm", () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(vrm) })
            .On($"DELETE {H}/api/download_licenses/LIC9", () => MockVroidHub.Json(HttpStatusCode.OK, """{"data":{}}"""));
        var c = await LoggedIn(m);
        var bytes = await c.DownloadAsync("1234567890");
        Assert.Equal(vrm, bytes);
        Assert.True(VrmInspector.Inspect(bytes).Ok);
        var calls = m.Log.Select(l => $"{l.Req.Method} {l.Req.RequestUri!.Host}{l.Req.RequestUri.AbsolutePath}").ToList();
        Assert.Equal(new[] { "POST hub.vroid.com/oauth/token", "GET hub.vroid.com/api/character_models/1234567890", "POST hub.vroid.com/api/download_licenses",
            "GET hub.vroid.com/api/download_licenses/LIC9/download", "GET s3.example.invalid/model.vrm", "DELETE hub.vroid.com/api/download_licenses/LIC9" }, calls);
        foreach (var (req, _) in m.Log.Where(l => l.Req.RequestUri!.Host == "hub.vroid.com" && l.Req.RequestUri.AbsolutePath.StartsWith("/api/")))
        {
            Assert.Equal("Bearer AT1", req.Headers.Authorization!.ToString());
            Assert.Equal("11", req.Headers.GetValues("X-Api-Version").Single());
        }
        var s3 = m.Log.Single(l => l.Req.RequestUri!.Host == "s3.example.invalid").Req;
        Assert.Null(s3.Headers.Authorization);                      // the token never leaves VRoid Hub
        Assert.Contains("character_model_id=1234567890", m.Log.Single(l => l.Req.RequestUri!.AbsolutePath == "/api/download_licenses").Body);
    }

    [Fact]
    public async Task Expired_token_is_refreshed_once_and_the_request_retried()
    {
        var m = new MockVroidHub();
        var c = await LoggedIn(m);
        m.Set($"POST {H}/oauth/token", () => Token("AT2", "RT2"));
        int n = 0;
        m.On($"GET {H}/api/character_models/1234567890", () => ++n == 1 ? MockVroidHub.Json(HttpStatusCode.Unauthorized, "{}") : Model());
        var info = await c.GetModelAsync("1234567890");
        Assert.Equal("ミナ", info.Name);
        Assert.True(info.OtherUsersAvailable);
        Assert.Equal("onlyAuthor", info.VrmMeta!["avatarPermission"]!.GetValue<string>());
        var refresh = m.Log.Where(l => l.Req.RequestUri!.AbsolutePath == "/oauth/token").Last().Body;
        Assert.Contains("grant_type=refresh_token", refresh);
        Assert.Contains("refresh_token=RT1", refresh);
        Assert.Equal("Bearer AT2", m.Log.Last().Req.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Errors_are_explained_in_japanese()
    {
        var m = new MockVroidHub();
        var c = new VroidHubClient(m, Creds, TokenFile);
        Assert.Contains("連携していません", (await Assert.ThrowsAsync<VroidHubException>(() => c.GetModelAsync("1"))).Message);
        c = await LoggedIn(m);
        Assert.Contains("形式", (await Assert.ThrowsAsync<VroidHubException>(() => c.GetModelAsync("../etc"))).Message);
        m.On($"GET {H}/api/character_models/404", () => MockVroidHub.Json(HttpStatusCode.NotFound, "{}"));
        Assert.Contains("モデルがありません", (await Assert.ThrowsAsync<VroidHubException>(() => c.GetModelAsync("404"))).Message);
        m.On($"GET {H}/api/character_models/429", () => MockVroidHub.Json((HttpStatusCode)429, "{}"));
        Assert.Contains("上限", (await Assert.ThrowsAsync<VroidHubException>(() => c.GetModelAsync("429"))).Message);
        m.On($"GET {H}/api/character_models/1234567890", () => Model(available: false));
        Assert.Contains("許可していません", (await Assert.ThrowsAsync<VroidHubException>(() => c.DownloadAsync("1234567890"))).Message);
    }

    [Fact]
    public async Task Oversized_download_is_refused()
    {
        var m = new MockVroidHub()
            .On($"GET {H}/api/character_models/1234567890", () => Model())
            .On($"POST {H}/api/download_licenses", () => MockVroidHub.Json(HttpStatusCode.OK, """{"data":{"id":"L1"}}"""))
            .On($"GET {H}/api/download_licenses/L1/download", () => { var r = new HttpResponseMessage(HttpStatusCode.Found); r.Headers.Location = new Uri("https://s3.example.invalid/big.vrm"); return r; })
            .On("GET https://s3.example.invalid/big.vrm", () => { var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }; r.Content.Headers.ContentLength = VrmInspector.MaxBytes + 1; return r; })
            .On($"DELETE {H}/api/download_licenses/L1", () => MockVroidHub.Json(HttpStatusCode.OK, "{}"));
        var c = await LoggedIn(m);
        Assert.Contains("大きすぎ", (await Assert.ThrowsAsync<VroidHubException>(() => c.DownloadAsync("1234567890"))).Message);
        Assert.Contains(m.Log, l => l.Req.Method == HttpMethod.Delete);   // the licence is revoked even on failure
    }

    [Fact]
    public void Credentials_file_accepts_the_vroid_hub_download_format()
    {
        var f = Path.Combine(_dir, "app.json");
        File.WriteAllText(f, """{"application_id":"abc","secret":"s3cr3t","redirect_uri":"https://tensei.example/admin/vroid/callback"}""");
        var c = VroidHubCredentials.Load(f)!;
        Assert.Equal("abc", c.ClientId); Assert.Equal("default", c.Scope);
        File.WriteAllText(f, """{"application_id":"abc"}""");
        Assert.Null(VroidHubCredentials.Load(f));
        Assert.Null(VroidHubCredentials.Load(Path.Combine(_dir, "missing.json")));
    }
}
