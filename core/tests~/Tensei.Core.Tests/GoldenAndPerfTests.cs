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
        /// <summary>WaveResult.TextDigest (REQ-0030): the log and error texts; also checked on the Unity player.</summary>
        [JsonProperty("text_digest", NullValueHandling = NullValueHandling.Ignore)] public string TextDigest { get; set; }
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
            Name = name, Outcome = r.Outcome, TempleHp = r.TempleHp, EndTick = r.EndTick, FinalHash = r.FinalHash, Checkpoints = r.Checkpoints, TextDigest = r.TextDigest(),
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
            if (!string.IsNullOrEmpty(exp.TextDigest)) Assert.Equal(exp.TextDigest, r.TextDigest());
        }

        [Fact]
        public void AtLeastTwelveGoldenBundlesExist() => Assert.True(Files().Count() >= 12);
    }

    /// <summary>Deterministic properties of the 25-unit benchmark wave (gate-safe, REQ-0029): it is the size the perf
    /// step measures, and its managed allocation — exact per thread and independent of CPU load — stays within budget.</summary>
    public class BenchmarkWaveTests
    {
        /// <summary>The benchmark of <see cref="PerformanceTests"/> (REQ-0004): 25 units, a 3-minute wave with a boss.</summary>
        public static SimBundle Benchmark()
        {
            var b = Scenarios.Fixture25(Kit.Snake("perf"), 6, boss: true);
            b.Stage.TimeLimitS = 180;
            return b;
        }

        /// <summary>4x the measured allocation of one benchmark wave (.NET 8, 2026-12-04; see the test output).</summary>
        public const long WaveAllocBudgetBytes = BenchmarkAllocBytes * 4;
        public const long BenchmarkAllocBytes = 1_067_000L;

        [Fact]
        public void TwentyFiveUnitBenchmarkIsRepresentativeAndAllocatesWithinBudget()
        {
            var b = Benchmark();
            Simulation.RunToEnd(BundleJson.Clone(b)); // warm-up (JIT, static tables)
            var copy = BundleJson.Clone(b);
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            var r = Simulation.RunToEnd(copy);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - a0;
            Assert.True(r.Spawned >= 55, "benchmark too small: " + r.Spawned);
            Assert.True(r.EndTick + 1 >= 20 * 60, "benchmark too short: " + (r.EndTick + 1) + " ticks");
            Assert.True(bytes <= WaveAllocBudgetBytes, "the benchmark wave allocates " + bytes / 1024 + " KB (budget " + WaveAllocBudgetBytes / 1024 + " KB)");
        }
    }

    [CollectionDefinition("perf", DisableParallelization = true)]
    public sealed class PerfCollection { }

    /// <summary>Category <c>Perf</c> (REQ-0029): NOT part of any gate (student PR, main-ci, the dotnet-test step). Runs in the
    /// test_all step <c>perf</c> (tools/perf/core_perf.sh), alone, which publishes the absolute numbers to the dashboard as
    /// a trend (suite <c>core-perf</c>) and fails only far below the product need.</summary>
    [Trait("Category", "Perf")]
    [Collection("perf")]
    public class PerformanceTests
    {
        private readonly ITestOutputHelper _out;
        public PerformanceTests(ITestOutputHelper o) { _out = o; }

        /// <summary>Floor (Release): a 3-minute wave in at most 1.8 s — the class of "the cabinet verifies the wave in about a
        /// second before playing it" (50-unity-client). Measured ~1 400x on the server (2026-12-04), ~10x above the floor
        /// even on one third of a core. The measured speed itself is the trend on the dashboard.</summary>
        public const double MinSpeedup = 100;

        /// <summary>REQ-0004 benchmark: the 25-unit wave (≈ 60 enemies, 3 minutes of game time), fastest of 5 runs after a
        /// warm-up (interference only adds time).</summary>
        [Fact]
        public void TwentyFiveUnitWaveIsFarFasterThanRealTime()
        {
            var b = BenchmarkWaveTests.Benchmark();
            Simulation.RunToEnd(BundleJson.Clone(b)); // warm-up (JIT)
            var times = new List<double>();
            WaveResult r = null;
            for (int i = 0; i < 5; i++)
            {
                var copy = BundleJson.Clone(b);
                GC.Collect(); GC.WaitForPendingFinalizers();
                var sw = Stopwatch.StartNew(); // timing-ok: Category=Perf (perf step + dashboard trend), floor 14x below normal
                r = Simulation.RunToEnd(copy);
                sw.Stop();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            double best = times[0], median = times[2];
            double waveSeconds = (r.EndTick + 1) / 20.0;
            double speedup = waveSeconds * 1000.0 / best;
            _out.WriteLine($"perf: best {best:F1} ms, median {median:F1} ms for {r.EndTick + 1} ticks ({waveSeconds:F1} s of game time), spawned {r.Spawned}, x{speedup:F0} real time");
            var outFile = Environment.GetEnvironmentVariable("TENSEI_PERF_OUT");
            if (!string.IsNullOrEmpty(outFile))
                File.WriteAllText(outFile, CanonicalJson.Serialize(new Dictionary<string, object>
                {
                    ["best_ms"] = Math.Round(best, 1), ["median_ms"] = Math.Round(median, 1), ["ticks"] = r.EndTick + 1, ["game_seconds"] = waveSeconds,
                    ["spawned"] = r.Spawned, ["units"] = 25, ["speedup"] = Math.Round(speedup), ["outcome"] = r.Outcome,
                }, true));
#if DEBUG
            Assert.True(speedup >= MinSpeedup / 10, $"Debug run: x{speedup:F0} real time (floor x{MinSpeedup / 10:F0})");
#else
            Assert.True(speedup >= MinSpeedup, $"a 3-minute wave took {best:F0} ms: x{speedup:F0} real time (floor x{MinSpeedup:F0}; ~x1400 expected)");
#endif
        }
    }
}
