using System.Collections;
using System.IO;
using Newtonsoft.Json.Linq;
using Tensei.Cabinet.Pane;
using Tensei.Cabinet.Protocol;
using UnityEngine;

namespace Tensei.Cabinet.App
{
    /// <summary>
    /// Dev-only protocol extension (proposed, 40-server §12.4), active only with <c>--tensei-autotest</c>:
    /// the test driver (protocol test double or dev server) asks for screenshots and state so that headless runs of
    /// the Linux player can be asserted from outside. Never enabled in production.
    /// </summary>
    public sealed class Autotest
    {
        readonly CabinetApp _app;
        readonly string _dir;

        public Autotest(CabinetApp app, AppArgs args)
        {
            _app = app;
            _scenario = args.Autotest;
            _dir = string.IsNullOrEmpty(args.Artifacts) ? Path.Combine(Application.temporaryCachePath, "autotest") : args.Artifacts;
            Directory.CreateDirectory(_dir);
            Debug.Log("[tensei] autotest scenario " + args.Autotest + " artifacts " + _dir);
        }

        bool _offlineShot;
        readonly string _scenario;

        /// <summary>Scenario "offline": the player starts before any server exists, so it captures its own offline
        /// screen (nobody can ask it to).</summary>
        public void Update()
        {
            if (_scenario == "offline" && !_offlineShot && Time.unscaledTime > 8f && _app.Mode == Mode.Offline)
            {
                _offlineShot = true;
                _app.StartCoroutine(Capture("offline", local: true));
            }
        }

        public void OnMessage(Envelope env)
        {
            switch (env.Type)
            {
                case "autotest_capture": _app.StartCoroutine(Capture((string)env.Data["name"] ?? "shot")); break;
                case "autotest_state": _app.Client.Send("autotest_state", State()); break;
                case "autotest_quit": _app.Quit((int?)env.Data["code"] ?? 0); break;
            }
        }

        JObject State()
        {
            var log = new JArray();
            foreach (var l in _app.Pane.LogLines) log.Add(l);
            return new JObject
            {
                ["mode"] = _app.Mode.ToString(),
                ["banner"] = _app.Pane.BannerText,
                ["panel"] = _app.Pane.PanelVisible ? _app.Pane.PanelTitle : null,
                ["log"] = log,
                ["units"] = _app.Units.Count,
                ["stage"] = _app.NextMap?.Id,
                ["waves_played"] = _app.WavesPlayed,
                ["last_wave_played"] = _app.LastWavePlayed,
                ["reconnects"] = _app.Client.Reconnects,
                ["metrics"] = _app.Metrics.Snapshot(_app.WavesPlayed),
                ["wave_metrics"] = _app.Metrics.Waves,
                ["screen"] = new JArray(Screen.width, Screen.height),
                ["layout"] = Layout(),
            };
        }

        /// <summary>Screen-pixel rectangles (x, y-from-top, w, h) of the layout regions, for assertions.</summary>
        JObject Layout()
        {
            var cam = _app.MainCamera;
            var o = new JObject();
            // board: world (0..18, 0..-18) through the cabinet camera
            Vector3 a = cam.WorldToScreenPoint(new Vector3(0, 0, 0)), b = cam.WorldToScreenPoint(new Vector3(18, -18, 0));
            o["board"] = new JArray(Mathf.Round(a.x), Mathf.Round(Screen.height - a.y), Mathf.Round(b.x - a.x), Mathf.Round(a.y - b.y));
            void Rect(string name, string path)
            {
                var t = _app.Pane.transform.Find(path) as RectTransform;
                if (t == null) return;
                var corners = new Vector3[4];
                t.GetWorldCorners(corners);
                Vector3 tl = RectTransformUtility.WorldToScreenPoint(cam, corners[1]), br = RectTransformUtility.WorldToScreenPoint(cam, corners[3]);
                o[name] = new JArray(Mathf.Round(tl.x), Mathf.Round(Screen.height - tl.y), Mathf.Round(br.x - tl.x), Mathf.Round(tl.y - br.y));
            }
            Rect("pane", "DataPane");
            Rect("header", "DataPane/Header");
            Rect("temple", "DataPane/Temple");
            Rect("roster", "DataPane/Roster");
            Rect("log", "DataPane/Log");
            return o;
        }

        IEnumerator Capture(string name, bool local = false)
        {
            yield return new WaitForEndOfFrame();
            var tex = ScreenCapture.CaptureScreenshotAsTexture();
            var png = tex.EncodeToPNG();
            int w = tex.width, h = tex.height;
            Object.Destroy(tex);
            string safe = string.Concat(name.Split(Path.GetInvalidFileNameChars()));
            string path = Path.Combine(_dir, safe + ".png");
            File.WriteAllBytes(path, png);
            var st = State();
            st["name"] = name; st["path"] = path; st["width"] = w; st["height"] = h; st["sha256"] = Bytes.Sha256Hex(png);
            if (local) File.WriteAllText(Path.Combine(_dir, safe + ".json"), st.ToString());
            else _app.Client.Send("autotest_captured", st);
        }
    }
}
