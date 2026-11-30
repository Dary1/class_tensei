using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Tensei.FakeCabinet;

public sealed class FakeCabinetOptions
{
    /// <summary>Delay before answering scan_begin with display_ready.</summary>
    public TimeSpan DisplayDelay { get; set; } = TimeSpan.Zero;
    /// <summary>Never send display_ready (→ DISPLAY_TIMEOUT).</summary>
    public bool SlowDisplay { get; set; }
    /// <summary>Report a hash mismatch and play the fallback frames.</summary>
    public bool HashMismatch { get; set; }
    /// <summary>Do not report wave_played (simulates a crash during playback).</summary>
    public bool NeverFinishWave { get; set; }
    /// <summary>Wall-clock time to "play" a wave before reporting wave_played.</summary>
    public TimeSpan PlayTime { get; set; } = TimeSpan.Zero;
    public string Version { get; set; } = "1.0.0";
    public string LibraryHash { get; set; } = "0000000000000000";
}

/// <summary>
/// The Unity side of the cabinet protocol I5 (40-server §12) for tests and CI (80-test-strategy §4):
/// hello, display_ready, verify + "play" (bundle sha256 check, checkpoints → wave_progress), wave_played,
/// opening/ending/replay done, ping/pong. Every received envelope is recorded.
/// </summary>
public sealed class FakeCabinetClient : IAsyncDisposable
{
    readonly FakeCabinetOptions _o;
    readonly HttpClient _rest;
    WebSocket? _ws;
    CancellationTokenSource? _cts;
    Task? _loop;
    long _seq;
    readonly SemaphoreSlim _send = new(1, 1);
    public ConcurrentQueue<JsonObject> Received { get; } = new();
    public ConcurrentQueue<string> Errors { get; } = new();
    public ConcurrentDictionary<long, JsonObject> Played { get; } = new();

    public FakeCabinetClient(HttpClient rest, FakeCabinetOptions? options = null)
    {
        _rest = rest;
        _o = options ?? new FakeCabinetOptions();
    }

    public FakeCabinetOptions Options => _o;
    public bool IsOpen => _ws?.State == WebSocketState.Open;

    public async Task ConnectAsync(Func<CancellationToken, Task<WebSocket>> connect, CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ws = await connect(_cts.Token);
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        await SendAsync("hello", new JsonObject
        {
            ["client"] = "fake-cabinet", ["version"] = _o.Version, ["core_commit"] = "fake", ["library_hash"] = _o.LibraryHash,
            ["screen"] = new JsonArray(3840, 2160),
        });
    }

    public static async Task<WebSocket> ConnectClientWebSocket(Uri uri, string token, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await ws.ConnectAsync(uri, ct);
        return ws;
    }

    public async Task SendAsync(string type, JsonObject data)
    {
        if (_ws == null) return;
        var env = new JsonObject { ["type"] = type, ["seq"] = Interlocked.Increment(ref _seq), ["ts"] = DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz"), ["data"] = data };
        await _send.WaitAsync();
        try { await _ws.SendAsync(Encoding.UTF8.GetBytes(env.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None); }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException) { Errors.Enqueue("send: " + e.Message); }
        finally { _send.Release(); }
    }

    public IEnumerable<JsonObject> OfType(string type) => Received.Where(m => m["type"]?.GetValue<string>() == type);

    public async Task<JsonObject> WaitForAsync(string type, TimeSpan timeout, Func<JsonObject, bool>? pred = null, int skip = 0)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var m = OfType(type).Where(x => pred == null || pred((JsonObject)x["data"]!)).Skip(skip).FirstOrDefault();
            if (m != null) return m;
            await Task.Delay(20);
        }
        throw new TimeoutException($"fake cabinet: no '{type}' within {timeout}");
    }

    async Task LoopAsync(CancellationToken ct)
    {
        var buf = new byte[256 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && _ws!.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buf, ct);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                var env = JsonNode.Parse(ms.ToArray())!.AsObject();
                Received.Enqueue(env);
                _ = Task.Run(() => HandleAsync(env, ct));
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    }

    async Task HandleAsync(JsonObject env, CancellationToken ct)
    {
        var data = env["data"] as JsonObject ?? new JsonObject();
        try
        {
            switch (env["type"]?.GetValue<string>())
            {
                case "scan_begin":
                    if (_o.SlowDisplay) return;
                    if (_o.DisplayDelay > TimeSpan.Zero) await Task.Delay(_o.DisplayDelay, ct);
                    await SendAsync("display_ready", new JsonObject { ["scan_id"] = data["scan_id"]!.GetValue<string>() });
                    break;
                case "wave_play":
                    await PlayAsync(data, ct);
                    break;
                case "opening_play": await SendAsync("opening_done", new JsonObject()); break;
                case "ending_play": await SendAsync("ending_done", new JsonObject()); break;
                case "replay_play": await SendAsync("replay_done", new JsonObject()); break;
                case "ping": await SendAsync("pong", new JsonObject()); break;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { Errors.Enqueue(e.GetType().Name + ": " + e.Message); }
    }

    async Task PlayAsync(JsonObject d, CancellationToken ct)
    {
        var waveId = d["wave_id"]!.GetValue<long>();
        var bundle = await _rest.GetByteArrayAsync(d["bundle_url"]!.GetValue<string>(), ct);
        var sha = Convert.ToHexString(SHA256.HashData(bundle)).ToLowerInvariant();
        if (sha != d["bundle_sha256"]?.GetValue<string>()) Errors.Enqueue($"bundle sha256 mismatch for wave {waveId}");
        var cps = JsonNode.Parse(await _rest.GetStringAsync(d["checkpoints_url"]!.GetValue<string>(), ct))!.AsArray();
        var finalHash = d["final_hash"]?.GetValue<string>();
        if (cps.Count > 0 && cps[^1]!.GetValue<string>() != finalHash) Errors.Enqueue("final hash is not the last checkpoint");
        if (_o.HashMismatch)
        {
            var gz = await _rest.GetByteArrayAsync($"/api/cabinet/waves/{waveId}/frames", ct);
            using var z = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress);
            using var sr = new StreamReader(z);
            _ = JsonNode.Parse(await sr.ReadToEndAsync(ct));
        }
        for (var i = 0; i < Math.Min(cps.Count, 5); i++)
            await SendAsync("wave_progress", new JsonObject { ["wave_id"] = waveId, ["checkpoint"] = i, ["hash"] = _o.HashMismatch && i >= 2 ? "ffffffffffffffff" : cps[i]!.GetValue<string>() });
        if (_o.PlayTime > TimeSpan.Zero) await Task.Delay(_o.PlayTime, ct);
        if (_o.NeverFinishWave) return;
        var played = new JsonObject
        {
            ["wave_id"] = waveId, ["final_hash"] = _o.HashMismatch ? "ffffffffffffffff" : finalHash, ["hash_ok"] = !_o.HashMismatch,
            ["first_mismatch"] = _o.HashMismatch ? 2 : null, ["fallback_used"] = _o.HashMismatch,
        };
        Played[waveId] = played;
        await SendAsync("wave_played", played);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ws?.State == WebSocketState.Open)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { /* closing */ }
        _cts?.Cancel();
        if (_loop != null) { try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { } }
        _ws?.Dispose();
    }
}
