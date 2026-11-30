namespace Tensei.Gates;

/// <summary>Names the gates need from the library (20-lua-api §3–§5, 10-game-rules §6). Built-in copy until the
/// generated registry of <c>Tensei.Library</c> (REQ-0005) is readable by tools; then the gate reads that instead.
/// Library extensions merged later are picked up from <c>docs/guides/effects-ja.md</c> if present (see Load).</summary>
public sealed class Catalogue
{
    public Dictionary<string, string> Effects { get; } = new(StringComparer.Ordinal)
    {
        ["damage"] = "ダメージ", ["dot"] = "継続ダメージ", ["heal"] = "回復", ["hot"] = "継続回復",
        ["shield"] = "シールド", ["slow"] = "スロー", ["stun"] = "スタン", ["knockback"] = "ノックバック",
        ["buff"] = "強化", ["weaken"] = "弱体", ["mark"] = "弱点", ["taunt"] = "挑発", ["cleanse"] = "浄化",
        ["hasten_revive"] = "復活を早める", ["cooldown_cut"] = "クールダウン短縮",
    };
    public Dictionary<string, string> Shapes { get; } = new(StringComparer.Ordinal)
    {
        ["circle"] = "円", ["self_circle"] = "自分中心の円", ["line"] = "直線", ["cone"] = "扇形", ["all"] = "全体",
    };
    public Dictionary<string, string> Selectors { get; } = new(StringComparer.Ordinal)
    {
        ["most_advanced"] = "いちばん進んだ敵", ["least_advanced"] = "いちばん遅れた敵", ["nearest"] = "いちばん近い",
        ["farthest"] = "いちばん遠い", ["strongest"] = "最大体力がいちばん高い敵", ["weakest"] = "体力がいちばん少ない敵",
        ["boss"] = "ボス", ["ranged"] = "遠距離の敵", ["lowest_hp_pct"] = "体力の割合がいちばん低い味方",
        ["self"] = "自分", ["all"] = "全員", ["down"] = "倒れている味方",
    };
    public HashSet<string> Triggers { get; } = new(StringComparer.Ordinal)
        { "enemy_in_range", "enemies_at_least", "boss_in_range", "ally_hurt", "always" };
    public static readonly string[] Hooks =
        { "on_wave_start", "on_attack", "on_skill", "on_hurt", "on_kill", "on_down", "on_revive", "on_timer" };
    public static readonly string[] PreviewShapes = { "circle", "self_circle", "line", "cone", "none" };

    /// <summary>Adds extension effects/selectors/shapes listed in the generated handout table rows
    /// (<c>| `name` | 日本語 | …</c>) so a merged library extension is known to the card gate.</summary>
    public static Catalogue Load(string repoRoot)
    {
        var c = new Catalogue();
        var handout = Path.Combine(repoRoot, "docs", "guides", "effects-ja.md");
        if (!File.Exists(handout)) return c;
        string? section = null;
        foreach (var raw in File.ReadLines(handout))
        {
            var line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
                section = line.Contains("効果") ? "effect" : line.Contains("標的") || line.Contains("選び") ? "selector"
                        : line.Contains("範囲") || line.Contains("形") ? "shape" : null;
            if (section == null || !line.StartsWith("| `", StringComparison.Ordinal)) continue;
            var cells = line.Split('|', StringSplitOptions.TrimEntries);
            if (cells.Length < 3) continue;
            var name = cells[1].Trim('`');
            var ja = cells[2];
            if (name.Length == 0 || ja.Length == 0) continue;
            var dict = section == "effect" ? c.Effects : section == "selector" ? c.Selectors : c.Shapes;
            dict.TryAdd(name, ja);
        }
        return c;
    }
}

/// <summary>Teacher-owned levers the gates check against (content/rules/rules.yaml; defaults = 10-game-rules §20).</summary>
public sealed class GateRules
{
    public int StatBudget { get; init; } = 20;
    public int StatMin { get; init; } = 1;
    public int StatMax { get; init; } = 10;
    public int ItemDeltaMin { get; init; } = -3;
    public int ItemDeltaMax { get; init; } = 3;
    public int ItemPositiveSumMax { get; init; } = 4;
    public int LuaSourceMaxBytes { get; init; } = 16384;
    public Dictionary<string, (int Base, int Per, int? Min)> StatFormula { get; init; } = new()
    {
        ["hp"] = (100, 50, null), ["atk"] = (5, 3, null), ["range"] = (1000, 250, null), ["speed"] = (32, -2, 8),
    };

    public static GateRules Load(string repoRoot)
    {
        var p = Path.Combine(repoRoot, "content", "rules", "rules.yaml");
        if (!File.Exists(p)) return new GateRules();
        try
        {
            var y = new YamlDotNet.RepresentationModel.YamlStream();
            using (var rd = new StringReader(File.ReadAllText(p))) y.Load(rd);
            var root = (YamlDotNet.RepresentationModel.YamlMappingNode)y.Documents[0].RootNode;
            var sim = Yaml.Map(root, "sim") ?? root;
            int I(YamlDotNet.RepresentationModel.YamlMappingNode? m, string k, int d) =>
                m != null && Yaml.Scalar(m, k) is { } v && int.TryParse(v, out var n) ? n : d;
            var caps = Yaml.Map(sim, "item_caps");
            var lua = Yaml.Map(sim, "lua");
            var r = new GateRules
            {
                StatBudget = I(sim, "stat_budget", 20), StatMin = I(sim, "stat_base_min", 1), StatMax = I(sim, "stat_base_max", 10),
                ItemDeltaMin = I(caps, "stat_delta_min", -3), ItemDeltaMax = I(caps, "stat_delta_max", 3),
                ItemPositiveSumMax = I(caps, "stat_positive_sum_max", 4), LuaSourceMaxBytes = I(lua, "source_max_bytes", 16384),
            };
            if (Yaml.Map(sim, "stat_formula") is { } f)
                foreach (var k in new[] { "hp", "atk", "range", "speed" })
                    if (Yaml.Map(f, k) is { } fm)
                        r.StatFormula[k] = (I(fm, "base", r.StatFormula[k].Base), I(fm, "per", r.StatFormula[k].Per),
                            Yaml.Scalar(fm, "min") is { } mn && int.TryParse(mn, out var mi) ? mi : r.StatFormula[k].Min);
            return r;
        }
        catch (Exception)
        {
            return new GateRules();
        }
    }
}
