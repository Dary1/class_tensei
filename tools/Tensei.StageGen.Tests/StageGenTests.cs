using Tensei.Content;
using Tensei.StageGen;
using Xunit;

namespace Tensei.StageGen.Tests;

public class StageGenTests
{
    static string Root
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "tools", "Tensei.StageGen", "demo-config.yaml"))) d = d.Parent;
            return d!.FullName;
        }
    }

    [Fact]
    public void Pcg32MatchesReferenceSequence()
    {
        // pcg32_srandom(42, 54) from the PCG reference implementation (pcg32-demo)
        var r = new Pcg32(42, 54);
        Assert.Equal(new uint[] { 0xa15c02b7, 0x7b47f409, 0xba1d3330, 0x83d2f293, 0xbfa4784b, 0xcbed606e },
                     Enumerable.Range(0, 6).Select(_ => r.Next()).ToArray());
    }

    [Fact]
    public void RangeStaysInBounds()
    {
        var r = new Pcg32(7, 1);
        for (int i = 0; i < 10000; i++) Assert.InRange(r.Range(3, 15), 3, 14);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 5)]
    [InlineData(2, 3)]
    [InlineData(3, 4)]
    public void EveryGeneratedMapPassesStructuralValidators(int act, int index)
    {
        var rules = Tensei.Core.RulesConfig.CreateDefault();
        int made = 0;
        for (int seed = 0; seed < 60; seed++)
        {
            var reasons = new Dictionary<string, int>();
            var m = MapGen.Generate(new Pcg32((ulong)seed, (ulong)(act * 10 + index)), act, index, -1, reasons);
            if (m == null) continue;
            made++;
            Assert.Null(Validators.V2Geometry(m));
            Assert.Null(Validators.V3Vision(m));
            Assert.Null(Validators.V4Playability(m));
            int lanes = act == 1 ? 1 : act == 2 ? (index >= 2 ? 2 : 1) : (index >= 4 ? 3 : 2);
            Assert.Equal(lanes, m.Lanes.Count);
            Assert.InRange(m.Lanes[0].Count, 35, 60);
            Assert.True(MapGen.LongestStraight(m.Lanes[0]) >= 5);
            Assert.True(MapGen.HasPocket(m));
            var stage = new Tensei.Core.StageSpec
            {
                Id = $"{act}-{index}", Act = act, Index = index, Wall = index == 5, Name = "テスト", Theme = "forest", Map = m.ToStageMap(),
            };
            var plan = WaveGen.MakePlan(new Pcg32((ulong)seed, 3), act, index, index == 5, m.Lanes.Count);
            stage.Groups = WaveGen.Groups(plan, 1m);
            Assert.Null(Validators.V1Schema(stage, rules));
        }
        Assert.True(made >= 55, $"only {made}/60 seeds produced a map");
    }

    [Fact]
    public void DemoConfigIsByteIdenticalAcrossRuns()
    {
        var cfgPath = Path.Combine(Root, "tools", "Tensei.StageGen", "demo-config.yaml");
        string RunOnce()
        {
            var outDir = Path.Combine(Path.GetTempPath(), "ct-demo-" + Guid.NewGuid().ToString("N")[..8]);
            int code = Program.Main(new[] { "generate", "--config", cfgPath, "--out", outDir });
            var text = string.Join("\n---\n", Directory.GetFiles(outDir, "*.yaml").OrderBy(x => x, StringComparer.Ordinal).Select(File.ReadAllText));
            text += "\nexit=" + code + "\n" + string.Join("\n---\n", Directory.GetFiles(Path.Combine(outDir, "reports"))
                .OrderBy(x => x, StringComparer.Ordinal).Select(File.ReadAllText));
            Directory.Delete(outDir, true);
            return text;
        }
        var a = RunOnce();
        var b = RunOnce();
        Assert.Equal(a, b);
        Assert.Contains("1-5", a);     // the wall stage was generated (reports always; YAML when a candidate passed)
    }
}

public class ClassValidatorTests
{
    static string Root
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "tools", "Tensei.StageGen", "demo-config.yaml"))) d = d.Parent;
            return d!.FullName;
        }
    }

    static readonly int[] Cd = { 2, 4, 6, 8, 10, 12, 14, 16, 18, 20 };   // public dev table, not production
    static readonly int[] Price = { 40, 70, 100, 140, 190, 250, 320, 400, 490, 600 };

    static ClassModel Model(ClassState? st = null) => ClassModel.Load(Path.Combine(Root, "content"),
        Path.Combine(Root, "tests", "fixtures", "class25", "roster.yaml"), Cd, Price, st ?? new ClassState());

    [Fact]
    public void GoldScheduleFollowsTheRules()
    {
        Assert.Equal(100, ClassModel.GoldBefore(1, 0));
        Assert.Equal(1220, ClassModel.GoldBefore(8, 0));            // 100 + 100 + 120 + … + 220
        Assert.Equal(30, ClassModel.Loss(1));
        Assert.Equal(110, ClassModel.Loss(15));
        Assert.Equal(1220 + 3 * 70, ClassModel.GoldBefore(8, 3));  // three losses on 2-3 (win 240 → loss 70)
    }

    [Fact]
    public void ThoughtfulStudentsEquipOnlyWhatFitsTheirRoleAndWhatTheyCanAfford()
    {
        var m = Model();
        Assert.Equal(25, m.Units.Count);
        foreach (int gold in new[] { 100, 320, 1220 })
        {
            var r = m.At(gold, thoughtful: true, "class");
            foreach (var u in r.Units)
            {
                Assert.True(u.Equipped.Count <= 3);
                Assert.True(u.Equipped.Sum(e => m.PriceGold[e]) <= gold, $"{u.Id} spent more than {gold}");
                foreach (var e in u.Equipped)
                    Assert.True(ClassModel.Fit(r.Roles[u.Id], m.Catalogue.First(i => i.Id == e).Stats) > 0, $"{u.Id} equips {e}");
            }
            Assert.All(r.Units.SelectMany(u => u.Equipped), e => Assert.Contains(r.Items, i => i.Id == e));
        }
        Assert.Contains(m.At(1220, true, "class").Units, u => u.Equipped.Count == 3);
        var careless = m.At(1220, thoughtful: false, "careless");
        Assert.All(careless.Units, u => Assert.Equal(u.Equipped.OrderBy(x => x, StringComparer.Ordinal), u.Equipped));
    }

    [Fact]
    public void VotedLevelsComeFromTheClassState()
    {
        var m = Model(new ClassState { CooldownLevels = new() { ["default"] = 5, ["eita"] = 9 } });
        Assert.Equal(Cd[8] * 20, m.Units.First(u => u.Id == "eita").Skill.CooldownTicks);
        Assert.Equal(Cd[4] * 20, m.Units.First(u => u.Id == "akane").Skill.CooldownTicks);
    }

    /// <summary>Teacher lever (guide §12): regenerating the remaining stages mid-term keeps every stage already presented
    /// byte-identical (and its manifest line), regenerates only the requested ones, reproducibly.</summary>
    [Fact]
    public void MidSeasonRegenerationKeepsPlayedStagesAndIsReproducible()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ct-midterm-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, "pipeline"));
        var cfg = Path.Combine(dir, "pipeline", "config.yaml");
        File.WriteAllText(cfg, $@"schema: 1
season: mid
generator_version: 1.0.0
master_seed: 5150
candidates_per_stage: 4
max_tune_iterations: 4
class_curve: {{ ""1-1"": [0.0, 0.6], ""1-2"": [0.0, 1.0] }}
threads: 2
reference_rosters: [fixture25]
cooldown_seconds_inline: [{string.Join(", ", Cd)}]
price_gold_inline: [{string.Join(", ", Price)}]
class_validator: true
class_state: class_state.yaml
plausible_strategies: [greedy_coverage, perturbed_greedy]
perturb_variants: 1
careless_runs: 2
content_root: {Path.Combine(Root, "content")}
roster: {Path.Combine(Root, "tests", "fixtures", "class25", "roster.yaml")}
stages: [""1-1"", ""1-2""]
");
        File.WriteAllText(Path.Combine(dir, "pipeline", "class_state.yaml"), "schema: 1\nsource: test\ncooldown_levels: { default: 5 }\n");
        var outDir = Path.Combine(dir, "stages", "mid");
        Program.Main(new[] { "generate", "--config", cfg, "--out", outDir });
        Assert.True(File.Exists(Path.Combine(outDir, "1-1.yaml")), "1-1 was generated");
        var first = File.ReadAllText(Path.Combine(outDir, "1-1.yaml"));
        var line11 = File.ReadAllLines(Path.Combine(outDir, "manifest.yaml")).First(l => l.Contains("\"1-1\""));

        // mid-term: the real class voted every cooldown to level 9 → regenerate only 1-2
        File.WriteAllText(Path.Combine(dir, "pipeline", "class_state.yaml"),
            "schema: 1\nsource: server-export\ncurrent_stage: \"1-1\"\ngold_now: 100\ncooldown_levels: { default: 9 }\n");
        string Regen()
        {
            Program.Main(new[] { "generate", "--config", cfg, "--out", outDir, "--stages", "1-2" });
            return File.ReadAllText(Path.Combine(outDir, "reports", "1-2.json"));
        }
        var a = Regen();
        var b = Regen();
        Assert.Equal(a, b);
        Assert.Equal(first, File.ReadAllText(Path.Combine(outDir, "1-1.yaml")));
        var man = File.ReadAllLines(Path.Combine(outDir, "manifest.yaml"));
        Assert.Contains(line11, man);
        Assert.Contains("\"class\"", a);
        Directory.Delete(dir, true);
    }
}
