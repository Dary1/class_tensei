using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tensei.Server.Game;

public sealed record ScanPiece(int Id, double XPx, double YPx, double HeadingDeg, bool Upright);

public sealed record VisionScanResult(bool Ok, string? ErrorCode, string? ErrorMessage, List<ScanPiece> Pieces,
    List<int> Missing, List<int> Unexpected, List<int> Duplicates, List<int> NotUpright, string RawJson);

/// <summary>Client of the vision service (frozen I6, vision-interface §3). Transport failures → VISION_DOWN.</summary>
public sealed class VisionClient(HttpClient http)
{
    public const string HttpClientName = "vision";

    public async Task<VisionScanResult> ScanAsync(IEnumerable<int> expectedIds, double durationS, CancellationToken ct)
    {
        var req = new JsonObject
        {
            ["expected_ids"] = new JsonArray(expectedIds.OrderBy(i => i).Select(i => (JsonNode)i).ToArray()),
            ["duration_s"] = durationS,
            ["wait"] = true,
        };
        string raw;
        try
        {
            using var resp = await http.PostAsJsonAsync("/scan", req, ct);
            raw = await resp.Content.ReadAsStringAsync(ct);
            if ((int)resp.StatusCode == 409) return Fail("SCAN_IN_PROGRESS", "スキャン中です", raw);
            if (!resp.IsSuccessStatusCode)
            {
                var code = TryCode(raw) ?? "VISION_DOWN";
                return Fail(code is "CAMERA_UNAVAILABLE" or "NOT_CALIBRATED" ? code : "VISION_DOWN", $"HTTP {(int)resp.StatusCode}", raw);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            return Fail("VISION_DOWN", e.GetType().Name, "{}");
        }
        return Parse(raw);
    }

    public async Task<JsonObject?> HealthAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            return await http.GetFromJsonAsync<JsonObject>("/health", cts.Token);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException) { return null; }
    }

    public async Task<(byte[]? Bytes, string? Type)> SnapshotAsync(CancellationToken ct)
    {
        try
        {
            using var r = await http.GetAsync("/debug/snapshot?annotate=1&scale=0.5", ct);
            if (!r.IsSuccessStatusCode) return (null, null);
            return (await r.Content.ReadAsByteArrayAsync(ct), r.Content.Headers.ContentType?.MediaType);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { return (null, null); }
    }

    /// <summary>Proxy for the teacher's vision page (calibration buttons, 40-server §5). Only whitelisted paths.</summary>
    public async Task<(int Status, string Body)> ProxyPostAsync(string path, CancellationToken ct)
    {
        string[] allowed = ["/calibration/intrinsics/capture", "/calibration/intrinsics/solve", "/calibration/mount-check"];
        if (!allowed.Contains(path)) return (400, "{}");
        try
        {
            using var r = await http.PostAsync(path, new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), ct);
            return ((int)r.StatusCode, await r.Content.ReadAsStringAsync(ct));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { return (502, "{\"error_code\":\"VISION_DOWN\"}"); }
    }

    static string? TryCode(string raw)
    {
        try { return JsonNode.Parse(raw)?["error_code"]?.GetValue<string>(); } catch { return null; }
    }

    static VisionScanResult Fail(string code, string msg, string raw) => new(false, code, msg, [], [], [], [], [], raw);

    public static VisionScanResult Parse(string raw)
    {
        var n = JsonNode.Parse(raw)!.AsObject();
        List<int> Ints(string k) => (n[k] as JsonArray)?.Select(x => x!.GetValue<int>()).ToList() ?? [];
        var pieces = (n["pieces"] as JsonArray ?? []).Select(p => new ScanPiece(
            p!["id"]!.GetValue<int>(), p["x_px"]!.GetValue<double>(), p["y_px"]!.GetValue<double>(),
            p["heading_deg"]?.GetValue<double>() ?? 0, p["upright"]?.GetValue<bool>() ?? true)).ToList();
        var ok = n["ok"]?.GetValue<bool>() ?? false;
        return new VisionScanResult(ok, ok ? null : n["error_code"]?.GetValue<string>() ?? "VISION_DOWN", n["error_message"]?.GetValue<string>(),
            pieces, Ints("missing"), Ints("unexpected"), Ints("duplicates"), Ints("not_upright"), raw);
    }
}
