using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Tensei.Cabinet.Protocol
{
    /// <summary>I5 envelope: {"type","seq","ts","data"} (40-server §12.1).</summary>
    public sealed class Envelope
    {
        public string Type;
        public long Seq;
        public string Ts;
        public JObject Data;

        public static Envelope Parse(string json)
        {
            var o = Json.Parse(json);
            return new Envelope
            {
                Type = (string)o["type"] ?? "",
                Seq = (long?)o["seq"] ?? 0,
                Ts = (string)o["ts"],
                Data = o["data"] as JObject ?? new JObject(),
            };
        }

        public static string Make(string type, long seq, JObject data)
        {
            var o = new JObject
            {
                ["type"] = type,
                ["seq"] = seq,
                ["ts"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                ["data"] = data ?? new JObject(),
            };
            return o.ToString(Formatting.None);
        }
    }

    /// <summary>JSON parsing without date coercion: timestamps stay ISO strings (Newtonsoft would turn them into
    /// culture-formatted DateTimes).</summary>
    public static class Json
    {
        public static JObject Parse(string json)
        {
            using (var r = new JsonTextReader(new System.IO.StringReader(json)) { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Double })
                return JObject.Load(r);
        }

        public static JArray ParseArray(string json)
        {
            using (var r = new JsonTextReader(new System.IO.StringReader(json)) { DateParseHandling = DateParseHandling.None })
                return JArray.Load(r);
        }
    }

    public enum LinkState { Disconnected, Connecting, Connected }

    /// <summary>Message transport. Implementations queue inbound text frames for the main thread.</summary>
    public interface ICabinetTransport : IDisposable
    {
        LinkState State { get; }
        string LastError { get; }
        void Connect();
        void Close();
        void Send(string json);
        bool TryReceive(out string json);
    }

    /// <summary>WebSocket transport (System.Net.WebSockets, works on Mono/Linux). Background receive loop.</summary>
    public sealed class WsTransport : ICabinetTransport
    {
        readonly Uri _uri;
        readonly string _token;
        readonly ConcurrentQueue<string> _in = new ConcurrentQueue<string>();
        readonly ConcurrentQueue<string> _out = new ConcurrentQueue<string>();
        readonly SemaphoreSlim _sendSignal = new SemaphoreSlim(0);
        ClientWebSocket _ws;
        CancellationTokenSource _cts;
        volatile LinkState _state = LinkState.Disconnected;
        volatile string _error;

        public WsTransport(string url, string token) { _uri = new Uri(url); _token = token; }
        public LinkState State => _state;
        public string LastError => _error;

        public void Connect()
        {
            Close();
            _state = LinkState.Connecting;
            _cts = new CancellationTokenSource();
            var ws = new ClientWebSocket();
            if (!string.IsNullOrEmpty(_token)) ws.Options.SetRequestHeader("Authorization", "Bearer " + _token);
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            _ws = ws;
            var ct = _cts.Token;
            while (_out.TryDequeue(out _)) { }
            Task.Run(() => Run(ws, ct));
        }

        async Task Run(ClientWebSocket ws, CancellationToken ct)
        {
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    await ws.ConnectAsync(_uri, timeout.Token).ConfigureAwait(false);
                }
                _state = LinkState.Connected;
                _error = null;
                var sender = Task.Run(() => SendLoop(ws, ct));
                var buf = new byte[64 * 1024];
                var sb = new StringBuilder();
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var seg = new ArraySegment<byte>(buf);
                    var r = await ws.ReceiveAsync(seg, ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                    if (r.EndOfMessage) { _in.Enqueue(sb.ToString()); sb.Clear(); }
                }
            }
            catch (Exception e)
            {
                _error = e.GetType().Name + ": " + e.Message;
            }
            finally
            {
                _state = LinkState.Disconnected;
                try { _sendSignal.Release(); } catch { }
            }
        }

        async Task SendLoop(ClientWebSocket ws, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    await _sendSignal.WaitAsync(ct).ConfigureAwait(false);
                    while (_out.TryDequeue(out var msg))
                    {
                        var bytes = Encoding.UTF8.GetBytes(msg);
                        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception e) { _error = "send: " + e.Message; }
        }

        public void Send(string json)
        {
            if (_state != LinkState.Connected) return;
            _out.Enqueue(json);
            _sendSignal.Release();
        }

        public bool TryReceive(out string json) => _in.TryDequeue(out json);

        public void Close()
        {
            try { _cts?.Cancel(); } catch { }
            try { _ws?.Abort(); _ws?.Dispose(); } catch { }
            _ws = null;
            _state = LinkState.Disconnected;
        }

        public void Dispose() => Close();
    }

    /// <summary>In-memory transport for tests and the in-editor mock: the test plays the server side.</summary>
    public sealed class LoopbackTransport : ICabinetTransport
    {
        public readonly ConcurrentQueue<string> ToClient = new ConcurrentQueue<string>();
        public readonly ConcurrentQueue<string> FromClient = new ConcurrentQueue<string>();
        public bool Refuse;                 // simulate an unreachable server
        public LinkState State { get; private set; }
        public string LastError { get; private set; }
        public int Connects { get; private set; }
        long _seq;

        public void Connect()
        {
            Connects++;
            if (Refuse) { State = LinkState.Disconnected; LastError = "refused"; return; }
            State = LinkState.Connected;
        }

        public void Close() { State = LinkState.Disconnected; }
        public void Dispose() => Close();
        public void Send(string json) { if (State == LinkState.Connected) FromClient.Enqueue(json); }
        public bool TryReceive(out string json)
        {
            if (State != LinkState.Connected) { json = null; return false; }
            return ToClient.TryDequeue(out json);
        }

        /// <summary>Server → Unity message.</summary>
        public void Push(string type, JObject data) => ToClient.Enqueue(Envelope.Make(type, ++_seq, data));

        /// <summary>Drops the connection as if the server went away.</summary>
        public void Drop() { State = LinkState.Disconnected; LastError = "dropped"; }
    }
}
