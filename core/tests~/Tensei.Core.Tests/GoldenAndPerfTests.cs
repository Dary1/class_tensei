using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Xunit;
using Xunit.Abstractions;

namespace Tensei.Core.Tests
{
    /// <summary>Expected outcome of a golden bundle (tests/golden/expected/&lt;name&gt;.json).</summary>
    public sealed class GoldenExpected
    {
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("outcome")] public string Outcome { get; set; } = "";
        [JsonProperty("temple_hp")] public int TempleHp { get; set; }
        [JsonProperty("end_tick")] public int EndTick { get; set; }
        [JsonProperty("final_hash")] public string FinalHash { get; set; } = "";
        [JsonProperty("checkpoints")] public List<string> Checkpoints { get; set; } = new List<string>();
    }

    public static class Golden
    {
        public static string RepoRoot()
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "Tensei.sln"))) d = d.Parent;
            if (d == null) throw new InvalidOperationException("Tensei.sln not found above " + AppContext.BaseDirectory);
            return d.FullName;
        }

        public static string Dir => Path.Combine(RepoRoot(), "tests", "golden");

        /// <summary>The non-Lua golden set (REQ-0004). Lua goldens are added by REQ-0005.</summary>
        public static IEnumerable<(string name, SimBundle bundle)> CoreCases()
        {
            yield return ("c01_grunt_duel", Kit.Bundle(Kit.Straight("g-duel"), new[] { (Kit.Unit("a"), Kit.At("a", 5.5m, 7.5m)) }, Kit.Group("grunt", 1)));
            yield return ("c02_class25_snake_l1", Scenarios.Fixture25(Kit.Snake("g-1-1"), 1));
            yield return ("c03_class25_snake_l4", Scenarios.Fixture25(Kit.Snake("g-snake4"), 4));
            yield return ("c04_class25_fork_l3", Scenarios.Fixture25(Kit.Fork("g-fork"), 3));
            var wall = Kit.Snake("g-wall"); wall.Wall = true;
            yield return ("c05_wall_boss_gate", Scenarios.Fixture25(wall, 3, boss: true));
            var dragon = Scenarios.Fixture25(Kit.Snake("g-dragon"), 2, units: 12);
            dragon.Stage.Groups.Add(Kit.Group("boss_dragon", 1, 5, 1, "A", 1));
            yield return ("c06_boss_dragon", dragon);
            var lord = Kit.Bundle(Kit.Snake("g-lord"), new[] { (Kit.Unit("aoi", 10, 6, 2, 2), Kit.At("aoi", 3.5m, 6.5m)), (Kit.Unit("ken", 4, 8, 4, 4), Kit.At("ken", 5.5m, 9.5m)) }, Kit.Group("boss_lord", 1, 0, 1, "A", 1));
            yield return ("c07_boss_lord_summons", lord);
            var fly = Scenarios.Fixture25(Kit.Snake("g-fly"), 2, units: 10);
            fly.Stage.Groups.Add(Kit.Group("flyer", 6, 3, 1.5m, "A", 2));
            yield return ("c08_flyers", fly);
            var mis = Scenarios.Fixture25(Kit.Straight("g-misplaced"), 1, units: 6);
            mis.Placements[0].X = 5500; mis.Placements[0].Y = 8500;   // on the lane
            mis.Placements[1].X = -300; mis.Placements[1].Y = 9000;   // off the board
            mis.Placements[2].X = 14600; mis.Placements[2].Y = 8600;  // on the temple
            yield return ("c09_misplaced_pieces", mis);
            var loss = Scenarios.Fixture25(Kit.Straight("g-loss"), 8, units: 3);
            loss.Stage.TempleHp = 5;
            yield return ("c10_loss", loss);
            var tl = Scenarios.Fixture25(Kit.Snake("g-timelimit"), 1, units: 2);
            tl.Stage.TimeLimitS = 30;
            yield return ("c11_time_limit", tl);
            var items = Scenarios.Fixture25(Kit.Snake("g-items"), 2, units: 8);
            items.Items.Add(new ItemSpec { Id = "aoi", AuthorNickname = "あおい", Name = "疾風の靴", Stats = new StatBlock(-1, 0, 0, 2) });
            items.Items.Add(new ItemSpec { Id = "emi", AuthorNickname = "えみ", Name = "鉄の盾", Stats = new StatBlock(3, 0, 0, 0) });
            foreach (var u in items.Units) { u.Equipped.Add("aoi"); u.Equipped.Add("emi"); }
            yield return ("c12_item_stats", items);
        }

        public static GoldenExpected Expect(string name, WaveResult r) => new GoldenExpected
        {
            Name = name, Outcome = r.Outcome, TempleHp = r.TempleHp, EndTick = r.EndTick, FinalHash = r.FinalHash, Checkpoints = r.Checkpoints,
        };
    }

    public class GoldenReplayTests
    {
        private readonly ITestOutputHelper _out;
        public GoldenReplayTests(ITestOutputHelper o) { _out = o; }

        /// <summary>Regenerates tests/golden when TENSEI_GOLDEN_WRITE=1 (commit as "tests: golden update (REQ-NNNN) — reason").</summary>
        [Fact]
        public void WriteGoldenFilesWhenRequested()
        {
            if (Environment.GetEnvironmentVariable("TENSEI_GOLDEN_WRITE") != "1") return;
            Directory.CreateDirectory(Path.Combine(Golden.Dir, "bundles"));
            Directory.CreateDirectory(Path.Combine(Golden.Dir, "expected"));
            foreach (var (name, b) in Golden.CoreCases())
            {
                b.WaveId = 0;
                var text = BundleJson.Write(b);
                File.WriteAllText(Path.Combine(Golden.Dir, "bundles", name + ".json"), text + "\n");
                var r = Simulation.RunToEnd(BundleJson.Parse(text));
                File.WriteAllText(Path.Combine(Golden.Dir, "expected", name + ".json"), CanonicalJson.Serialize(Golden.Expect(name, r), true) + "\n");
                _out.WriteLine(name + " " + r.Outcome + " " + r.FinalHash);
            }
        }

        public static IEnumerable<object[]> Files()
        {
            var dir = Path.Combine(Golden.Dir, "bundles");
            if (!Directory.Exists(dir)) yield break;
            foreach (var f in Directory.GetFiles(dir, "*.json").OrderBy(x => x, StringComparer.Ordinal))
                yield return new object[] { Path.GetFileNameWithoutExtension(f) };
        }

        [Theory]
        [MemberData(nameof(Files))]
        public void GoldenBundleReproducesExpectedHash(string name)
        {
            var b = BundleJson.Parse(File.ReadAllText(Path.Combine(Golden.Dir, "bundles", name + ".json")));
            var exp = CanonicalJson.Deserialize<GoldenExpected>(File.ReadAllText(Path.Combine(Golden.Dir, "expected", name + ".json")));
            var r = Simulation.RunToEnd(b);
            Assert.Equal(exp.Outcome, r.Outcome);
            Assert.Equal(exp.TempleHp, r.TempleHp);
            Assert.Equal(exp.EndTick, r.EndTick);
            Assert.Equal(exp.Checkpoints, r.Checkpoints);
            Assert.Equal(exp.FinalHash, r.FinalHash);
        }

        [Fact]
        public void AtLeastTwelveGoldenBundlesExist() => Assert.True(Files().Count() >= 12);
    }

    [CollectionDefinition("perf", DisableParallelization = true)]
    public sealed class PerfCollection { }

    /// <summary>Runs alone (no parallel test classes) so the timing is meaningful.</summary>
    [Collection("perf")]
    public class PerformanceTests
    {
        private readonly ITestOutputHelper _out;
        public PerformanceTests(ITestOutputHelper o) { _out = o; }

        /// <summary>REQ-0004: the 25-unit benchmark (≈ 60 enemies, a 3-minute-class wave) RunToEnd &lt; 200 ms (Release).</summary>
        [Fact]
        public void TwentyFiveUnitWaveIsFarFasterThanRealTime()
        {
            var b = Scenarios.Fixture25(Kit.Snake("perf"), 6, boss: true);
            b.Stage.TimeLimitS = 180;
            Simulation.RunToEnd(BundleJson.Clone(b)); // warm-up (JIT)
            var times = new List<double>();
            WaveResult r = null;
            for (int i = 0; i < 5; i++)
            {
                var copy = BundleJson.Clone(b);
                var sw = Stopwatch.StartNew();
                r = Simulation.RunToEnd(copy);
                sw.Stop();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            double median = times[2];
            double waveSeconds = (r.EndTick + 1) / 20.0;
            double speedup = waveSeconds * 1000.0 / median;
            _out.WriteLine($"perf: median {median:F1} ms for {r.EndTick + 1} ticks ({waveSeconds:F1} s of game time), spawned {r.Spawned}, x{speedup:F0} real time");
            var outFile = Environment.GetEnvironmentVariable("TENSEI_PERF_OUT");
            if (!string.IsNullOrEmpty(outFile))
                File.WriteAllText(outFile, CanonicalJson.Serialize(new Dictionary<string, object>
                {
                    ["median_ms"] = Math.Round(median, 1), ["ticks"] = r.EndTick + 1, ["game_seconds"] = waveSeconds,
                    ["spawned"] = r.Spawned, ["units"] = 25, ["speedup"] = Math.Round(speedup), ["outcome"] = r.Outcome,
                }, true));
            Assert.True(r.Spawned >= 55, "benchmark too small: " + r.Spawned);
#if DEBUG
            Assert.True(median < 2000, "Debug run too slow: " + median);
#else
            Assert.True(median < 200, "RunToEnd took " + median + " ms (budget 200 ms)");
#endif
        }
    }
}
