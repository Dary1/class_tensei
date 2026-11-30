using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Tensei.Cabinet.App;
using Tensei.Cabinet.Protocol;
using Tensei.Cabinet.Scan;
using Tensei.Cabinet.Sim;
using UnityEngine;
using UnityEngine.TestTools;

namespace Tensei.Cabinet.Tests
{
    /// <summary>Drives a real CabinetApp through the I5 protocol over an in-memory transport (the test is the server).</summary>
    public sealed class Rig
    {
        public static string DataDir => Path.Combine(Application.dataPath, "Tensei", "Tests", "Data");
        public static string ArtifactDir
        {
            get
            {
                var d = System.Environment.GetEnvironmentVariable("TENSEI_ARTIFACTS");
                if (string.IsNullOrEmpty(d)) d = Path.Combine(Application.dataPath, "..", "Artifacts", "playmode");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public LoopbackTransport T;
        public MemoryContentSource C;
        public CabinetApp App;
        public readonly List<Envelope> Received = new List<Envelope>();

        public static Rig Create(bool refuse = false)
        {
            var r = new Rig { T = new LoopbackTransport { Refuse = refuse }, C = new MemoryContentSource() };
            CabinetApp.TransportOverride = () => r.T;
            CabinetApp.ContentOverride = () => r.C;
            var go = new GameObject("CabinetApp");
            r.App = go.AddComponent<CabinetApp>();
            CabinetScreen.SetScale(1f);
            return r;
        }

        public void Destroy()
        {
            CabinetApp.TransportOverride = null; CabinetApp.ContentOverride = null;
            if (App != null) Object.Destroy(App.gameObject);
        }

        public void Pump()
        {
            while (T.FromClient.TryDequeue(out var j)) Received.Add(Envelope.Parse(j));
        }

        public Envelope Last(string type) { Pump(); return Received.LastOrDefault(e => e.Type == type); }

        public IEnumerator Until(System.Func<bool> cond, float timeout, string what)
        {
            float t0 = Time.realtimeSinceStartup;
            while (!cond())
            {
                if (Time.realtimeSinceStartup - t0 > timeout) Assert.Fail("timeout waiting for " + what);
                yield return null;
                Pump();
            }
        }

        public IEnumerator Handshake()
        {
            yield return Until(() => Received.Any(e => e.Type == "hello"), 5, "hello");
            T.Push("hello_ack", new JObject { ["server_version"] = "test", ["library_hash"] = SimFactory.LibraryHash, ["fid_white"] = 128, ["scan_bg"] = 16, ["board_px"] = 2160 });
            T.Push("roster", JObject.Parse(File.ReadAllText(Path.Combine(DataDir, "roster.json"))));
            yield return Until(() => App.Client.Online, 5, "online");
        }

        public void BoardMap(string stageId, int attempt = 1)
        {
            var st = JObject.Parse(File.ReadAllText(Path.Combine(DataDir, $"stage_{stageId}.json")));
            st.Remove("groups"); // never sent to the cabinet before the wave
            T.Push("board_map", new JObject
            {
                ["stage"] = st, ["next_wave_at"] = System.DateTimeOffset.Now.AddHours(2).ToString("o"), ["attempt"] = attempt,
                ["consecutive_losses"] = attempt - 1, ["game_state"] = "running",
            });
        }

        /// <summary>Serves bundle (+frames) and pushes wave_play; returns the local verdict used as "server" hash.</summary>
        public SimFactory.Verdict Wave(string stageId, int waveId, float speed, bool corruptHash = false, int resumeTick = 0)
        {
            string json = File.ReadAllText(Path.Combine(DataDir, $"bundle_{stageId}.json"));
            var b = JObject.Parse(json);
            b["wave_id"] = waveId;
            b["library_hash"] = SimFactory.LibraryHash;   // the server stamps its library hash into every bundle
            json = b.ToString(Newtonsoft.Json.Formatting.None);
            var v = SimFactory.RunToEnd(json, b);
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            C.Files[$"/api/cabinet/waves/{waveId}/bundle"] = bytes;
            C.Files[$"/api/cabinet/waves/{waveId}/checkpoints"] = System.Text.Encoding.UTF8.GetBytes(new JArray(v.Checkpoints).ToString());
            var ids = ((JArray)b["units"]).Select(u => (string)u["id"]).ToList();
            using (var s = SimFactory.Create(json, b))
                C.Files[$"/api/cabinet/waves/{waveId}/frames"] = System.Text.Encoding.UTF8.GetBytes(FramesWriter.Record(s, ids, waveId).ToString(Newtonsoft.Json.Formatting.None));
            T.Push("wave_play", new JObject
            {
                ["wave_id"] = waveId, ["bundle_url"] = $"/api/cabinet/waves/{waveId}/bundle", ["bundle_sha256"] = Bytes.Sha256Hex(bytes),
                ["final_hash"] = corruptHash ? "0123456789abcdef" : v.FinalHash, ["checkpoints_url"] = $"/api/cabinet/waves/{waveId}/checkpoints",
                ["speed"] = speed, ["resume_tick"] = resumeTick,
            });
            return v;
        }

        /// <summary>Renders the active camera(s) into a 3840×2160 sRGB target and reads it back (editor stand-in for a
        /// presented frame; the Linux player check uses real ScreenCapture of the back buffer).</summary>
        public Texture2D Render()
        {
            var rt = new RenderTexture(3840, 2160, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Camera cam = App.ScanScreen.Visible ? App.ScanScreen.Camera : App.MainCamera;
            var prev = cam.targetTexture;
            cam.targetTexture = rt;
            Canvas.ForceUpdateCanvases();
            cam.Render();
            cam.targetTexture = prev;
            var active = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(3840, 2160, TextureFormat.RGBA32, false, false);
            tex.ReadPixels(new Rect(0, 0, 3840, 2160), 0, 0, false);
            tex.Apply(false);
            RenderTexture.active = active;
            rt.Release();
            Object.Destroy(rt);
            return tex;
        }

        public string Save(Texture2D tex, string name)
        {
            var p = Path.Combine(ArtifactDir, name + ".png");
            File.WriteAllBytes(p, tex.EncodeToPNG());
            return p;
        }
    }

    public class CabinetPlayTests
    {
        Rig _r;

        [TearDown]
        public void TearDown() { _r?.Destroy(); _r = null; }

        [UnityTest]
        public IEnumerator ScanScreenIsPixelExactAndSendsDisplayReady()
        {
            _r = Rig.Create();
            yield return _r.Handshake();
            _r.BoardMap("1-3");
            yield return null;
            _r.T.Push("scan_begin", new JObject { ["scan_id"] = "s1", ["reason"] = "daily" });
            yield return _r.Until(() => _r.Last("display_ready") != null, 5, "display_ready");
            Assert.AreEqual("s1", (string)_r.Last("display_ready").Data["scan_id"]);
            Assert.AreEqual(Mode.Scan, _r.App.Mode);
            var shot = _r.Render();
            _r.Save(shot, "scan_screen_editor");
            var refTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            refTex.LoadImage(File.ReadAllBytes(Path.Combine(Application.dataPath, "Tensei", "Resources", "Scan", "scan_board_2160.png")));
            var a = shot.GetPixels32(); var b = refTex.GetPixels32();
            int bad = 0, badPane = 0;
            for (int y = 0; y < 2160; y++)
                for (int x = 0; x < 3840; x++)
                {
                    var p = a[y * 3840 + x];
                    if (x < 2160)
                    {
                        var q = b[y * 2160 + x];
                        if (p.r != q.r || p.g != q.g || p.b != q.b) bad++;
                    }
                    else if (x < 2400 && (p.r != 16 || p.g != 16 || p.b != 16)) badPane++;
                    else if (p.r > 64 || p.g > 64 || p.b > 64) badPane++;
                }
            Assert.AreEqual(0, bad, "board pixels differing from scan_board_2160.png");
            Assert.AreEqual(0, badPane, "pane pixels outside the allowed scan colours");
            _r.T.Push("scan_end", new JObject { ["scan_id"] = "s1", ["ok"] = true });
            yield return _r.Until(() => _r.App.Mode == Mode.Idle, 3, "idle after scan");
        }

        [UnityTest]
        public IEnumerator DailySequenceWithFailuresWaveAndResult()
        {
            _r = Rig.Create();
            yield return _r.Handshake();
            _r.BoardMap("1-3", attempt: 2);
            yield return _r.Until(() => _r.App.Mode == Mode.Idle && _r.App.NextMap != null, 3, "idle with map");
            yield return new WaitForSecondsRealtime(0.3f);
            _r.Save(_r.Render(), "01_idle_map");

            // failed scan: missing pieces with nicknames, spare piece
            _r.T.Push("scan_begin", new JObject { ["scan_id"] = "s1" });
            yield return _r.Until(() => _r.Last("display_ready") != null, 5, "display_ready");
            _r.T.Push("scan_end", new JObject
            {
                ["scan_id"] = "s1", ["ok"] = false, ["error_code"] = "MISSING_PIECES", ["message_ja"] = "駒が見つかりません：ミナ、ケン",
                ["missing"] = new JArray(new JObject { ["marker_id"] = 11, ["display_name"] = "ミナ" }, new JObject { ["marker_id"] = 9, ["display_name"] = "ケン" }),
                ["unexpected"] = new JArray(31), ["retry_at"] = System.DateTimeOffset.Now.AddSeconds(60).ToString("o"),
            });
            yield return _r.Until(() => _r.App.Pane.BannerText != null, 3, "error banner");
            StringAssert.Contains("ミナ", _r.App.Pane.BannerText);
            Assert.IsTrue(_r.App.Pane.LogLines.Any(l => l.Contains("#31")), "spare marker id listed");
            yield return new WaitForSecondsRealtime(0.3f);
            _r.Save(_r.Render(), "02_scan_failed_missing");

            // retry ok
            _r.T.Push("scan_begin", new JObject { ["scan_id"] = "s2" });
            yield return _r.Until(() => _r.Received.Count(e => e.Type == "display_ready") == 2, 5, "display_ready 2");
            _r.T.Push("scan_end", new JObject { ["scan_id"] = "s2", ["ok"] = true });
            yield return _r.Until(() => _r.App.Pane.BannerText == null, 3, "banner cleared");

            // wave: verified playback, checkpoints, wave_played with hash_ok
            var v = _r.Wave("1-3", 201, 6f);
            yield return _r.Until(() => _r.App.Mode == Mode.Wave, 3, "wave mode");
            yield return new WaitForSecondsRealtime(4f);
            _r.Save(_r.Render(), "03_wave_mid");
            yield return _r.Until(() => _r.Last("wave_played") != null, 120, "wave_played");
            var wp = _r.Last("wave_played").Data;
            Assert.AreEqual(201, (int)wp["wave_id"]);
            Assert.IsTrue((bool)wp["hash_ok"], "hash_ok");
            Assert.IsFalse((bool)wp["fallback_used"]);
            Assert.AreEqual(v.FinalHash, (string)wp["final_hash"]);
            Assert.IsTrue(_r.Received.Any(e => e.Type == "wave_progress"));

            _r.T.Push("result_show", new JObject
            {
                ["wave_id"] = 201, ["stage_id"] = "1-3", ["outcome"] = v.Outcome, ["temple_hp"] = 17, ["gold"] = 140,
                ["mvp"] = new JObject { ["id"] = "mina", ["display_name"] = "ミナ" }, ["next_stage_id"] = "1-4", ["represent_opened"] = false, ["cleared"] = false,
            });
            yield return _r.Until(() => _r.App.Mode == Mode.Result, 3, "result");
            yield return new WaitForSecondsRealtime(0.3f);
            _r.Save(_r.Render(), "04_result");
        }

        [UnityTest]
        public IEnumerator HashMismatchFallsBackToServerFrames()
        {
            _r = Rig.Create();
            yield return _r.Handshake();
            _r.BoardMap("2-5");
            _r.Wave("2-5", 301, 40f, corruptHash: true);
            yield return _r.Until(() => _r.Last("wave_played") != null, 120, "wave_played");
            var wp = _r.Last("wave_played").Data;
            Assert.IsTrue((bool)wp["fallback_used"], "fallback_used");
            Assert.IsFalse((bool)wp["hash_ok"]);
            Assert.IsTrue(_r.Received.Any(e => e.Type == "log" && ((string)e.Data["message"]).Contains("fallback")));
        }

        [UnityTest]
        public IEnumerator OfflineScreenThenReconnect()
        {
            _r = Rig.Create(refuse: true);
            yield return new WaitForSecondsRealtime(0.5f);
            Assert.AreEqual(Mode.Offline, _r.App.Mode);
            StringAssert.Contains("サーバーに接続できません", _r.App.Pane.BannerText);
            _r.Save(_r.Render(), "05_offline");
            _r.T.Refuse = false;
            yield return _r.Handshake();
            _r.BoardMap("3-2");
            yield return _r.Until(() => _r.App.Mode == Mode.Idle, 15, "idle after reconnect");
            Assert.IsNull(_r.App.Pane.BannerText);
        }

        [UnityTest]
        public IEnumerator ConnectionLostMidWaveKeepsPlayingAndDeliversResult()
        {
            _r = Rig.Create();
            yield return _r.Handshake();
            _r.BoardMap("1-3");
            _r.Wave("1-3", 401, 30f);
            yield return _r.Until(() => _r.App.Mode == Mode.Wave, 3, "wave");
            yield return new WaitForSecondsRealtime(1.5f);
            _r.T.Drop();
            _r.Received.Clear();
            yield return _r.Until(() => !_r.App.Client.Online, 3, "offline");
            Assert.AreEqual(Mode.Wave, _r.App.Mode, "playback continues while offline");
            yield return _r.Until(() => _r.App.LastWavePlayed != null, 120, "wave finished");
            Assert.IsNull(_r.Last("wave_played"), "not sent while offline");
            yield return _r.Handshake();
            yield return _r.Until(() => _r.Last("wave_played") != null, 5, "queued wave_played delivered");
            Assert.AreEqual(401, (int)_r.Last("wave_played").Data["wave_id"]);
        }

        [UnityTest]
        public IEnumerator ResumeMidWaveAfterRestart()
        {
            _r = Rig.Create();
            yield return _r.Handshake();
            _r.BoardMap("2-5");
            _r.Wave("2-5", 501, 1f, resumeTick: 900);
            yield return _r.Until(() => _r.App.Mode == Mode.Wave && _r.App.Board.HasFrame && _r.App.Board.Cur.Tick >= 900, 10, "resumed at tick 900");
            yield return new WaitForSecondsRealtime(1.5f);
            _r.Save(_r.Render(), "06_wave_boss_resumed");
        }

        [UnityTest]
        public IEnumerator PreviewVoteErrorAndAnnouncementScreens()
        {
            _r = Rig.Create();
            yield return _r.Handshake();
            _r.BoardMap("3-2");
            yield return _r.Until(() => _r.App.Mode == Mode.Idle, 3, "idle");
            var b = JObject.Parse(File.ReadAllText(Path.Combine(Rig.DataDir, "bundle_3-2.json")));
            var pl = new JArray();
            foreach (JObject p in (JArray)b["placements"])
            {
                var q = (JObject)p.DeepClone();
                q["range"] = 2250;
                if ((string)p["unit"] == "nagi") { q["misplaced"] = true; q["snapped_x"] = (long)p["x"] + 1000; q["snapped_y"] = p["y"]; }
                pl.Add(q);
            }
            _r.T.Push("preview_show", new JObject { ["placements"] = pl, ["duration_s"] = 60 });
            yield return _r.Until(() => _r.App.Mode == Mode.Preview, 3, "preview");
            yield return new WaitForSecondsRealtime(0.3f);
            Assert.IsTrue(_r.App.Pane.LogLines.Any(l => l.Contains("ナギ")));
            _r.Save(_r.Render(), "07_preview_ranges");

            _r.T.Push("vote_show", new JObject
            {
                ["session_id"] = 3, ["item_id"] = 51, ["subject"] = "ミナ", ["measure"] = "cooldown",
                ["card_text"] = "氷の輪：敵が近くに集まったら、自分のまわり2マスの敵にダメージを与えてスローをかける。", ["votes_cast"] = 17, ["eligible"] = 24, ["phase"] = "open",
            });
            yield return _r.Until(() => _r.App.Mode == Mode.Vote, 3, "vote");
            yield return new WaitForSecondsRealtime(0.3f);
            _r.Save(_r.Render(), "08_vote");
            _r.T.Push("vote_hide", new JObject());
            _r.T.Push("error_show", new JObject { ["code"] = "VISION_DOWN", ["message_ja"] = "カメラに接続できません" });
            _r.T.Push("announce", new JObject { ["kind"] = "weekly_top_item", ["title_ja"] = "今週いちばん買われたアイテム", ["body_ja"] = "疾風の靴（作：ケン）18個" });
            yield return _r.Until(() => _r.App.Pane.BannerText == "カメラに接続できません", 3, "error banner");
            yield return new WaitForSecondsRealtime(0.3f);
            _r.Save(_r.Render(), "09_error_vision_down");
            _r.T.Push("error_clear", new JObject());
            yield return _r.Until(() => _r.App.Pane.BannerText == null, 3, "error cleared");
        }

        [UnityTest]
        public IEnumerator ShortSoakManyWavesKeepsMemoryFlat()
        {
            _r = Rig.Create();
            yield return _r.Handshake();
            _r.BoardMap("1-3");
            var mono = new List<long>();
            for (int w = 0; w < 12; w++)
            {
                _r.C.Files.Clear();       // the test double's own storage must not count as client growth
                _r.Received.Clear();
                int before = 0;
                _r.Wave(w % 2 == 0 ? "1-3" : "3-2", 1000 + w, 200f);
                yield return _r.Until(() => _r.Received.Count(e => e.Type == "wave_played") > before, 120, "wave " + w);
                _r.T.Push("result_show", new JObject { ["wave_id"] = 1000 + w, ["outcome"] = "win", ["temple_hp"] = 20, ["gold"] = 100 });
                yield return null;
                System.GC.Collect();
                mono.Add(UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong());
            }
            // after warm-up, managed memory must not grow wave over wave
            long early = mono.Skip(3).Take(3).Max(), late = mono.Skip(9).Max();
            Debug.Log("[tensei] soak mono MB " + string.Join(", ", mono.Select(m => (m / 1048576.0).ToString("F1"))));
            Assert.That(late, Is.LessThan(early + 8 * 1024 * 1024), "managed memory growth > 8 MB over 6 waves");
        }
    }
}
