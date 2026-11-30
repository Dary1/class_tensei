using System.Text.Json.Nodes;
using Tensei.Server.Infra;

namespace Tensei.Server.Services;

public sealed record Economy(int StartGold, int WinBase, int WinPerStage, int LossPctOfWin, int EquipSlots)
{
    /// <summary>10-game-rules §13: win 100 + 20(n−1); loss floor(win×0.3/10)×10. n = stage number 1…15.</summary>
    public int Reward(int stageNumber, bool win)
    {
        var w = WinBase + WinPerStage * (stageNumber - 1);
        return win ? w : w * LossPctOfWin / 100 / 10 * 10;
    }
}

/// <summary>
/// Public rules (`content/rules/rules.yaml`, read from the content mirror) and the private balance tables
/// (`private/balance/*.yaml`). The hidden cooldown table is never embedded in this source tree (spec 3.8):
/// without the private repo, production waves refuse to run.
/// </summary>
public sealed class RulesProvider(TenseiOptions opt, ContentStore content)
{
    /// <summary>The `sim:` section (RulesConfig, 30-content-format §7.2).</summary>
    public JsonObject SimRules()
    {
        var y = content.SharedYaml("content/rules/rules.yaml");
        if (y?["sim"] is JsonObject sim) return (JsonObject)sim.DeepClone();
        return (JsonObject)DefaultRules.Sim.DeepClone();
    }

    public Economy Economy()
    {
        var y = content.SharedYaml("content/rules/rules.yaml")?["economy"] as JsonObject;
        int I(string k, int d) => y?[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : d;
        return new Economy(I("start_gold", 100), I("win_base", 100), I("win_per_stage", 20), I("loss_pct", 30), I("equip_slots", 3));
    }

    /// <summary>Hidden level→seconds table (private). Null when the private repo is missing.</summary>
    public double[]? CooldownSeconds() => PrivateLevels("balance/cooldown_seconds.yaml");

    public int[]? PriceGold() => PrivateLevels("balance/price_gold.yaml")?.Select(d => (int)d).ToArray();

    public int? Price(int? level) => level is >= 1 and <= 10 && PriceGold() is { } t ? t[level.Value - 1] : null;

    /// <summary>Public test-environment cooldown (content/test/test_rules.yaml; default 6 s).</summary>
    public double TestCooldownSeconds()
    {
        var y = content.SharedYaml("content/test/test_rules.yaml");
        return y?["cooldown_seconds_all_levels"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : 6.0;
    }

    double[]? PrivateLevels(string rel)
    {
        var f = Path.Combine(opt.PrivatePath, rel);
        if (!File.Exists(f)) return null;
        var n = Yaml.ToJson(File.ReadAllText(f));
        if (n?["levels"] is not JsonArray a || a.Count != 10) throw new InvalidDataException($"{rel}: levels must have 10 entries");
        return a.Select(x => x!.GetValue<double>()).ToArray();
    }
}

/// <summary>Public default RulesConfig (10-game-rules §4, §11, §20; 30 §7.2) used until content/rules/rules.yaml exists.</summary>
public static class DefaultRules
{
    public static readonly JsonObject Sim = JsonNode.Parse("""
    {"ticks_per_second": 20, "stat_budget": 20, "stat_base_min": 1, "stat_base_max": 10,
     "stat_eff_min": 1, "stat_eff_max": 15,
     "stat_formula": {"hp": {"base": 100, "per": 50}, "atk": {"base": 5, "per": 3},
                      "range": {"base": 1000, "per": 250}, "speed": {"base": 32, "per": -2, "min": 8}},
     "revive_s": 12, "temple_hp": 20, "unit_hit_radius": 400,
     "level_scaling": {"hp_pct": 15, "atk_pct": 6},
     "enemies": {
      "grunt": {"ja": "小鬼兵", "hp": 120, "speed": 600, "range": 900, "atk": 8, "interval_s": 1.0, "def": 0, "leak": 1, "hit_radius": 250, "stops": true, "ranged": false, "boss": false, "flying": false, "splash": 0, "special": null},
      "runner": {"ja": "斥候", "hp": 70, "speed": 1200, "range": 900, "atk": 5, "interval_s": 0.8, "def": 0, "leak": 1, "hit_radius": 200, "stops": false, "ranged": false, "boss": false, "flying": false, "splash": 0, "special": null},
      "brute": {"ja": "重装兵", "hp": 420, "speed": 400, "range": 1000, "atk": 18, "interval_s": 1.5, "def": 30, "leak": 2, "hit_radius": 350, "stops": true, "ranged": false, "boss": false, "flying": false, "splash": 0, "special": null},
      "archer": {"ja": "弓兵", "hp": 90, "speed": 600, "range": 3500, "atk": 10, "interval_s": 1.5, "def": 0, "leak": 1, "hit_radius": 250, "stops": true, "ranged": true, "boss": false, "flying": false, "splash": 0, "special": null},
      "mage": {"ja": "魔導士", "hp": 110, "speed": 500, "range": 3000, "atk": 12, "interval_s": 2.0, "def": 0, "leak": 1, "hit_radius": 250, "stops": true, "ranged": true, "boss": false, "flying": false, "splash": 1000, "special": null},
      "shaman": {"ja": "祈祷師", "hp": 100, "speed": 500, "range": 2500, "atk": 0, "interval_s": 3.0, "def": 0, "leak": 1, "hit_radius": 250, "stops": true, "ranged": true, "boss": false, "flying": false, "splash": 0, "special": {"kind": "heal_pulse", "every_s": 3, "radius": 2000, "amount": 15}},
      "flyer": {"ja": "飛竜の子", "hp": 80, "speed": 900, "range": 900, "atk": 6, "interval_s": 1.0, "def": 0, "leak": 1, "hit_radius": 250, "stops": false, "ranged": false, "boss": false, "flying": true, "splash": 0, "special": null},
      "boss_gate": {"ja": "門番", "hp": 4000, "speed": 300, "range": 1200, "atk": 45, "interval_s": 2.0, "def": 20, "leak": 10, "hit_radius": 600, "stops": false, "ranged": false, "boss": true, "flying": false, "splash": 0, "special": {"kind": "stun_pulse", "every_s": 10, "radius": 1500, "sec": 1.5}},
      "boss_dragon": {"ja": "黒竜", "hp": 7000, "speed": 350, "range": 4000, "atk": 30, "interval_s": 2.5, "def": 10, "leak": 10, "hit_radius": 700, "stops": false, "ranged": true, "boss": true, "flying": false, "splash": 1500, "special": null},
      "boss_lord": {"ja": "魔王", "hp": 12000, "speed": 300, "range": 2500, "atk": 50, "interval_s": 2.0, "def": 25, "leak": 20, "hit_radius": 700, "stops": false, "ranged": false, "boss": true, "flying": false, "splash": 0, "special": {"kind": "summon", "every_s": 15, "enemy": "grunt", "count": 4}}
     },
     "lua": {"instr_limit": 100000, "calls_limit": 64, "targets_limit": 200, "after_limit": 8,
             "log_limit": 3, "log_chars": 40, "source_max_bytes": 16384},
     "item_caps": {"stat_delta_min": -3, "stat_delta_max": 3, "stat_positive_sum_max": 4}, "equip_slots": 3}
    """)!.AsObject();
}
