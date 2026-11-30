using Tensei.Core;

namespace Tensei.StageGen;

/// <summary>Wave script generator (70-stage-pipeline §3 "Waves"): group templates filled from the act's archetype pool;
/// the structure is fixed by the seed, the difficulty knob D scales counts (and boss level) — the balance search tunes D.</summary>
public static class WaveGen
{
    public static readonly string[][] Pools =
    {
        new[] { "grunt", "runner", "archer", "brute" },
        new[] { "grunt", "runner", "archer", "brute", "mage", "shaman" },
        new[] { "grunt", "runner", "archer", "brute", "mage", "shaman", "flyer" },
    };
    public static readonly string[] Bosses = { "boss_gate", "boss_dragon", "boss_lord" };
    static readonly Dictionary<string, (int Count, decimal Interval)> Base = new()
    {
        ["grunt"] = (8, 1.2m), ["runner"] = (6, 0.8m), ["archer"] = (3, 1.6m), ["brute"] = (2, 2.5m),
        ["mage"] = (3, 2.0m), ["shaman"] = (2, 2.5m), ["flyer"] = (4, 1.2m),
    };
    static readonly string[] Templates = { "intro", "mix", "rush", "elite", "ranged_screen" };

    public sealed record Plan(List<(string Template, string Enemy, int BaseCount, decimal Interval, string Lane)> Groups, int Level, string? Boss);

    /// <summary>Seeded structure (independent of D).</summary>
    public static Plan MakePlan(Pcg32 rng, int act, int index, bool wall, int lanes)
    {
        var pool = Pools[act - 1];
        int stageNo = (act - 1) * 5 + index;
        int level = 1 + (stageNo - 1) / 2;                // 1-1 → 1 … 3-5 → 8
        int groups = 3 + index + (wall ? 1 : 0);
        var list = new List<(string, string, int, decimal, string)>();
        for (int g = 0; g < groups; g++)
        {
            var tpl = g == 0 ? "intro" : Templates[rng.Range(1, Templates.Length)];
            string enemy = tpl switch
            {
                "intro" => "grunt",
                "rush" => rng.Chance(60) ? "runner" : "grunt",
                "elite" => "brute",
                "ranged_screen" => pool.Contains("mage") && rng.Chance(40) ? "mage" : "archer",
                _ => pool[rng.Range(0, pool.Length)],
            };
            if (act == 3 && g == groups - 2 && !list.Any(x => x.Item2 == "flyer")) enemy = "flyer";
            if (act >= 2 && g == groups - 1 && !list.Any(x => x.Item2 == "shaman") && rng.Chance(50)) enemy = "shaman";
            var (cnt, iv) = Base[enemy];
            string lane = lanes == 1 ? "A" : rng.Chance(60) ? "alternate" : ((char)('A' + (g % lanes))).ToString();
            list.Add((tpl, enemy, cnt, iv, lane));
        }
        return new Plan(list, level, wall ? Bosses[act - 1] : null);
    }

    /// <summary>Concrete groups for difficulty D (0.2…8).</summary>
    public static List<SpawnGroup> Groups(Plan p, decimal d)
    {
        var res = new List<SpawnGroup>();
        decimal at = 2.0m;
        for (int g = 0; g < p.Groups.Count; g++)
        {
            var (_, enemy, bc, iv, lane) = p.Groups[g];
            decimal raw = bc * d * (1 + 0.12m * g);
            int count = Math.Clamp((int)Math.Round(raw, MidpointRounding.AwayFromZero), 1, 60);
            // REQ-0015: a group holds at most 60 enemies (stage schema); beyond that D raises the group's level instead
            // (+15 % HP per level, 10-game-rules §11), so the difficulty stays monotone in D.
            int level = raw <= 60m ? p.Level
                : Math.Min(20, p.Level + (int)Math.Round((raw / 60m - 1m) / 0.15m, MidpointRounding.AwayFromZero));
            res.Add(new SpawnGroup { AtS = at, Enemy = enemy, Count = count, IntervalS = iv, Lane = lane, Level = level });
            at = Math.Min(470m, at + decimal.Round(count * iv * 0.6m, 1) + 5m);
        }
        if (p.Boss != null)
        {
            // The act boss is already the wall's main threat (10-game-rules §11): its level follows D alone.
            int bl = Math.Clamp(1 + (int)Math.Round((d - 1m) * 4m, MidpointRounding.AwayFromZero), 1, 20);
            res.Add(new SpawnGroup { AtS = Math.Min(480m, at + 4m), Enemy = p.Boss, Count = 1, IntervalS = 1m, Lane = "A", Level = bl });
        }
        return res;
    }

    /// <summary>Generator heuristic only (70 §3): hp_eff × (1 + dps_eff/10) / 100, +50 % ranged, ×3 boss.</summary>
    public static double Threat(IEnumerable<SpawnGroup> groups, RulesConfig rules)
    {
        double sum = 0;
        foreach (var g in groups)
        {
            if (!rules.Enemies.TryGetValue(g.Enemy, out var e)) continue;
            double hp = e.Hp * (100 + rules.LevelScaling.HpPct * (g.Level - 1)) / 100.0;
            double atk = e.Atk * (100 + rules.LevelScaling.AtkPct * (g.Level - 1)) / 100.0;
            double dps = (double)(e.IntervalS > 0 ? atk / (double)e.IntervalS : 0);
            double t = hp * (1 + dps / 10) / 100 * (e.Ranged ? 1.5 : 1) * (e.Boss ? 3 : 1);
            sum += t * g.Count;
        }
        return sum;
    }
}
