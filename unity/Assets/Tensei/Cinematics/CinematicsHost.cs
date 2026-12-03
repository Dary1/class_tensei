using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Tensei.Cabinet.App;
using Tensei.Cabinet.Protocol;
using UnityEngine;

namespace Tensei.Cinematics
{
    /// <summary>
    /// Connects the cinematics to the cabinet client: handles opening_play / ending_play (I5), fetches roster, voices,
    /// avatars and the ending statistics over REST, runs the sequence, and — in autotest mode — records frames
    /// (fixed 20 fps game time, every 5th frame saved as 1920×1080 JPEG) for the headless render check.
    /// </summary>
    public sealed class CinematicsHost : MonoBehaviour
    {
        CabinetApp _app;
        public static int FramesSaved;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            var app = CabinetApp.Instance;
            if (app == null) return;
            var host = app.gameObject.AddComponent<CinematicsHost>();
            host._app = app;
            app.CinematicHook = host.Run;
            if (!string.IsNullOrEmpty(app.Args.BakeIn)) host.StartCoroutine(Guarded(AvatarBake.Run(app.Args.BakeIn, app.Args.BakeOut, host.transform)));
        }

        static bool _bakeFailed;

        /// <summary>Runs a headless coroutine (and the coroutines it yields) so that an exception ends the player with
        /// exit code 4 instead of leaving it running until the caller's timeout (REQ-0023: the exit code is the result).</summary>
        static IEnumerator Guarded(IEnumerator inner)
        {
            while (!_bakeFailed)
            {
                object cur;
                try
                {
                    if (!inner.MoveNext()) yield break;
                    cur = inner.Current;
                }
                catch (System.Exception e)
                {
                    _bakeFailed = true;
                    Debug.LogError($"[tensei] bake failed: {e}");
                    HeadlessExit.Request(4, 1);
                    yield break;
                }
                yield return cur is IEnumerator nested ? Guarded(nested) : cur;
            }
        }

        public IEnumerator Run(string type, JObject data)
        {
            int max = (int?)data["max_students"] ?? 999;          // dev: short versions (opening_short / ending_short)
            bool perf = (bool?)data["perf"] ?? false;             // dev: measure loading and uncapped frame time (REQ-0014)
            var root = new GameObject(type == "opening_play" ? "Opening" : "Ending");
            List<CastMember> cast = null;
            var perfLog = new JObject { ["type"] = type };
            var loadSw = System.Diagnostics.Stopwatch.StartNew();
            long mem0 = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
            yield return LoadCast(data, max, root.transform, c => cast = c, perfLog);
            perfLog["cast_load_s"] = System.Math.Round(loadSw.Elapsed.TotalSeconds, 2);
            perfLog["alloc_delta_mb"] = System.Math.Round((UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() - mem0) / 1048576.0, 1);
            var lines = new Dictionary<string, AudioClip>();
            string vbase = (string)data["voice_base_url"] ?? "/api/cabinet/voice/";
            foreach (var k in type == "opening_play" ? new[] { "intro", "intro2", "call_all", "outro" } : new[] { "ending", "ending2" })
                yield return _app.Content.Get(vbase + "king/" + k + ".wav", (b, e) => { if (b != null) lines[k] = Wav.Load(b, k); });

            bool capture = !string.IsNullOrEmpty(_app.Args.Autotest) && !string.IsNullOrEmpty(_app.Args.Artifacts);
            string capDir = capture ? Path.Combine(_app.Args.Artifacts, type == "opening_play" ? "opening" : "ending") : null;
            if (capture) { Directory.CreateDirectory(capDir); Time.captureFramerate = 20; }
            _app.MainCamera.enabled = type != "opening_play";
            double duration;
            Stage stage;
            if (type == "opening_play")
            {
                var op = root.AddComponent<OpeningSequence>();
                op.Build(cast, lines);
                stage = op; duration = op.Duration;
            }
            else
            {
                JObject ending = null;
                yield return _app.Content.Get((string)data["ending_url"] ?? "/api/cabinet/ending", (b, e) => { if (b != null) ending = Json.Parse(Bytes.Text(b)); });
                Texture photo = null;
                yield return _app.Content.Get("/api/cabinet/photos/classroom.jpg", (b, e) =>
                {
                    if (b == null) return;
                    var t = new Texture2D(2, 2); if (t.LoadImage(b)) photo = t; else Destroy(t);
                });
                // the MVP wave highlight on the board (re-simulated from its stored bundle, from highlight_from_tick)
                var mw = ending?["mvp_wave"] as JObject;
                string bundleJson = null;
                if (mw != null) yield return _app.Content.Get($"/api/cabinet/waves/{(int?)mw["wave_id"]}/bundle", (b, e) => { if (b != null) bundleJson = Bytes.Text(b); });
                var en = root.AddComponent<EndingSequence>();
                if (max < 999) en.Roll = 14;
                en.RollActive = on =>
                {
                    _app.MainCamera.enabled = on;
                    if (on && bundleJson != null) _app.PlayHighlight(bundleJson, (int?)mw["highlight_from_tick"] ?? 0);
                    if (!on) _app.StopHighlight();
                };
                en.Build(cast, ending, photo, lines);
                stage = en; duration = en.Duration;
            }
            int frame = 0;
            float t0 = Time.time;
            int vsync = QualitySettings.vSyncCount, fps = Application.targetFrameRate;
            var ft = new List<float>();
            if (perf) { capture = false; Time.captureFramerate = 0; QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1; }
            while (Time.time - t0 < duration + 0.5f && stage != null)
            {
                if (capture)
                {
                    yield return new WaitForEndOfFrame();
                    if (frame++ % 5 == 0) SaveFrame(capDir, FramesSaved++);
                }
                if (perf && Time.time - t0 > 1f) ft.Add(Time.unscaledDeltaTime * 1000f);
                yield return null;
            }
            if (capture) Time.captureFramerate = 0;
            if (perf)
            {
                QualitySettings.vSyncCount = vsync; Application.targetFrameRate = fps;
                ft.Sort();
                float P(float q) => ft.Count == 0 ? 0 : ft[System.Math.Min(ft.Count - 1, (int)(ft.Count * q))];
                double sum = 0; foreach (var f in ft) sum += f;
                perfLog["frames"] = ft.Count;
                perfLog["frame_ms_avg"] = ft.Count == 0 ? 0 : System.Math.Round(sum / ft.Count, 2);
                perfLog["frame_ms_p50"] = System.Math.Round(P(0.5f), 2); perfLog["frame_ms_p95"] = System.Math.Round(P(0.95f), 2);
                perfLog["frame_ms_p99"] = System.Math.Round(P(0.99f), 2); perfLog["frame_ms_max"] = ft.Count == 0 ? 0 : System.Math.Round(ft[ft.Count - 1], 2);
                perfLog["total_allocated_mb"] = System.Math.Round(UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576.0, 1);
                perfLog["total_reserved_mb"] = System.Math.Round(UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576.0, 1);
                perfLog["gfx_driver_mb"] = System.Math.Round(UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver() / 1048576.0, 1);
                perfLog["rss_mb"] = RssMb();
                perfLog["resolution"] = $"{Screen.width}x{Screen.height}";
                perfLog["gpu"] = SystemInfo.graphicsDeviceName; perfLog["api"] = SystemInfo.graphicsDeviceType.ToString();
                Debug.Log("[tensei] cine perf " + perfLog.ToString(Newtonsoft.Json.Formatting.None));
                if (!string.IsNullOrEmpty(_app.Args.Artifacts))
                    File.WriteAllText(Path.Combine(_app.Args.Artifacts, $"cine_perf_{(type == "opening_play" ? "opening" : "ending")}.json"), perfLog.ToString());
            }
            _app.StopHighlight();
            _app.MainCamera.enabled = true;
            foreach (var c in cast) if (c.Rig != null) Destroy(c.Rig.gameObject);
            Destroy(root);
            CineKit.ClearCache();
            Resources.UnloadUnusedAssets();
        }

        RenderTexture _full, _half;
        Texture2D _read;

        void SaveFrame(string dir, int n)
        {
            if (_full == null)
            {
                _full = new RenderTexture(Screen.width, Screen.height, 0, RenderTextureFormat.ARGB32);
                _half = new RenderTexture(1920, 1080, 0, RenderTextureFormat.ARGB32);
                _read = new Texture2D(1920, 1080, TextureFormat.RGB24, false);
            }
            ScreenCapture.CaptureScreenshotIntoRenderTexture(_full);
            // the capture is bottom-up on some graphics APIs: flip while downscaling
            bool flip = SystemInfo.graphicsUVStartsAtTop;
            Graphics.Blit(_full, _half, new Vector2(1, flip ? -1 : 1), new Vector2(0, flip ? 1 : 0));
            var prev = RenderTexture.active;
            RenderTexture.active = _half;
            _read.ReadPixels(new Rect(0, 0, 1920, 1080), 0, 0, false);
            RenderTexture.active = prev;
            File.WriteAllBytes(Path.Combine(dir, $"f_{n:00000}.jpg"), _read.EncodeToJPG(85));
        }

        static double RssMb()
        {
            try
            {
                foreach (var l in File.ReadAllLines("/proc/self/status"))
                    if (l.StartsWith("VmRSS:")) return System.Math.Round(long.Parse(l.Substring(6).Trim().Split(' ')[0]) / 1024.0, 1);
            }
            catch { }
            return System.Math.Round(System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576.0, 1);
        }

        /// <summary>REQ-0014 decision 6: more than this many VRMs on screen → the class budget (1024 px compressed
        /// textures, no CPU copies); a few VRMs keep full resolution for the close-ups.</summary>
        public const int FullResolutionUpTo = 4;
        public const int LoadConcurrency = 4;

        IEnumerator LoadCast(JObject data, int max, Transform parent, System.Action<List<CastMember>> done, JObject perfLog)
        {
            var units = new List<JObject>();
            if (_app.Units.Count > 0)
                foreach (var u in _app.Units)
                    units.Add(new JObject { ["id"] = u.Id, ["display_name"] = u.DisplayName, ["unit_name"] = u.UnitName, ["marker_id"] = u.MarkerId, ["avatar_url"] = u.AvatarUrl });
            else
            {
                JObject r = null;
                yield return _app.Content.Get((string)data["roster_url"] ?? "/api/cabinet/roster", (b, e) => { if (b != null) r = Json.Parse(Bytes.Text(b)); });
                foreach (JObject u in (JArray)r?["units"] ?? new JArray()) units.Add(u);
            }
            // ending: seats and stats from the ending JSON (students list) override/extend the roster
            JObject ending = null;
            if (data["ending_url"] != null)
                yield return _app.Content.Get((string)data["ending_url"], (b, e) => { if (b != null) ending = Json.Parse(Bytes.Text(b)); });
            units.Sort((a, b) => ((int?)a["marker_id"] ?? 99).CompareTo((int?)b["marker_id"] ?? 99));
            var ids = new List<string>(); foreach (var u in units) ids.Add((string)u["id"]); ids.Sort(string.CompareOrdinal);
            var cast = new List<CastMember>();
            string vbase = (string)data["voice_base_url"] ?? "/api/cabinet/voice/";
            int withVrm = 0;
            for (int i = 0; i < units.Count && i < max; i++) if (!string.IsNullOrEmpty((string)units[i]["avatar_url"])) withVrm++;
            var opt = withVrm > FullResolutionUpTo ? VrmLoadOptions.Class : VrmLoadOptions.Full;
            if ((string)data["vrm_policy"] == "full") opt = VrmLoadOptions.Full;           // dev: measure without the budget
            if ((string)data["vrm_policy"] == "class") opt = VrmLoadOptions.Class;
            // REQ-0014 class budget: spring LOD — only the 6 avatars nearest the camera simulate their hair/skirts
            SpringDriver.MaxActive = opt.MaxTextureSize > 0 ? 6 : 0;
            if (data["spring_lod"] != null) SpringDriver.MaxActive = (int)data["spring_lod"];      // dev: measurements
            perfLog["spring_lod"] = SpringDriver.MaxActive;
            var loads = new JArray();
            long texBefore = 0, texAfter = 0; int vrms = 0, tris = 0;
            perfLog["vrm_policy"] = opt.MaxTextureSize > 0 ? $"class (max {opt.MaxTextureSize}px, compressed={opt.Compress})" : "full";
            // VRMs load in batches of LoadConcurrency (UniVRM parses/builds partly off the main thread); only a batch's
            // bytes are held at once (~20 MB each) so the managed heap stays small for 24-hour operation
            var pending = new List<(CastMember m, System.Threading.Tasks.Task<AvatarRig> t)>();
            IEnumerator Drain()
            {
                foreach (var (pm, t) in pending)
                {
                    while (!t.IsCompleted) yield return null;
                    if (t.Exception == null)
                    {
                        pm.Rig = t.Result;
                        var a = pm.Rig.Vrm;
                        vrms++; texBefore += a.TextureBytesBefore; texAfter += a.TextureBytesAfter; tris += a.Triangles;
                        loads.Add(new JObject { ["id"] = pm.Id, ["ms"] = System.Math.Round(a.LoadMs), ["height_m"] = System.Math.Round(pm.Rig.Height, 3),
                            ["tex_mb"] = System.Math.Round(a.TextureBytesAfter / 1048576.0, 1), ["tris"] = a.Triangles, ["vrm"] = a.Vrm0x ? "0.x" : "1.0" });
                    }
                    else Debug.LogWarning($"[tensei] VRM of {pm.Id} unusable, stand-in instead: {t.Exception.GetBaseException().Message}");
                    if (pm.Rig == null) pm.Rig = AvatarFactory.StandIn(pm.Id, pm.DisplayName, Mathf.Max(0, pm.Slot), parent);
                }
                pending.Clear();
            }
            foreach (var u in units)
            {
                if (cast.Count >= max) break;
                var m = new CastMember
                {
                    Id = (string)u["id"], DisplayName = (string)u["display_name"] ?? (string)u["id"], UnitName = (string)u["unit_name"],
                    MarkerId = (int?)u["marker_id"] ?? -1, Slot = ids.IndexOf((string)u["id"]),
                };
                if (ending?["students"] is JArray st)
                    foreach (JObject s in st)
                        if ((string)s["id"] == m.Id) { m.Seat = (string)s["seat"]?["label"]; m.ItemName = (string)s["item_name"]; }
                if (data["roster_url"] != null || data["voice_base_url"] != null)
                    yield return _app.Content.Get(vbase + m.Id + ".wav", (b, e) => { if (b != null) m.Call = Wav.Load(b, m.Id); });
                byte[] vrm = null;
                string av = (string)u["avatar_url"];
                if (!string.IsNullOrEmpty(av)) yield return _app.Content.Get(av, (b, e) => vrm = b);
                if (vrm != null) pending.Add((m, AvatarFactory.LoadVrm(vrm, m.Id, m.DisplayName, parent, opt)));
                else m.Rig = AvatarFactory.StandIn(m.Id, m.DisplayName, Mathf.Max(0, m.Slot), parent);
                cast.Add(m);
                if (pending.Count >= LoadConcurrency) yield return Drain();
            }
            yield return Drain();
            perfLog["vrms"] = vrms; perfLog["triangles"] = tris;
            perfLog["texture_mb_before"] = System.Math.Round(texBefore / 1048576.0, 1);
            perfLog["texture_mb_after"] = System.Math.Round(texAfter / 1048576.0, 1);
            perfLog["loads"] = loads;
            done(cast);
        }
    }
}
