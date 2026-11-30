using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tensei.Server.Avatars;

/// <summary>Transport seam of the VRoid Hub client: the real one is HTTP; tests use a recorded/mock transport.</summary>
public interface IVroidHubTransport
{
    Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct);
}

public sealed class HttpVroidHubTransport(HttpClient http) : IVroidHubTransport
{
    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) => http.SendAsync(req, ct);
    /// <summary>The download license answers 302 to a presigned S3 URL: redirects are followed by the client itself, so
    /// that the bearer token is never sent to S3.</summary>
    public static HttpClient CreateHttpClient() => new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(3) };
}

/// <summary>
/// Teacher-registered VRoid Hub OAuth application (REQ-0014 scope 7). File `~/secrets/class_tensei/vroid_hub_app.json`
/// = the "Create Credential file" JSON of https://hub.vroid.com/oauth/applications (application id + secret) plus the
/// redirect URI registered there. Accepts both the downloaded field names and our own.
/// </summary>
public sealed record VroidHubCredentials(string ClientId, string ClientSecret, string RedirectUri, string Scope = "default")
{
    public static VroidHubCredentials? Load(string path)
    {
        if (!File.Exists(path)) return null;
        var j = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
        if (j == null) return null;
        string? F(params string[] keys) => keys.Select(k => j[k]?.GetValue<string>()).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        var id = F("client_id", "application_id", "uid", "id");
        var secret = F("client_secret", "secret");
        var redirect = F("redirect_uri") ?? (j["redirect_uris"] is JsonArray a && a.Count > 0 ? a[0]!.GetValue<string>() : null);
        if (id == null || secret == null || redirect == null) return null;
        return new VroidHubCredentials(id, secret, redirect, F("scope") ?? "default");
    }
}

public sealed class VroidHubException(string messageJa, HttpStatusCode? status = null) : Exception(messageJa)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>
/// VRoid Hub API client (API version 11; https://developer.vroid.com/en/api/): OAuth 2.0 authorization code with
/// PKCE (S256) and state, token refresh, character model detail (licence / availability to other users), download
/// licence → 302 presigned URL → VRM bytes. Japanese errors for the teacher. Switched on when the credentials file
/// exists; nothing here creates accounts or applications.
/// </summary>
public sealed class VroidHubClient(IVroidHubTransport transport, VroidHubCredentials creds, string tokenFile)
{
    public const string Base = "https://hub.vroid.com";
    public const string ApiVersion = "11";
    public const long MaxDownloadBytes = VrmInspector.MaxBytes;

    // ---------------------------------------------------------------- OAuth

    public sealed record Pkce(string Verifier, string Challenge, string State);

    public static Pkce NewPkce()
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var verifier = B64(RandomNumberGenerator.GetBytes(48));                 // 64 chars, RFC 7636 alphabet
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return new Pkce(verifier, challenge, B64(RandomNumberGenerator.GetBytes(24)));
    }

    public string AuthorizeUrl(Pkce p) =>
        $"{Base}/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(creds.ClientId)}&redirect_uri={Uri.EscapeDataString(creds.RedirectUri)}" +
        $"&scope={Uri.EscapeDataString(creds.Scope)}&state={Uri.EscapeDataString(p.State)}&code_challenge={p.Challenge}&code_challenge_method=S256";

    public sealed record Token(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt);

    public async Task<Token> ExchangeCodeAsync(string code, Pkce p, string returnedState, CancellationToken ct = default)
    {
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(returnedState ?? ""), Encoding.ASCII.GetBytes(p.State)))
            throw new VroidHubException("VRoid Hub からの応答の state が一致しません（別の画面からの応答の可能性）。もう一度連携し直してください。");
        return await TokenRequestAsync(new()
        {
            ["client_id"] = creds.ClientId, ["client_secret"] = creds.ClientSecret, ["redirect_uri"] = creds.RedirectUri,
            ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = p.Verifier,
        }, ct);
    }

    async Task<Token> RefreshAsync(string refresh, CancellationToken ct) => await TokenRequestAsync(new()
    {
        ["client_id"] = creds.ClientId, ["client_secret"] = creds.ClientSecret, ["redirect_uri"] = creds.RedirectUri,
        ["grant_type"] = "refresh_token", ["refresh_token"] = refresh,
    }, ct);

    async Task<Token> TokenRequestAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, Base + "/oauth/token") { Content = new FormUrlEncodedContent(form) };
        req.Headers.Add("X-Api-Version", ApiVersion);
        using var res = await transport.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new VroidHubException($"VRoid Hub の認可に失敗しました（{(int)res.StatusCode}）。アプリの設定（リダイレクトURI・シークレット）を確認し、連携し直してください。", res.StatusCode);
        var j = JsonNode.Parse(body)!;
        var t = new Token(j["access_token"]!.GetValue<string>(), j["refresh_token"]?.GetValue<string>() ?? "",
            DateTimeOffset.UtcNow.AddSeconds(j["expires_in"]?.GetValue<double>() ?? 3600));
        SaveToken(t);
        return t;
    }

    void SaveToken(Token t)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(tokenFile))!);
        var tmp = tokenFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new { access_token = t.AccessToken, refresh_token = t.RefreshToken, expires_at = t.ExpiresAt.ToString("o") }));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, tokenFile, true);
    }

    Token? LoadToken()
    {
        if (!File.Exists(tokenFile)) return null;
        var j = JsonNode.Parse(File.ReadAllText(tokenFile))!;
        return new Token(j["access_token"]!.GetValue<string>(), j["refresh_token"]?.GetValue<string>() ?? "", DateTimeOffset.Parse(j["expires_at"]!.GetValue<string>()));
    }

    async Task<Token> ValidTokenAsync(CancellationToken ct)
    {
        var t = LoadToken() ?? throw new VroidHubException("VRoid Hub と連携していません。管理画面の「VRoid Hub と連携」から先生のアカウントで認可してください。");
        if (t.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return t;
        if (string.IsNullOrEmpty(t.RefreshToken)) throw new VroidHubException("VRoid Hub の認可の期限が切れました。連携し直してください。");
        return await RefreshAsync(t.RefreshToken, ct);
    }

    // ---------------------------------------------------------------- API

    async Task<(HttpStatusCode, JsonNode?, HttpResponseMessage)> ApiAsync(HttpMethod m, string path, HttpContent? content, CancellationToken ct, bool retried = false)
    {
        var t = await ValidTokenAsync(ct);
        var req = new HttpRequestMessage(m, Base + path) { Content = content };
        req.Headers.Add("X-Api-Version", ApiVersion);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t.AccessToken);
        var res = await transport.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.Unauthorized && !retried && !string.IsNullOrEmpty(t.RefreshToken))
        {
            res.Dispose();
            await RefreshAsync(t.RefreshToken, ct);
            return await ApiAsync(m, path, content == null ? null : await CloneAsync(content), ct, true);
        }
        if (res.StatusCode == (HttpStatusCode)429) throw new VroidHubException("VRoid Hub の利用回数の上限に達しました（未承認アプリの制限）。数分待ってからやり直してください。", res.StatusCode);
        JsonNode? j = null;
        if (res.Content.Headers.ContentType?.MediaType?.Contains("json") == true) j = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        return (res.StatusCode, j, res);
    }

    static async Task<HttpContent> CloneAsync(HttpContent c)
    {
        var b = await c.ReadAsByteArrayAsync();
        var n = new ByteArrayContent(b);
        foreach (var h in c.Headers) n.Headers.TryAddWithoutValidation(h.Key, h.Value);
        return n;
    }

    public sealed record ModelInfo(string Id, string? Name, bool Downloadable, bool OtherUsersAvailable, JsonObject? VrmMeta, string? VrmVersion);

    public async Task<ModelInfo> GetModelAsync(string modelId, CancellationToken ct = default)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(modelId ?? "", "^[0-9]{1,24}$")) throw new VroidHubException("VRoid Hub のモデルIDの形式が正しくありません（数字のみ）。");
        var (st, j, res) = await ApiAsync(HttpMethod.Get, $"/api/character_models/{modelId}", null, ct);
        using (res)
        {
            if (st == HttpStatusCode.NotFound) throw new VroidHubException("VRoid Hub にそのモデルがありません（削除済み・非公開・IDの誤り）。生徒に確認してください。", st);
            if (st == HttpStatusCode.Forbidden) throw new VroidHubException("このモデルの利用が許可されていません。生徒に「他のユーザーの利用」を許可してもらってください。", st);
            if (st != HttpStatusCode.OK || j == null) throw new VroidHubException($"VRoid Hub の応答が不正です（{(int)st}）。", st);
            var cm = j["data"]?["character_model"] ?? throw new VroidHubException("VRoid Hub の応答にモデル情報がありません。");
            var ver = cm["latest_character_model_version"];
            var meta = ver?["vrm_meta"] as JsonObject;
            string? vv = ver?["spec_version"]?.GetValue<string>() ?? (meta?["avatarPermission"] != null ? "1.0" : null);
            return new ModelInfo(cm["id"]!.GetValue<string>(), cm["name"]?.GetValue<string>(),
                cm["is_downloadable"]?.GetValue<bool>() ?? false, cm["is_other_users_available"]?.GetValue<bool>() ?? false, meta, vv);
        }
    }

    /// <summary>Issues a download licence and fetches the VRM. The licence is revoked afterwards (the file is kept in
    /// the private avatar store; the teacher re-fetches when the student updates the model).</summary>
    public async Task<byte[]> DownloadAsync(string modelId, CancellationToken ct = default)
    {
        var info = await GetModelAsync(modelId, ct);
        if (!info.OtherUsersAvailable && !info.Downloadable)
            throw new VroidHubException("生徒がこのモデルの利用を許可していません。VRoid Hub のモデル設定で「他のユーザーによる利用」を許可（または先生に個別許可）してもらってください。");
        var (st, j, res) = await ApiAsync(HttpMethod.Post, "/api/download_licenses",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["character_model_id"] = modelId }), ct);
        string licId;
        using (res)
        {
            if (st is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                throw new VroidHubException("ダウンロードの許可が得られませんでした（未承認アプリは、生徒がダウンロードを許可したモデルだけ読み込めます）。", st);
            if (st != HttpStatusCode.OK || j?["data"]?["id"] == null) throw new VroidHubException($"ダウンロードライセンスを発行できませんでした（{(int)st}）。", st);
            licId = j["data"]!["id"]!.GetValue<string>();
        }
        try
        {
            var (st2, _, res2) = await ApiAsync(HttpMethod.Get, $"/api/download_licenses/{Uri.EscapeDataString(licId)}/download", null, ct);
            using (res2)
            {
                var loc = res2.Headers.Location;
                if (st2 is not (HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect) || loc == null)
                    throw new VroidHubException($"VRM のダウンロード先を取得できませんでした（{(int)st2}）。", st2);
                if (loc.Scheme != "https") throw new VroidHubException("ダウンロード先が https ではありません。");
                // presigned URL: no Authorization header, no API headers
                var dl = new HttpRequestMessage(HttpMethod.Get, loc);
                using var file = await transport.SendAsync(dl, ct);
                if (!file.IsSuccessStatusCode) throw new VroidHubException($"VRM のダウンロードに失敗しました（{(int)file.StatusCode}）。", file.StatusCode);
                if (file.Content.Headers.ContentLength > MaxDownloadBytes) throw new VroidHubException("VRM が大きすぎます（60 MB 超）。");
                var bytes = await file.Content.ReadAsByteArrayAsync(ct);
                if (bytes.LongLength > MaxDownloadBytes) throw new VroidHubException("VRM が大きすぎます（60 MB 超）。");
                return bytes;
            }
        }
        finally
        {
            try { var (_, _, r3) = await ApiAsync(HttpMethod.Delete, $"/api/download_licenses/{Uri.EscapeDataString(licId)}", null, ct); r3.Dispose(); }
            catch (VroidHubException) { }
        }
    }
}
