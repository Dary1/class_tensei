using System.Collections.Concurrent;
using Tensei.Core;

namespace Tensei.StageGen;

public sealed record RunResult(string Roster, string Strategy, int Variant, string Outcome, int TempleHp, int EndTick,
                               int Leaked, int LuaErrors, bool TimedOut, string Hash);

public sealed class BalanceReport
{
    public decimal D { get; set; }
    public double W { get; set; }
    public List<RunResult> Runs { get; set; } = new();
    public Dictionary<string, double> WinRateByRoster { get; set; } = new();
    public Dictionary<string, double> WinRateByStrategy { get; set; } = new();
    public int Exceptions { get; set; }
    public double MedianTempleHpOnWins { get; set; }
    public double MedianDurationS { get; set; }
}

/// <summary>Balance simulation (70-stage-pipeline §4): every reference roster × placement strategy runs the real engine
/// headless (`Simulation.RunToEnd`); W = win rate over all runs.</summary>
public static class Balance
{
    /// <summary>A fresh bundle per run (JSON round trip): parallel runs never share mutable spec objects.</summary>
    public static SimBundle Bundle(StageSpec stage, RulesConfig rules, Roster roster, List<Placement> placements) =>
        BundleJson.Parse(BundleJson.Write(new SimBundle
        {
            Mode = "prod", WaveId = 0, Rules = rules, Stage = stage,
            Units = roster.Units, Items = roster.Items, Placements = placements,
        }));

    public static BalanceReport Evaluate(StageSpec stage, MapCandidate map, RulesConfig rules, IReadOnlyList<Roster> rosters,
                                         IReadOnlyList<string> strategies, int randomVariants, ulong seed, int threads)
    {
        var jobs = new List<(Roster R, string S, int V)>();
        foreach (var r in rosters)
            foreach (var s in strategies)
                if (Seeded(s)) for (int v = 0; v < randomVariants; v++) jobs.Add((r, s, v));
                else jobs.Add((r, s, 0));
        var results = new RunResult[jobs.Count];
        int exceptions = 0;
        int limitTicks = TimeLimitTicks(stage);
        Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) }, i =>
        {
            var (r, s, v) = jobs[i];
            var rng = Seeded(s) ? new Pcg32(seed ^ (ulong)(v * 7919 + 1), (ulong)r.Name.Length) : null;
            try
            {
                var pl = PlacementStrategies.Place(s, map, r, rng);
                var res = Simulation.RunToEnd(Bundle(stage, rules, r, pl));
                results[i] = new RunResult(r.Name, s, v, res.Outcome, res.TempleHp, res.EndTick, res.Leaked,
                    res.Units.Sum(u => u.LuaErrors), res.EndTick >= limitTicks, res.FinalHash);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref exceptions);
                results[i] = new RunResult(r.Name, s, v, "error", 0, 0, 0, 0, false, "");
            }
        });
        var rep = new BalanceReport { Runs = results.ToList(), Exceptions = exceptions };
        rep.W = results.Count(x => x.Outcome == "win") / (double)results.Length;
        foreach (var g in results.GroupBy(x => x.Roster)) rep.WinRateByRoster[g.Key] = g.Count(x => x.Outcome == "win") / (double)g.Count();
        foreach (var g in results.GroupBy(x => x.Strategy)) rep.WinRateByStrategy[g.Key] = g.Count(x => x.Outcome == "win") / (double)g.Count();
        var wins = results.Where(x => x.Outcome == "win").Select(x => (double)x.TempleHp).OrderBy(x => x).ToList();
        rep.MedianTempleHpOnWins = wins.Count == 0 ? 0 : wins[wins.Count / 2];
        var dur = results.Select(x => x.EndTick / 20.0).OrderBy(x => x).ToList();
        rep.MedianDurationS = dur.Count == 0 ? 0 : dur[dur.Count / 2];
        return rep;
    }

    public static bool Seeded(string strategy) => strategy is "random_valid" or "perturbed_greedy" or "perturbed_front";

    public static int TimeLimitTicks(StageSpec s)
    {
        if (s.TimeLimitS is { } t) return (int)(t * 20);
        decimal last = 0;
        foreach (var g in s.Groups) last = Math.Max(last, g.AtS + g.IntervalS * (g.Count - 1));
        return (int)(Math.Min(600m, last + 120m) * 20);
    }

    /// <summary>V5: the same bundle three times gives the same final hash.</summary>
    public static string? V5Determinism(StageSpec stage, MapCandidate map, RulesConfig rules, Roster roster)
    {
        var pl = PlacementStrategies.Place("greedy_coverage", map, roster, null);
        var b = Bundle(stage, rules, roster, pl);
        var json = BundleJson.Write(b);
        var h = new ConcurrentBag<string>();
        for (int i = 0; i < 3; i++) h.Add(Simulation.RunToEnd(BundleJson.Parse(json)).FinalHash);
        return h.Distinct().Count() == 1 ? null : "V5:nondeterministic";
    }

    /// <summary>V6: no exception, no Lua error from reference content, time limit hit in ≤ 50 % of the runs.</summary>
    public static string? V6Health(BalanceReport r)
    {
        if (r.Exceptions > 0) return "V6:exception";
        if (r.Runs.Any(x => x.LuaErrors > 0)) return "V6:lua_error";
        if (r.Runs.Count(x => x.TimedOut) * 2 > r.Runs.Count) return "V6:time_limit";
        return null;
    }
}
