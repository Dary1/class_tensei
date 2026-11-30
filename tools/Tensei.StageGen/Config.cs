using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Tensei.StageGen;

/// <summary>pipeline/config.yaml (70-stage-pipeline §2). Paths are relative to the config file's directory.</summary>
public sealed class PipelineConfig
{
    public int Schema { get; set; } = 1;
    public string Season { get; set; } = "demo";
    public string GeneratorVersion { get; set; } = "1.0.0";
    public ulong MasterSeed { get; set; } = 1;
    public int CandidatesPerStage { get; set; } = 4;
    public int MaxTuneIterations { get; set; } = 6;
    public Dictionary<int, string> Themes { get; set; } = new() { [1] = "forest", [2] = "snow", [3] = "castle" };
    public List<string> ReferenceRosters { get; set; } = new() { "fixture25", "balanced25", "weak25" };
    public List<string> PlacementStrategies { get; set; } = new() { "greedy_coverage", "front_tank", "corner_cluster", "spread_even", "random_valid" };
    public int RandomPlacements { get; set; } = 4;
    public int Threads { get; set; } = 4;
    /// <summary>Hidden level→seconds table (private balance/cooldown_seconds.yaml) — relative path or inline.</summary>
    public string CooldownTable { get; set; } = "../balance/cooldown_seconds.yaml";
    public List<int>? CooldownSecondsInline { get; set; }
    /// <summary>REQ-0015: validate and tune against the class model (V9) instead of the allowance rosters.</summary>
    public bool ClassValidator { get; set; }
    /// <summary>Voted levels of the class (private `pipeline/class_state.yaml`); missing → defaults (level 5).</summary>
    public string? ClassState { get; set; }
    /// <summary>Price table (private `balance/price_gold.yaml`) or inline (public, also shown in the shop by design).</summary>
    public string? PriceTable { get; set; }
    public List<int>? PriceGoldInline { get; set; }
    public List<string> PlausibleStrategies { get; set; } = new() { "greedy_coverage", "front_tank", "corner_cluster", "spread_even", "perturbed_greedy", "perturbed_front" };
    public int PerturbVariants { get; set; } = 4;
    public int CarelessRuns { get; set; } = 8;
    /// <summary>Expected school days for the whole season (spec 1.3: one term ≈ 6–10 school weeks incl. retries).</summary>
    public List<double> SeasonDays { get; set; } = new() { 30, 50 };
    public Dictionary<string, List<double>> ClassCurve { get; set; } = DefaultClassCurve();

    /// <summary>REQ-0015 difficulty curve: band of the win rate of the class model's plausible placements (thoughtful items,
    /// gold reachable without losses). Expected attempts ≈ 1 / W.</summary>
    public static Dictionary<string, List<double>> DefaultClassCurve() => new()
    {
        ["1-1"] = new() { 0.80, 1.0 }, ["1-2"] = new() { 0.65, 0.90 }, ["1-3"] = new() { 0.55, 0.80 }, ["1-4"] = new() { 0.45, 0.70 },
        ["1-5"] = new() { 0.25, 0.40 }, ["2-1"] = new() { 0.45, 0.70 }, ["2-2"] = new() { 0.40, 0.65 }, ["2-3"] = new() { 0.35, 0.60 },
        ["2-4"] = new() { 0.30, 0.55 }, ["2-5"] = new() { 0.20, 0.35 }, ["3-1"] = new() { 0.40, 0.65 }, ["3-2"] = new() { 0.35, 0.60 },
        ["3-3"] = new() { 0.30, 0.55 }, ["3-4"] = new() { 0.25, 0.50 }, ["3-5"] = new() { 0.15, 0.30 },
    };
    public (double Lo, double Hi) ClassBand(string id) => ClassCurve.TryGetValue(id, out var b) ? (b[0], b[1]) : (0.4, 0.7);

    public List<int> PriceGold()
    {
        if (PriceGoldInline is { Count: 10 }) return PriceGoldInline;
        if (PriceTable == null) return new List<int> { 40, 70, 100, 140, 190, 250, 320, 400, 490, 600 };
        var y = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).IgnoreUnmatchedProperties().Build()
            .Deserialize<LevelTable>(File.ReadAllText(Resolve(PriceTable)));
        if (y?.Levels is not { Count: 10 }) throw new InvalidDataException("price table needs 10 levels");
        return y.Levels;
    }

    public int GoldPerPoint { get; set; } = 250;
    public int MaxPointsPerUnit { get; set; } = 6;
    /// <summary>Win-rate band per stage id ("1-1": [0.95, 1.0]) — 70 §5.</summary>
    public Dictionary<string, List<double>> Curve { get; set; } = DefaultCurve();
    /// <summary>Content root (repo `content/`) relative to the config file, or absolute.</summary>
    public string ContentRoot { get; set; } = "";
    public string Roster { get; set; } = "";
    public List<string>? Stages { get; set; }

    public static Dictionary<string, List<double>> DefaultCurve() => new()
    {
        ["1-1"] = new() { 0.95, 1.0 }, ["1-2"] = new() { 0.88, 0.95 }, ["1-3"] = new() { 0.80, 0.90 }, ["1-4"] = new() { 0.70, 0.85 },
        ["1-5"] = new() { 0.45, 0.60 }, ["2-1"] = new() { 0.80, 0.90 }, ["2-2"] = new() { 0.75, 0.85 }, ["2-3"] = new() { 0.70, 0.80 },
        ["2-4"] = new() { 0.60, 0.75 }, ["2-5"] = new() { 0.35, 0.50 }, ["3-1"] = new() { 0.70, 0.80 }, ["3-2"] = new() { 0.65, 0.75 },
        ["3-3"] = new() { 0.55, 0.70 }, ["3-4"] = new() { 0.50, 0.65 }, ["3-5"] = new() { 0.25, 0.40 },
    };

    public static readonly string[] AllStages =
        { "1-1", "1-2", "1-3", "1-4", "1-5", "2-1", "2-2", "2-3", "2-4", "2-5", "3-1", "3-2", "3-3", "3-4", "3-5" };

    public string Dir { get; private set; } = ".";

    public static PipelineConfig Load(string path)
    {
        var d = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).IgnoreUnmatchedProperties().Build();
        var c = d.Deserialize<PipelineConfig>(File.ReadAllText(path)) ?? new PipelineConfig();
        c.Dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return c;
    }

    public string Resolve(string p) => Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(Dir, p));

    public List<int> CooldownSeconds()
    {
        if (CooldownSecondsInline is { Count: 10 }) return CooldownSecondsInline;
        var y = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).IgnoreUnmatchedProperties().Build()
            .Deserialize<LevelTable>(File.ReadAllText(Resolve(CooldownTable)));
        if (y?.Levels is not { Count: 10 }) throw new InvalidDataException("cooldown table needs 10 levels");
        return y.Levels;
    }

    public sealed class LevelTable { public int Schema { get; set; } public List<int>? Levels { get; set; } }

    public (double Lo, double Hi) Band(string id) => Curve.TryGetValue(id, out var b) ? (b[0], b[1]) : (0.5, 0.8);
}
