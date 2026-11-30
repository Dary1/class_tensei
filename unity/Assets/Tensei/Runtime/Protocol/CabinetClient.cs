using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace Tensei.Cabinet.Protocol
{
    /// <summary>
    /// Connection management for the cabinet protocol (I5): connect, hello, reconnect with backoff 1/2/5/10 s,
    /// ping/pong every 15 s with a 45 s silence timeout, and an outbox for messages that must reach the server even
    /// across a reconnect (wave_played, *_done). Tick() is called from the main thread every frame.
    /// </summary>
    public sealed class CabinetClient
    {
        static readonly float[] Backoff = { 1f, 2f, 5f, 10f };
        readonly ICabinetTransport _t;
        readonly Func<JObject> _hello;
        readonly List<string> _outbox = new List<string>();
        long _seq;
        int _attempt;
        float _nextAttempt, _lastRx, _lastPing;
        bool _helloSent, _acked;
        LinkState _prev = LinkState.Disconnected;
        public bool Online => _t.State == LinkState.Connected && _acked;
        public LinkState State => _t.State;
        public string LastError => _t.LastError;
        public int Reconnects { get; private set; }
        public float PingInterval = 15f, SilenceTimeout = 45f;
        public event Action<Envelope> Message;
        public event Action<bool> OnlineChanged;

        public CabinetClient(ICabinetTransport t, Func<JObject> hello) { _t = t; _hello = hello; }

        public void Tick(float now)
        {
            var st = _t.State;
            if (st != _prev)
            {
                if (st == LinkState.Connected)
                {
                    _helloSent = false; _acked = false; _lastRx = now; _lastPing = now;
                }
                else if (st == LinkState.Disconnected && _prev != LinkState.Disconnected)
                {
                    if (_acked) OnlineChanged?.Invoke(false);
                    _acked = false;
                    _nextAttempt = now + Backoff[Mathf.Min(_attempt, Backoff.Length - 1)];
                    _attempt++;
                }
                _prev = st;
            }
            if (st == LinkState.Disconnected)
            {
                if (now >= _nextAttempt)
                {
                    Reconnects++;
                    _t.Connect();
                    if (_t.State == LinkState.Disconnected)
                    {
                        _nextAttempt = now + Backoff[Mathf.Min(_attempt, Backoff.Length - 1)];
                        _attempt++;
                    }
                }
                return;
            }
            if (st != LinkState.Connected) return;
            if (!_helloSent) { SendNow("hello", _hello()); _helloSent = true; }
            int guard = 0;
            while (guard++ < 256 && _t.TryReceive(out var json))
            {
                _lastRx = now;
                Envelope env;
                try { env = Envelope.Parse(json); }
                catch (Exception e) { Debug.LogWarning("[tensei] bad frame: " + e.Message); continue; }
                if (env.Type == "ping") { SendNow("pong", new JObject()); continue; }
                if (env.Type == "pong") continue;
                if (env.Type == "hello_ack")
                {
                    _acked = true; _attempt = 0;
                    OnlineChanged?.Invoke(true);
                    foreach (var m in _outbox) _t.Send(m);
                    _outbox.Clear();
                }
                Message?.Invoke(env);
            }
            if (now - _lastPing >= PingInterval) { _lastPing = now; SendNow("ping", new JObject()); }
            if (now - _lastRx >= SilenceTimeout)
            {
                Debug.LogWarning("[tensei] server silent, reconnecting");
                _t.Close();
            }
        }

        void SendNow(string type, JObject data) => _t.Send(Envelope.Make(type, ++_seq, data));

        /// <summary>Best-effort message (dropped while offline).</summary>
        public void Send(string type, JObject data)
        {
            if (Online) SendNow(type, data);
        }

        /// <summary>Must-deliver message: queued while offline and flushed after the next hello_ack.</summary>
        public void SendReliable(string type, JObject data)
        {
            var json = Envelope.Make(type, ++_seq, data);
            if (Online) _t.Send(json); else _outbox.Add(json);
        }

        public void ForceReconnect() { _t.Close(); _nextAttempt = 0; }
        public void Shutdown() => _t.Close();
    }

    /// <summary>Source of REST resources (40-server §12.2): HTTP against the server, or a directory (mock mode / tests).</summary>
    public interface IContentSource
    {
        IEnumerator Get(string path, Action<byte[], string> done);
    }

    public sealed class HttpContentSource : IContentSource
    {
        readonly string _base, _token;
        public HttpContentSource(string wsUrl, string token)
        {
            var u = new Uri(wsUrl);
            string scheme = u.Scheme == "wss" ? "https" : "http";
            _base = $"{scheme}://{u.Authority}";
            _token = token;
        }

        public IEnumerator Get(string path, Action<byte[], string> done)
        {
            string url = path.StartsWith("http") ? path : _base + path;
            using (var req = UnityWebRequest.Get(url))
            {
                if (!string.IsNullOrEmpty(_token)) req.SetRequestHeader("Authorization", "Bearer " + _token);
                req.timeout = 30;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success) done(null, $"{req.responseCode} {req.error}");
                else done(req.downloadHandler.data, null);
            }
        }
    }

    public sealed class DirectoryContentSource : IContentSource
    {
        readonly string _dir;
        public DirectoryContentSource(string dir) { _dir = dir; }
        public IEnumerator Get(string path, Action<byte[], string> done)
        {
            string rel = path.Replace("/api/cabinet/", "").TrimStart('/');
            string p = Path.Combine(_dir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(p) && File.Exists(p + ".json")) p += ".json";
            if (!File.Exists(p)) done(null, "404 " + rel);
            else done(File.ReadAllBytes(p), null);
            yield break;
        }
    }

    /// <summary>In-memory source for tests.</summary>
    public sealed class MemoryContentSource : IContentSource
    {
        public readonly Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>();
        public IEnumerator Get(string path, Action<byte[], string> done)
        {
            if (Files.TryGetValue(path, out var b)) done(b, null); else done(null, "404 " + path);
            yield break;
        }
    }

    public static class Bytes
    {
        public static string Text(byte[] b)
        {
            if (b.Length >= 2 && b[0] == 0x1f && b[1] == 0x8b)
                using (var gz = new GZipStream(new MemoryStream(b), CompressionMode.Decompress))
                using (var r = new StreamReader(gz, System.Text.Encoding.UTF8)) return r.ReadToEnd();
            return System.Text.Encoding.UTF8.GetString(b);
        }

        public static string Sha256Hex(byte[] b)
        {
            using (var s = System.Security.Cryptography.SHA256.Create())
            {
                var h = s.ComputeHash(b);
                var sb = new System.Text.StringBuilder(64);
                foreach (var x in h) sb.Append(x.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
