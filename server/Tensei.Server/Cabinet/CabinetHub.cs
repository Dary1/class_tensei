using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Tensei.Server.Infra;

namespace Tensei.Server.Cabinet;

/// <summary>
/// The single cabinet (Unity) WebSocket connection of I5 (40-server §12.1). A new connection replaces the old one.
/// Incoming events are recorded for the day state machine (display_ready, wave_played, …).
/// </summary>
public sealed class CabinetHub(IClock clock, ILogger<CabinetHub> log, IServiceProvider sp)
{
    sealed class Conn(WebSocket ws)
    {
        public readonly WebSocket Ws = ws;
        public readonly SemaphoreSlim SendGate = new(1, 1);
        public long Seq;
        public bool HelloDone;
    }

    Conn? _conn;
    readonly ConcurrentDictionary<string, DateTimeOffset> _displayReady = new();
    readonly ConcurrentDictionary<long, JsonObject> _wavePlayed = new();
    readonly ConcurrentDictionary<string, DateTimeOffset> _done = new();
    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(15);

    public bool Connected => _conn is { HelloDone: true, Ws.State: WebSocketState.Open };
    public JsonObject? HelloData { get; private set; }
    public DateTimeOffset? LastSeen { get; private set; }
    /// <summary>Every message sent (type, data) — bounded; for admin status and tests.</summary>
    public ConcurrentQueue<(string Type, string Json)> Sent { get; } = new();
    public event Action? HelloReceived;

    public bool IsDisplayReady(string scanId) => _displayReady.ContainsKey(scanId);
    public JsonObject? WavePlayed(long waveId) => _wavePlayed.GetValueOrDefault(waveId);
    public bool Done(string kind) => _done.ContainsKey(kind);

    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _autotest = new();
    /// <summary>Dev only (40-server §12.4): send an autotest request and wait for the player's reply
    /// (`autotest_captured` / `autotest_state`). Honoured only by a player started with `--tensei-autotest`.</summary>
    public async Task<JsonObject?> AutotestAsync(string type, JsonObject data, TimeSpan timeout, CancellationToken ct = default)
    {
        var reply = type == "autotest_capture" ? "autotest_captured" : "autotest_state";
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _autotest[reply] = tcs;
        await SendAsync(type, data, ct);
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct));
        _autotest.TryRemove(reply, out _);
        return done == tcs.Task ? tcs.Task.Result : null;
    }
    public void ClearDone(string kind) => _done.TryRemove(kind, out _);

    public async Task SendAsync(string type, JsonNode? data, CancellationToken ct = default)
    {
        var c = _conn;
        var payload = data?.ToJsonString() ?? "{}";
        Sent.Enqueue((type, payload));
        while (Sent.Count > 500) Sent.TryDequeue(out _);
        if (c == null || c.Ws.State != WebSocketState.Open) return;
        await c.SendGate.WaitAsync(ct);
        try
        {
            var env = new JsonObject { ["type"] = type, ["seq"] = ++c.Seq, ["ts"] = Jst.Iso(clock.Now), ["data"] = JsonNode.Parse(payload) };
            var bytes = Encoding.UTF8.GetBytes(env.ToJsonString());
            await c.Ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            log.LogInformation("cabinet send {Type} failed: {Err}", type, e.Message);
        }
        finally { c.SendGate.Release(); }
    }

    public async Task RunAsync(WebSocket ws, CancellationToken ct)
    {
        var conn = new Conn(ws);
        var old = Interlocked.Exchange(ref _conn, conn);
        if (old != null)
        {
            try { await old.Ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "replaced", CancellationToken.None); } catch { /* ignore */ }
        }
        log.LogInformation("cabinet connected");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ping = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(PingInterval, cts.Token); } catch (OperationCanceledException) { break; }
                if (_conn == conn) await SendAsync("ping", new JsonObject(), cts.Token);
            }
        }, cts.Token);
        var buf = new byte[64 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, ct);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buf, 0, r.Count);
                    if (ms.Length > 1024 * 1024) throw new InvalidDataException("message too large");
                } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Close) break;
                try { await HandleAsync(conn, Encoding.UTF8.GetString(ms.ToArray()), ct); }
                catch (Exception e) when (e is not OperationCanceledException and not WebSocketException) { log.LogError(e, "cabinet message handling failed"); }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or InvalidDataException)
        {
            log.LogInformation("cabinet receive ended: {Err}", e.Message);
        }
        finally
        {
            cts.Cancel();
            if (_conn == conn) _conn = null;
            try { if (ws.State == WebSocketState.Open) await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { /* ignore */ }
            log.LogInformation("cabinet disconnected");
        }
    }

    async Task HandleAsync(Conn conn, string text, CancellationToken ct)
    {
        JsonObject env;
        try { env = JsonNode.Parse(text)!.AsObject(); }
        catch { log.LogWarning("cabinet: malformed message"); return; }
        var type = env["type"]?.GetValue<string>() ?? "";
        var data = env["data"] as JsonObject ?? new JsonObject();
        LastSeen = clock.Now;
        switch (type)
        {
            case "hello":
                HelloData = data;
                conn.HelloDone = true;
                var feed = sp.GetRequiredService<CabinetFeed>();
                await SendAsync("hello_ack", feed.HelloAck(), ct);
                await feed.SendStateAsync(ct);
                HelloReceived?.Invoke();
                break;
            case "display_ready":
                if (data["scan_id"]?.GetValue<string>() is { } sid) _displayReady[sid] = clock.Now;
                break;
            case "wave_played":
                if (data["wave_id"]?.GetValue<long>() is { } wid) _wavePlayed[wid] = data;
                break;
            case "wave_progress":
                break;
            case "opening_done": case "ending_done": case "replay_done":
                _done[type] = clock.Now;
                break;
            case "autotest_captured": case "autotest_state":
                if (_autotest.TryGetValue(type, out var at)) at.TrySetResult(data);
                break;
            case "ping":
                await SendAsync("pong", new JsonObject(), ct);
                break;
            case "pong":
                break;
            case "log":
                var msg = data["message"]?.GetValue<string>() ?? "";
                log.LogInformation("cabinet log [{Level}] {Msg}", data["level"]?.GetValue<string>(), msg.Length > 300 ? msg[..300] : msg);
                break;
            default:
                log.LogInformation("cabinet: unknown message type {Type}", type.Length > 40 ? type[..40] : type);
                break;
        }
    }
}
