using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Tensei.Cabinet.App;
using Tensei.Cabinet.Protocol;
using Tensei.Cabinet.Sim;
using UnityEngine;

namespace Tensei.Cabinet.Tests
{
    public static class Fixture
    {
        public static string Dir => Path.Combine(Application.dataPath, "Tensei", "Tests", "Data");
        public static string Text(string name) => File.ReadAllText(Path.Combine(Dir, name));
        public static JObject Json(string name) => JObject.Parse(Text(name));
    }

    public class SimTests
    {
        [Test]
        public void DownAndReviveEventsNameTheirUnitInFallbackFrames()
        {
            // regression (REQ-0015, library-change-e2e screenshot): the core puts the unit of down/revive in dst, not src
            var down = EventJson.Parse(JObject.Parse("{\"kind\":\"down\",\"tick\":40,\"dst\":\"u3\",\"unit\":\"mina\"}"));
            var rev = EventJson.Parse(JObject.Parse("{\"kind\":\"revive\",\"tick\":90,\"dst\":\"u3\"}"));
            Assert.AreEqual(EvKind.Down, down.Kind);
            Assert.AreEqual(3, down.UnitSlot);
            Assert.AreEqual(3, rev.UnitSlot);
        }

        [Test]
        public void StubSimIsDeterministicAndEnds()
        {
            foreach (var f in new[] { "bundle_1-3.json", "bundle_2-5.json", "bundle_3-2.json" })
            {
                string json = Fixture.Text(f);
                var a = SimFactory.RunToEnd(json, JObject.Parse(json));
                var b = SimFactory.RunToEnd(json, JObject.Parse(json));
                Assert.AreEqual(a.FinalHash, b.FinalHash, f);
                CollectionAssert.AreEqual(a.Checkpoints, b.Checkpoints, f);
                Assert.That(a.EndTick, Is.GreaterThan(200).And.LessThan(12001), f);
                Assert.That(a.FinalHash, Does.Match("^[0-9a-f]{16}$"));
                Assert.That(a.Checkpoints.Count, Is.GreaterThanOrEqualTo(a.EndTick / 20));
            }
        }

        [Test]
        public void MisplacedPieceIsSnappedToBuildableCell()
        {
            var b = Fixture.Json("bundle_1-3.json");
            using (var s = new StubWaveSim(b))
            {
                var f = new BoardFrame();
                s.Fill(f);
                int slot = ((JArray)b["units"]).Select((u, i) => ((string)u["id"], i)).First(t => t.Item1 == "gin").i;
                var u = f.Units[slot];
                Assert.IsTrue(u.Misplaced);
                Assert.AreEqual('.', s.Map.Cell((int)(u.X / 1000), (int)(u.Y / 1000)));
                Assert.AreEqual(25, f.UnitCount);
            }
        }

        [Test]
        public void FramesRoundTripMatchesSimulation()
        {
            var b = Fixture.Json("bundle_1-3.json");
            var ids = ((JArray)b["units"]).Select(u => (string)u["id"]).ToList();
            JObject frames;
            using (var s = new StubWaveSim(b)) frames = FramesWriter.Record(s, ids, 101);
            // serialise like the server would and replay
            var replay = new FramesWaveSim(JObject.Parse(frames.ToString()));
            var truth = new StubWaveSim(b);
            var fr = new BoardFrame(); var ft = new BoardFrame();
            var er = new List<CabinetEvent>(); var et = new List<CabinetEvent>();
            int ticks = 0;
            while (truth.Outcome == SimOutcome.Running)
            {
                truth.Step(); replay.Step(); ticks++;
                truth.DrainEvents(et); replay.DrainEvents(er);
                int t = truth.Tick;
                if (t % 2 != 0) continue;
                truth.Fill(ft); replay.Fill(fr);
                Assert.AreEqual(ft.TempleHp, fr.TempleHp, "temple at " + t);
                Assert.AreEqual(ft.EnemyCount, fr.EnemyCount, "enemies at " + t);
                for (int k = 0; k < ft.UnitCount; k++) Assert.AreEqual(ft.Units[k].Hp, fr.Units[k].Hp, $"unit {k} hp at {t}");
            }
            Assert.AreEqual(et.Count, er.Count, "event count");
            for (int k = 0; k < 20; k++) replay.Step();
            Assert.AreEqual(truth.Outcome, replay.Outcome);
        }

        [Test]
        public void WavePlayerRunsExactlyTwentyTicksPerSecond()
        {
            var json = Fixture.Text("bundle_1-3.json");
            using (var p = new WavePlayer())
            {
                p.Start(SimFactory.Create(json, JObject.Parse(json)), 1f);
                int n = 0;
                for (int k = 0; k < 600; k++) n += p.Advance(1.0 / 60.0); // 10 s at 60 fps
                Assert.AreEqual(200, n);
                p.Speed = 8f;
                n = 0;
                for (int k = 0; k < 60; k++) n += p.Advance(1.0 / 60.0);
                Assert.AreEqual(160, n);
            }
        }

        [Test]
        public void MapParsingRejectsBadRows()
        {
            var st = Fixture.Json("stage_1-3.json");
            var m = MapInfo.FromStageJson(st);
            Assert.IsTrue(m.FindEntrance(out int ec, out int er));
            Assert.AreEqual((3, 0), (ec, er));
            Assert.IsTrue(m.FindTemple(out _, out _));
            Assert.AreEqual(1, m.Lanes.Count);
            ((JArray)st["map"]["rows"]).RemoveAt(0);
            Assert.Throws<System.FormatException>(() => MapInfo.FromStageJson(st));
        }
    }

    public class ProtocolTests
    {
        [Test]
        public void EnvelopeRoundTrip()
        {
            var s = Envelope.Make("display_ready", 7, new JObject { ["scan_id"] = "x" });
            var e = Envelope.Parse(s);
            Assert.AreEqual("display_ready", e.Type);
            Assert.AreEqual(7, e.Seq);
            Assert.AreEqual("x", (string)e.Data["scan_id"]);
            Assert.That(e.Ts, Does.Match(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d"));
        }

        [Test]
        public void ArgsParse()
        {
            var a = AppArgs.Parse(new[] { "x", "--tensei-server", "ws://h:1/ws/cabinet", "--tensei-autotest", "scan_screen", "--output-scale", "0.5", "--tensei-hashcheck", "b.json" });
            Assert.AreEqual("ws://h:1/ws/cabinet", a.Server);
            Assert.AreEqual("scan_screen", a.Autotest);
            Assert.AreEqual(0.5f, a.OutputScale);
            Assert.AreEqual("b.json", a.HashCheck);
        }

        [Test]
        public void ReconnectBackoffIs1_2_5_10Seconds()
        {
            var t = new LoopbackTransport { Refuse = true };
            var c = new CabinetClient(t, () => new JObject());
            var attempts = new List<float>();
            int last = 0;
            for (float now = 0; now < 40f; now += 0.05f)
            {
                c.Tick(now);
                if (t.Connects != last) { last = t.Connects; attempts.Add(Mathf.Round(now * 20f) / 20f); }
            }
            Assert.That(attempts.Count, Is.GreaterThanOrEqualTo(5));
            var gaps = new List<float>();
            for (int k = 1; k < 5; k++) gaps.Add(Mathf.Round((attempts[k] - attempts[k - 1]) * 10f) / 10f);
            CollectionAssert.AreEqual(new[] { 1f, 2f, 5f, 10f }, gaps);
        }

        [Test]
        public void ReliableMessagesSurviveDisconnect()
        {
            var t = new LoopbackTransport();
            var c = new CabinetClient(t, () => new JObject { ["client"] = "unity" });
            c.Tick(0);                        // connects, sends hello
            t.Push("hello_ack", new JObject());
            c.Tick(0.1f);
            Assert.IsTrue(c.Online);
            t.Drop();
            c.Tick(0.2f);
            Assert.IsFalse(c.Online);
            c.SendReliable("wave_played", new JObject { ["wave_id"] = 5 });
            c.Send("wave_progress", new JObject());     // best effort: dropped
            while (t.FromClient.TryDequeue(out _)) { }
            for (float now = 0.2f; now < 3f && t.State != LinkState.Connected; now += 0.1f) c.Tick(now);
            Assert.AreEqual(LinkState.Connected, t.State);
            c.Tick(3f);                       // hello
            t.Push("hello_ack", new JObject());
            c.Tick(3.1f);
            var types = new List<string>();
            while (t.FromClient.TryDequeue(out var j)) types.Add(Envelope.Parse(j).Type);
            CollectionAssert.AreEqual(new[] { "hello", "wave_played" }, types);
        }

        [Test]
        public void PingAndSilenceTimeout()
        {
            var t = new LoopbackTransport();
            var c = new CabinetClient(t, () => new JObject());
            c.Tick(0); t.Push("hello_ack", new JObject()); c.Tick(0.1f);
            while (t.FromClient.TryDequeue(out _)) { }
            c.Tick(16f);
            Assert.IsTrue(t.FromClient.TryDequeue(out var ping));
            Assert.AreEqual("ping", Envelope.Parse(ping).Type);
            t.Push("ping", new JObject()); c.Tick(16.5f);
            Assert.IsTrue(t.FromClient.TryDequeue(out var pong));
            Assert.AreEqual("pong", Envelope.Parse(pong).Type);
            c.Tick(70f); // > 45 s silence
            Assert.AreEqual(LinkState.Disconnected, t.State);
        }
    }

    public class ScanReferenceTests
    {
        /// <summary>The committed reference image is the vision track's byte-exact board (vision-interface §2).</summary>
        [Test]
        public void ReferenceImageHasTheFrozenLayout()
        {
            var path = Path.Combine(Application.dataPath, "Tensei", "Resources", "Scan", "scan_board_2160.png");
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            Assert.IsTrue(tex.LoadImage(File.ReadAllBytes(path)));
            Assert.AreEqual(2160, tex.width); Assert.AreEqual(2160, tex.height);
            var px = tex.GetPixels32();
            var values = new HashSet<int>();
            foreach (var p in px) { Assert.AreEqual(p.r, p.g); Assert.AreEqual(p.r, p.b); values.Add(p.r); }
            CollectionAssert.AreEquivalent(new[] { 0, 16, 128 }, values);
            Color32 At(int u, int v) => px[(2159 - v) * 2160 + u];       // texture rows are bottom-up
            int[][] tiles = { new[] { 16, 16 }, new[] { 1952, 16 }, new[] { 1952, 1952 }, new[] { 16, 1952 }, new[] { 984, 16 }, new[] { 1952, 984 }, new[] { 984, 1952 }, new[] { 16, 984 } };
            foreach (var t in tiles)
            {
                Assert.AreEqual(16, At(t[0] - 1, t[1] + 50).r, "SCAN_BG left of tile");
                Assert.AreEqual(128, At(t[0], t[1]).r, "quiet zone corner");
                Assert.AreEqual(128, At(t[0] + 31, t[1] + 31).r, "quiet zone inner corner");
                Assert.AreEqual(0, At(t[0] + 32, t[1] + 32).r, "marker border");
                Assert.AreEqual(0, At(t[0] + 159, t[1] + 159).r, "marker border far corner");
            }
            Assert.AreEqual(16, At(1080, 1080).r);
            Object.DestroyImmediate(tex);
        }
    }
}

namespace Tensei.Cabinet.Tests
{
    /// <summary>Determinism across runtimes (80-test-strategy §3): the core run inside Unity (Mono) must reproduce the
    /// golden hashes recorded under dotnet (CoreCLR) in tests/golden.</summary>
    public class PauseCountdownTests
    {
        // REQ-0017: a paused daily schedule shows 「一時停止中」 on the data pane, never a countdown to a next wave.
        [Test]
        public void Paused_schedule_shows_paused_not_a_countdown()
        {
            var now = new System.DateTimeOffset(2027, 4, 12, 9, 0, 0, System.TimeSpan.FromHours(9));
            CabinetApp.IdleCountdown(true, null, now.AddHours(3), now, out var label, out var value);
            Assert.AreEqual("毎日のウェーブ", label);
            Assert.AreEqual("一時停止中", value);
            CabinetApp.IdleCountdown(false, null, now.AddHours(3), now, out label, out value);
            Assert.AreEqual("次のウェーブまで", label);
            Assert.AreEqual("03:00:00", value);
            CabinetApp.IdleCountdown(false, null, null, now, out label, out value);
            Assert.AreEqual("", label);
        }
    }

    public class GoldenHashTests
    {
        static string Golden => System.IO.Path.GetFullPath(System.IO.Path.Combine(UnityEngine.Application.dataPath, "..", "..", "tests", "golden"));

        [Test]
        public void MonoReproducesDotnetGoldenHashes()
        {
            if (!SimFactory.UsesCore) Assert.Ignore("core package not linked");
            var dir = System.IO.Path.Combine(Golden, "bundles");
            if (!System.IO.Directory.Exists(dir)) Assert.Ignore("no golden bundles in this checkout");
            int n = 0;
            foreach (var f in System.IO.Directory.GetFiles(dir, "*.json"))
            {
                var exp = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(Golden, "expected", System.IO.Path.GetFileName(f))));
                string json = System.IO.File.ReadAllText(f);
                var v = SimFactory.RunToEnd(json, Tensei.Cabinet.Protocol.Json.Parse(json));
                Assert.AreEqual((string)exp["final_hash"], v.FinalHash, System.IO.Path.GetFileName(f));
                Assert.AreEqual((int)exp["end_tick"], v.EndTick, System.IO.Path.GetFileName(f) + " end tick");
                n++;
            }
            Assert.That(n, Is.GreaterThanOrEqualTo(8));
        }
    }

    /// <summary>REQ-0031: the Lua number/text probe gives exactly tests/lua_probe/expected.tsv under Unity's Mono (the same
    /// file the dotnet test and the Linux player compare with). TENSEI_PROBE_OUT=&lt;file&gt; writes the results.</summary>
    public class LuaProbeTests
    {
        [Test]
        public void MonoMatchesTheExpectedLuaProbe()
        {
            if (!SimFactory.UsesCore) Assert.Ignore("core package not linked");
            var dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "tests", "lua_probe"));
            if (!Directory.Exists(dir)) Assert.Ignore("no tests/lua_probe in this checkout");
            List<string> diffs;
            string actual = SimFactory.LuaProbe(dir, out diffs);
            var outPath = System.Environment.GetEnvironmentVariable("TENSEI_PROBE_OUT");
            if (!string.IsNullOrEmpty(outPath)) File.WriteAllText(outPath, actual);
            Assert.IsEmpty(diffs, diffs.Count + " probe cases differ from tests/lua_probe/expected.tsv:\n" + string.Join("\n", diffs.Take(40)));
        }
    }
}
