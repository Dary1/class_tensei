using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Tensei.Content;
using Tensei.Core;

namespace Tensei.StageGen;

/// <summary>
/// tensei-stagegen generate --config pipeline/config.yaml [--out DIR] [--stages 1-1,1-5] [--commit]
/// tensei-stagegen explore  --config … --count 300 --out report.json      (many candidates: validity + difficulty)
/// tensei-stagegen validate --config … [--dir stages/&lt;season&gt;]           (V1–V8 on stored stages, no rewrite)
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0) { Console.Error.WriteLine("usage: tensei-stagegen generate|explore|validate --config FILE …"); return 2; }
        var opt = new Dictionary<string, string>();
        for (int i = 1; i < args.Length; i++)
            if (args[i].StartsWith("--", StringComparison.Ordinal))
                opt[args[i][2..]] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
        var cfg = PipelineConfig.Load(opt["config"]);
        var ctx = Context.Create(cfg);
        return args[0] switch
        {
            "generate" => Generate(ctx, opt),
            "explore" => Explore(ctx, opt),
            "validate" => Validate(ctx, opt),
            "evidence" => Evidence(ctx, opt),
            "crosscheck" => Crosscheck.Command(ctx, opt),
            "place" => PlaceCommand(ctx, opt),
            _ => 2,
        };
    }

    public sealed class Context
    {
        public PipelineConfig Cfg = null!;
        public RulesConfig Rules = null!;
        public string ContentRoot = "";
        public string RosterYaml = "";
        public List<int> Cooldown = new();
        public ClassModel? Class;
        /// <summary>Day-1 positions of the absent students (class greedy layout on stage 1-1), set once 1-1 is known.</summary>
        public Dictionary<string, Placement> Pins = new();

        public void SetPins(MapCandidate first)
        {
            if (Class == null || Class.State.NoShopping.Count == 0) return;
            var day1 = PlacementStrategies.Place("greedy_coverage", first, ClassRoster(1, 0, true), null);
            Pins = day1.Where(p => Class.State.NoShopping.Contains(p.Unit)).ToDictionary(p => p.Unit, p => p);
            lock (classCache) classCache.Clear();
        }
        readonly Dictionary<(string, int), Roster> cache = new();
        readonly Dictionary<(int, int, bool), Roster> classCache = new();

        /// <summary>The class model's roster before attempt (losses + 1) of stage n (REQ-0015 V9).</summary>
        public Roster ClassRoster(int stageNo, int losses, bool thoughtful)
        {
            lock (classCache)
            {
                if (classCache.TryGetValue((stageNo, losses, thoughtful), out var r)) return r;
                int gold = ClassModel.GoldBefore(stageNo, losses);
                var st = Class!.State;
                if (st.GoldNow is { } now && st.CurrentStage != null)
                {
                    int cur = (st.CurrentStage[0] - '1') * 5 + (st.CurrentStage[2] - '0');
                    gold = now;
                    for (int k = cur; k < stageNo; k++) gold += ClassModel.Win(k);
                    gold += losses * ClassModel.Loss(stageNo);
                }
                var made = Class.At(gold, thoughtful, thoughtful ? "class" : "class_careless");
                if (stageNo > 1) foreach (var (u, p) in Pins) made.Pinned[u] = p;
                return classCache[(stageNo, losses, thoughtful)] = made;
            }
        }

        public static Context Create(PipelineConfig cfg)
        {
            var c = new Context { Cfg = cfg, ContentRoot = cfg.Resolve(cfg.ContentRoot), Cooldown = cfg.CooldownSeconds() };
            c.RosterYaml = cfg.Resolve(cfg.Roster);
            var rules = RulesYaml.Load(Path.Combine(c.ContentRoot, "rules", "rules.yaml"));
            if (!rules.Ok) throw new InvalidOperationException("rules.yaml: " + rules.Errors[0]);
            c.Rules = rules.Value.Sim;
            if (cfg.ClassValidator)
                c.Class = ClassModel.Load(c.ContentRoot, c.RosterYaml, c.Cooldown, cfg.PriceGold(),
                                          ClassState.Load(cfg.ClassState == null ? null : cfg.Resolve(cfg.ClassState)));
            return c;
        }

        public IReadOnlyList<Roster> Rosters(int stageNo, IEnumerable<string>? names = null)
        {
            int pts = Rosters_.AllowancePoints(stageNo, Cfg.GoldPerPoint, Cfg.MaxPointsPerUnit);
            var list = new List<Roster>();
            foreach (var n in names ?? Cfg.ReferenceRosters)
            {
                lock (cache)
                {
                    if (!cache.TryGetValue((n, pts), out var r))
                        cache[(n, pts)] = r = StageGen.Rosters.Load(n, ContentRoot, RosterYaml, Cooldown, pts);
                    list.Add(r);
                }
            }
            return list;
        }
    }

    static class Rosters_
    {
        public static int AllowancePoints(int n, int g, int m) => StageGen.Rosters.AllowancePoints(n, g, m);
    }

    static (int Act, int Index, int No, bool Wall) Parse(string id)
    {
        int act = id[0] - '0', idx = id[2] - '0';
        return (act, idx, (act - 1) * 5 + idx, idx == 5);
    }

    static readonly string[][] NameParts =
    {
        new[] { "木漏れ日の", "霧の", "苔むした", "きのこの", "小川の", "夕暮れの" },
        new[] { "吹雪の", "氷柱の", "白銀の", "凍てつく", "雪どけの", "月夜の" },
        new[] { "崩れた", "黒鉄の", "影の", "王の", "燃える", "囁きの" },
    };
    static readonly string[] Places = { "小道", "街道", "峠", "谷", "回廊", "広間", "丘", "渡し" };
    static readonly string[] WallNames = { "門番の砦", "黒竜の雪原", "魔王の玉座" };

    public sealed record CandidateResult(string Id, int Candidate, StageSpec? Stage, MapCandidate? Map, string? Reject,
                                         BalanceReport? Balance, double Distance, List<string> Notes, double Threat,
                                         Dictionary<string, object?>? ClassInfo = null);

    /// <summary>One candidate: structure → V1–V4, V8 → (optional) balance tuning → V5–V7.</summary>
    public static CandidateResult BuildCandidate(Context ctx, string id, int cand, int prevSide, IReadOnlyList<MapCandidate> accepted,
                                                 bool tune, Dictionary<string, int> mapReasons, IReadOnlyList<string>? strategies = null,
                                                 IReadOnlyList<string>? rosterNames = null, int? randomVariants = null,
                                                 List<Placement>? prevFormation = null)
    {
        var (act, index, no, wall) = Parse(id);
        var rng = Pcg32.Fork(ctx.Cfg.MasterSeed, id, cand);
        var notes = new List<string>();
        var map = MapGen.Generate(rng, act, index, prevSide, mapReasons);
        if (map == null) return new CandidateResult(id, cand, null, null, "map_generation", null, 9, notes, 0);
        string theme = ctx.Cfg.Themes.GetValueOrDefault(act, "plains");
        var stage = new StageSpec
        {
            Id = id, Act = act, Index = index, Wall = wall, Theme = theme,
            Name = wall ? WallNames[act - 1] : NameParts[act - 1][rng.Range(0, 6)] + Places[rng.Range(0, Places.Length)],
            Generator = new GeneratorInfo { Version = ctx.Cfg.GeneratorVersion, Seed = Pcg32.SeedOf(ctx.Cfg.MasterSeed, id, cand), Candidate = cand, Report = $"reports/{id}.json" },
            Map = map.ToStageMap(),
        };
        var plan = WaveGen.MakePlan(rng, act, index, wall, map.Lanes.Count);
        stage.Groups = WaveGen.Groups(plan, 1m);
        var reject = Validators.V2Geometry(map) ?? Validators.V3Vision(map) ?? Validators.V4Playability(map)
                     ?? Validators.V8Diversity(map, accepted, prevSide) ?? Validators.V1Schema(stage, ctx.Rules);
        if (reject != null || !tune) return new CandidateResult(id, cand, stage, map, reject, null, 9, notes, WaveGen.Threat(stage.Groups, ctx.Rules));

        if (ctx.Class != null) return TuneForClass(ctx, id, cand, stage, map, plan, notes, prevFormation);
        var rosters = ctx.Rosters(no, rosterNames);
        var strats = strategies ?? ctx.Cfg.PlacementStrategies;
        int rv = randomVariants ?? ctx.Cfg.RandomPlacements;
        var (lo, hi) = ctx.Cfg.Band(id);
        double center = (lo + hi) / 2;
        decimal dLo = 0.2m, dHi = 8m, d = 1m;
        BalanceReport? best = null;
        decimal bestD = d;
        double bestDist = double.MaxValue;
        ulong seed = (ulong)stage.Generator.Seed;
        for (int it = 0; it < ctx.Cfg.MaxTuneIterations; it++)
        {
            stage.Groups = WaveGen.Groups(plan, d);
            var rep = Balance.Evaluate(stage, map, ctx.Rules, rosters, strats, rv, seed, ctx.Cfg.Threads);
            rep.D = d;
            double dist = rep.W < lo ? lo - rep.W : rep.W > hi ? rep.W - hi : 0;
            double tie = Math.Abs(rep.W - center);
            if (dist < bestDist || (dist == bestDist && tie < Math.Abs((best?.W ?? 9) - center))) { best = rep; bestD = d; bestDist = dist; }
            if (dist == 0 && tie <= (hi - lo) / 4) break;
            if (rep.W > center) dLo = d; else dHi = d;      // W falls when D rises
            d = decimal.Round((dLo + dHi) / 2, 3);
            if (dHi - dLo < 0.02m) break;
        }
        stage.Groups = WaveGen.Groups(plan, bestD);
        var b = best!;
        string? r2 = Validators.V1Schema(stage, ctx.Rules) ?? Balance.V6Health(b)
                     ?? Balance.V5Determinism(stage, map, ctx.Rules, rosters[0]);
        // V7: band + the class-like rosters can win with their best strategy (70 §5 additional constraints).
        bool fixtureWins = b.Runs.Any(x => x.Roster == "fixture25" && x.Strategy != "random_valid" && x.Outcome == "win");
        bool balancedWins = b.Runs.Any(x => x.Roster == "balanced25" && x.Strategy != "random_valid" && x.Outcome == "win");
        if (r2 == null && bestDist > 0) r2 = "V7:band_missed";
        if (r2 == null && rosters.Any(x => x.Name == "fixture25") && !fixtureWins) r2 = "V7:fixture_cannot_win";
        if (r2 == null && rosters.Any(x => x.Name == "balanced25") && !balancedWins) r2 = "V7:balanced_cannot_win";
        var rand = b.Runs.Where(x => x.Strategy == "random_valid").ToList();
        if (wall && rand.Count > 0 && rand.Count(x => x.Outcome != "win") * 10 < rand.Count * 6) notes.Add("wall: random placements lose < 60 %");
        if (!wall && b.Runs.Any(x => x.Roster == "weak25") && !b.Runs.Any(x => x.Roster == "weak25" && x.Strategy == "greedy_coverage" && x.Outcome == "win"))
            notes.Add("weak25 greedy does not win this non-wall stage");
        return new CandidateResult(id, cand, stage, map, r2, b, bestDist, notes, WaveGen.Threat(stage.Groups, ctx.Rules));
    }

    /// <summary>REQ-0015 V9: tune D so that the class model (actual content, voted levels, items bought with the gold
    /// reachable that day, plausible placements) wins inside the class band; then the hard checks: never impossible,
    /// careless placements lose at least sometimes (normal stages), walls lose on first contact with the previous stage's
    /// formation and are clearable after up to three losses' worth of gold and new placements.</summary>
    static CandidateResult TuneForClass(Context ctx, string id, int cand, StageSpec stage, MapCandidate map, WaveGen.Plan plan,
                                        List<string> notes, List<Placement>? prevFormation)
    {
        var (_, _, no, wall) = Parse(id);
        var good = ctx.ClassRoster(no, 0, true);
        var strats = ctx.Cfg.PlausibleStrategies;
        int pv = ctx.Cfg.PerturbVariants;
        ulong seed = (ulong)stage.Generator!.Seed;
        var (lo, hi) = ctx.Cfg.ClassBand(id);
        double center = (lo + hi) / 2;
        decimal dLo = 0.2m, dHi = 12m, d = 1m, bestD = d;
        BalanceReport? best = null;
        double bestDist = double.MaxValue;
        for (int it = 0; it < ctx.Cfg.MaxTuneIterations; it++)
        {
            stage.Groups = WaveGen.Groups(plan, d);
            var rep = Balance.Evaluate(stage, map, ctx.Rules, new[] { good }, strats, pv, seed, ctx.Cfg.Threads);
            rep.D = d;
            double dist = rep.W < lo ? lo - rep.W : rep.W > hi ? rep.W - hi : 0;
            if (dist < bestDist || (dist == bestDist && Math.Abs(rep.W - center) < Math.Abs((best?.W ?? 9) - center))) { best = rep; bestD = d; bestDist = dist; }
            if (dist == 0 && Math.Abs(rep.W - center) <= (hi - lo) / 4) break;
            if (rep.W > center) dLo = d; else dHi = d;
            d = decimal.Round((dLo + dHi) / 2, 3);
            if (dHi - dLo < 0.02m) break;
        }
        stage.Groups = WaveGen.Groups(plan, bestD);
        var b = best!;
        var careless = Balance.Evaluate(stage, map, ctx.Rules, new[] { ctx.ClassRoster(no, 0, false) }, new[] { "random_valid" },
                                        ctx.Cfg.CarelessRuns, seed, ctx.Cfg.Threads);
        string? prevOutcome = null;
        double? after3 = null;
        string? r2 = Validators.V1Schema(stage, ctx.Rules)
                     ?? (b.Exceptions > 0 ? "V6:exception" : b.Runs.Any(x => x.LuaErrors > 0) ? "V6:lua_error" : null)
                     ?? Balance.V5Determinism(stage, map, ctx.Rules, good);
        if (r2 == null && bestDist > 0) r2 = "V9:band_missed";
        if (r2 == null && !b.Runs.Any(x => x.Outcome == "win")) r2 = "V9:impossible";
        if (r2 == null && !wall && careless.W >= 1.0) r2 = "V9:careless_always_wins";
        if (wall)
        {
            if (prevFormation != null)
            {
                var res = Simulation.RunToEnd(Balance.Bundle(stage, ctx.Rules, good, prevFormation.Select(p => new Placement { Unit = p.Unit, X = p.X, Y = p.Y, Facing = p.Facing }).ToList()));
                prevOutcome = res.Outcome;
                if (r2 == null && res.Outcome == "win") r2 = "V9:wall_prev_formation_wins";
            }
            var a3 = Balance.Evaluate(stage, map, ctx.Rules, new[] { ctx.ClassRoster(no, 3, true) }, strats, pv, seed, ctx.Cfg.Threads);
            after3 = a3.W;
            if (r2 == null && a3.W <= 0) r2 = "V9:wall_impossible";
        }
        else if (careless.W > b.W) notes.Add("careless placements win more often than plausible ones");
        var info = new Dictionary<string, object?>
        {
            ["band"] = new[] { lo, hi }, ["w_plausible"] = Math.Round(b.W, 3), ["w_careless"] = Math.Round(careless.W, 3),
            ["wall_prev_formation"] = prevOutcome, ["w_after_3_losses"] = after3 == null ? null : Math.Round(after3.Value, 3),
            ["gold"] = ClassModel.GoldBefore(no, 0), ["items_equipped"] = good.Units.Sum(u => u.Equipped.Count),
            ["expected_attempts"] = Math.Round(1.0 / Math.Max(0.05, b.W), 2),
        };
        return new CandidateResult(id, cand, stage, map, r2, b, bestDist, notes, WaveGen.Threat(stage.Groups, ctx.Rules), info);
    }

    /// <summary>REQ-0015: `place --stage FILE --attempt K` prints the K-th formation (0-based, cyclic) of the validator's
    /// plausible set for the class model as JSON [{unit,x,y,facing}] — the semester driver's class tries exactly the
    /// formations V9 counts, in the configured order.</summary>
    static int PlaceCommand(Context ctx, Dictionary<string, string> opt)
    {
        var stage = StageYaml.Load(opt["stage"]).Value;
        var (_, _, no, _) = Parse(stage.Id);
        var first = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(opt["stage"]))!, "1-1.yaml");
        if (File.Exists(first)) ctx.SetPins(FromStage(StageYaml.Load(first).Value));
        var roster = ctx.Class != null ? ctx.ClassRoster(no, 0, true) : ctx.Rosters(no, new[] { "fixture25" })[0];
        var seq = new List<(string S, int V)>();
        foreach (var s in ctx.Cfg.PlausibleStrategies)
            if (Balance.Seeded(s)) for (int v = 0; v < ctx.Cfg.PerturbVariants; v++) seq.Add((s, v));
            else seq.Add((s, 0));
        var (strategy, variant) = seq[int.Parse(opt.GetValueOrDefault("attempt", "0")) % seq.Count];
        ulong seed = (ulong)(stage.Generator?.Seed ?? 1);
        var rng = Balance.Seeded(strategy) ? new Pcg32(seed ^ (ulong)(variant * 7919 + 1), (ulong)roster.Name.Length) : null;
        var pl = PlacementStrategies.Place(strategy, FromStage(stage), roster, rng);
        Console.WriteLine(JsonConvert.SerializeObject(new { strategy, variant, placements = pl.Select(p => new { unit = p.Unit, x = p.X, y = p.Y, facing = p.Facing }) }));
        return 0;
    }

    static string Sha256(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    static void WriteLf(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text.Replace("\r\n", "\n"), new UTF8Encoding(false));
    }

    static object ReportOf(CandidateResult c) => new
    {
        id = c.Id, candidate = c.Candidate, rejected = c.Reject, notes = c.Notes, threat = Math.Round(c.Threat, 1),
        lanes = c.Map?.Lanes.Count, lane_length = c.Map?.Lanes[0].Count, entrance_side = c.Map?.EntranceSide,
        d = c.Balance?.D, w = c.Balance?.W, by_roster = c.Balance?.WinRateByRoster, by_strategy = c.Balance?.WinRateByStrategy,
        median_temple_hp_on_wins = c.Balance?.MedianTempleHpOnWins, median_duration_s = c.Balance?.MedianDurationS, @class = c.ClassInfo,
        runs = c.Balance?.Runs.Select(r => new { r.Roster, r.Strategy, r.Variant, r.Outcome, r.TempleHp, r.EndTick, r.Leaked }),
    };

    static int Generate(Context ctx, Dictionary<string, string> opt)
    {
        var cfg = ctx.Cfg;
        var outDir = opt.TryGetValue("out", out var o) ? o : cfg.Resolve($"../stages/{cfg.Season}");
        var ids = opt.TryGetValue("stages", out var s) ? s.Split(',') : (cfg.Stages?.ToArray() ?? PipelineConfig.AllStages);
        var accepted = new List<MapCandidate>();
        int prevSide = -1;
        List<Placement>? prevFormation = null;
        // Partial regeneration (mid-term lever, REQ-0015): stages before the first requested id stay as they are and
        // still count for diversity (V8), the entrance side and the wall's previous formation.
        var keptLines = new Dictionary<string, string>();
        var manPath = Path.Combine(outDir, "manifest.yaml");
        if (File.Exists(manPath))
            foreach (var line in File.ReadAllLines(manPath))
            {
                var mm = System.Text.RegularExpressions.Regex.Match(line, @"id: ""(\d-\d)""");
                if (mm.Success && !ids.Contains(mm.Groups[1].Value)) keptLines[mm.Groups[1].Value] = line;
            }
        foreach (var pid in PipelineConfig.AllStages.TakeWhile(x => x != ids[0]))
        {
            var f = Path.Combine(outDir, $"{pid}.yaml");
            if (!File.Exists(f)) continue;
            var m0 = FromStage(StageYaml.Load(f).Value);
            if (pid == "1-1") ctx.SetPins(m0);
            accepted.Add(m0);
            prevSide = m0.EntranceSide;
            if (ctx.Class != null) prevFormation = PlacementStrategies.Place("greedy_coverage", m0, ctx.ClassRoster(Parse(pid).No, 0, true), null);
        }
        var season = new List<object>();
        double expectedDays = 0;
        var manifest = new StringBuilder();
        manifest.Append($"schema: 1\nseason: {cfg.Season}\ngenerator_version: {cfg.GeneratorVersion}\nmaster_seed: {cfg.MasterSeed}\nstages:\n");
        int failures = 0;
        var sw = Stopwatch.StartNew();
        foreach (var id in ids)
        {
            CandidateResult? chosen = null;
            var all = new List<CandidateResult>();
            var reasons = new Dictionary<string, int>();
            for (int cand = 0; cand < cfg.CandidatesPerStage; cand++)
            {
                var c = BuildCandidate(ctx, id, cand, prevSide, accepted, tune: true, reasons, prevFormation: prevFormation);
                all.Add(c);
                Console.WriteLine($"{id} cand {cand}: {(c.Reject ?? "ok")} W={c.Balance?.W:0.00} D={c.Balance?.D} ({sw.Elapsed.TotalSeconds:0}s)");
                if (c.Reject == null && (chosen == null || c.Distance < chosen.Distance ||
                    (c.Distance == chosen.Distance && Math.Abs(c.Balance!.W - Center(cfg, id)) < Math.Abs(chosen.Balance!.W - Center(cfg, id)))))
                    chosen = c;
                if (c.Reject == null && c.Distance == 0 && Math.Abs(c.Balance!.W - Center(cfg, id)) < 0.03) break;
            }
            foreach (var c in all.Where(c => c.Stage != null && c != chosen))
                WriteLf(Path.Combine(outDir, "candidates", id, $"cand-{c.Candidate}.yaml"), StageYaml.Write(c.Stage!));
            WriteLf(Path.Combine(outDir, "reports", $"{id}.json"), JsonConvert.SerializeObject(new
            {
                id, chosen = chosen?.Candidate, band = cfg.Band(id), map_rejections = reasons,
                candidates = all.Select(ReportOf),
            }, Formatting.Indented));
            if (chosen == null) { Console.Error.WriteLine($"{id}: no candidate passed V1–V8"); failures++; continue; }
            var yaml = StageYaml.Write(chosen.Stage!);
            WriteLf(Path.Combine(outDir, $"{id}.yaml"), yaml);
            keptLines[id] = $"  - {{ id: \"{id}\", file: {id}.yaml, sha256: {Sha256(yaml.Replace("\r\n", "\n"))}, candidate: {chosen.Candidate} }}";
            accepted.Add(chosen.Map!);
            prevSide = chosen.Map!.EntranceSide;
            if (id == "1-1") ctx.SetPins(chosen.Map!);
            if (ctx.Class != null)
            {
                prevFormation = PlacementStrategies.Place("greedy_coverage", chosen.Map!, ctx.ClassRoster(Parse(id).No, 0, true), null);
                var ex = (double)chosen.ClassInfo!["expected_attempts"]!;
                expectedDays += ex;
                season.Add(new { id, d = chosen.Balance!.D, @class = chosen.ClassInfo });
            }
        }
        foreach (var sid in PipelineConfig.AllStages)
            if (keptLines.TryGetValue(sid, out var line)) manifest.Append(line).Append('\n');
        WriteLf(Path.Combine(outDir, "manifest.yaml"), manifest.ToString());
        if (ctx.Class != null && ids.Length == PipelineConfig.AllStages.Length)
        {
            var (dlo, dhi) = (cfg.SeasonDays[0], cfg.SeasonDays[1]);
            bool okDays = expectedDays >= dlo && expectedDays <= dhi;
            WriteLf(Path.Combine(outDir, "reports", "season.json"), JsonConvert.SerializeObject(new
            {
                season = cfg.Season, class_state = ctx.Class.State.Source, expected_attempts_total = Math.Round(expectedDays, 1),
                expected_school_days_band = cfg.SeasonDays, ok = okDays, stages = season,
            }, Formatting.Indented));
            Console.WriteLine($"season: expected attempts (school days) {expectedDays:0.0} — band {dlo}–{dhi}: {(okDays ? "ok" : "MISSED")}");
            if (!okDays) failures++;
        }
        Console.WriteLine($"done in {sw.Elapsed.TotalSeconds:0} s, failures {failures}");
        if (opt.ContainsKey("commit"))
        {
            var repo = cfg.Resolve("..");
            Run("git", repo, "add", "-A", "stages");
            Run("git", repo, "commit", "-q", "-m", $"stages: season {cfg.Season} gen {cfg.GeneratorVersion} seed {cfg.MasterSeed}");
        }
        return failures == 0 ? 0 : 1;
    }

    static double Center(PipelineConfig c, string id) { var (lo, hi) = c.Band(id); return (lo + hi) / 2; }

    static void Run(string exe, string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = cwd, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
    }

    /// <summary>Many candidates (round robin over the stage ids): structural validity + rejection reasons for all, a
    /// difficulty sample (W at D = 1, cheap run set) for the structurally valid ones.</summary>
    static int Explore(Context ctx, Dictionary<string, string> opt)
    {
        int count = int.Parse(opt.GetValueOrDefault("count", "300"));
        int simEvery = int.Parse(opt.GetValueOrDefault("sim-every", "1"));
        var ids = PipelineConfig.AllStages;
        var rows = new List<object>();
        var reasons = new Dictionary<string, int>();
        var rejects = new Dictionary<string, int>();
        var sw = Stopwatch.StartNew();
        for (int k = 0; k < count; k++)
        {
            var id = ids[k % ids.Length];
            int cand = 1000 + k / ids.Length;
            var c = BuildCandidate(ctx, id, cand, -1, Array.Empty<MapCandidate>(), tune: false, reasons);
            double? w = null;
            Dictionary<string, double>? byRoster = null;
            if (c.Reject == null && k % simEvery == 0)
            {
                var (_, _, no, _) = Parse(id);
                var rep = Balance.Evaluate(c.Stage!, c.Map!, ctx.Rules, ctx.Rosters(no), new[] { "greedy_coverage", "random_valid" }, 2,
                    (ulong)c.Stage!.Generator.Seed, ctx.Cfg.Threads);
                w = rep.W;
                byRoster = rep.WinRateByRoster;
                var health = Balance.V6Health(rep);
                if (health != null) c = c with { Reject = health };
            }
            if (c.Reject != null) rejects[c.Reject] = rejects.GetValueOrDefault(c.Reject) + 1;
            rows.Add(new { k, id, candidate = cand, ok = c.Reject == null, reject = c.Reject, threat = Math.Round(c.Threat, 1),
                           lanes = c.Map?.Lanes.Count, lane_length = c.Map?.Lanes[0].Count, w, by_roster = byRoster });
            if (k % 25 == 0) Console.WriteLine($"{k}/{count} ({sw.Elapsed.TotalSeconds:0}s)");
        }
        var outPath = opt.GetValueOrDefault("out", "explore.json");
        WriteLf(outPath, JsonConvert.SerializeObject(new { count, seconds = sw.Elapsed.TotalSeconds, map_attempt_rejections = reasons,
                                                          candidate_rejections = rejects, rows }, Formatting.Indented));
        Console.WriteLine($"explored {count} in {sw.Elapsed.TotalSeconds:0} s; rejected {rejects.Values.Sum()}");
        return 0;
    }

    /// <summary>Re-runs V1–V4 and V6 on the stored stages and reports drift (no rewrite).</summary>
    static int Validate(Context ctx, Dictionary<string, string> opt)
    {
        var dir = opt.TryGetValue("dir", out var d) ? d : ctx.Cfg.Resolve($"../stages/{ctx.Cfg.Season}");
        int bad = 0;
        foreach (var f in Directory.GetFiles(dir, "*.yaml").Where(f => !f.EndsWith("manifest.yaml", StringComparison.Ordinal)).OrderBy(x => x, StringComparer.Ordinal))
        {
            var s = StageYaml.Load(f);
            var errs = s.Ok ? StageYaml.Validate(s.Value, ctx.Rules, StageKind.Production, f) : s.Errors;
            string? why = errs.Count > 0 ? "V1:" + errs[0].Code : null;
            double? w = null;
            if (why == null)
            {
                var m = FromStage(s.Value);
                why = Validators.V2Geometry(m) ?? Validators.V3Vision(m) ?? Validators.V4Playability(m);
                if (why == null)
                {
                    var (_, _, no, _) = Parse(s.Value.Id);
                    var rep = Balance.Evaluate(s.Value, m, ctx.Rules, ctx.Rosters(no), ctx.Cfg.PlacementStrategies, ctx.Cfg.RandomPlacements,
                        (ulong)(s.Value.Generator?.Seed ?? 1), ctx.Cfg.Threads);
                    w = rep.W;
                    why = Balance.V6Health(rep);
                    var (lo, hi) = ctx.Cfg.Band(s.Value.Id);
                    if (why == null && (rep.W < lo || rep.W > hi)) why = $"drift:W={rep.W:0.00} band {lo}-{hi}";
                }
            }
            Console.WriteLine($"{Path.GetFileName(f)}: {why ?? "ok"} {(w.HasValue ? $"W={w:0.00}" : "")}");
            if (why != null && !why.StartsWith("drift", StringComparison.Ordinal)) bad++;
        }
        return bad == 0 ? 0 : 1;
    }

    /// <summary>Wall evidence: the fixture class on each stored stage, per placement strategy, without and with the
    /// progression allowance (items) — "hard but beatable after placement/item changes".</summary>
    static int Evidence(Context ctx, Dictionary<string, string> opt)
    {
        var dir = opt.TryGetValue("dir", out var d) ? d : ctx.Cfg.Resolve($"../stages/{ctx.Cfg.Season}");
        var rows = new List<object>();
        foreach (var f in Directory.GetFiles(dir, "*.yaml").Where(f => !f.EndsWith("manifest.yaml", StringComparison.Ordinal)).OrderBy(x => x, StringComparer.Ordinal))
        {
            var s = StageYaml.Load(f).Value;
            var m = FromStage(s);
            var (_, _, no, wall) = Parse(s.Id);
            int pts = StageGen.Rosters.AllowancePoints(no, ctx.Cfg.GoldPerPoint, ctx.Cfg.MaxPointsPerUnit);
            foreach (var (label, p) in new[] { ("items_none", 0), ("items_expected", pts), ("items_max", ctx.Cfg.MaxPointsPerUnit) })
            {
                var roster = StageGen.Rosters.Load("fixture25", ctx.ContentRoot, ctx.RosterYaml, ctx.Cooldown, p);
                var rep = Balance.Evaluate(s, m, ctx.Rules, new[] { roster }, ctx.Cfg.PlacementStrategies, 20, (ulong)(s.Generator?.Seed ?? 1), ctx.Cfg.Threads);
                var best = rep.Runs.Where(x => x.Outcome == "win").OrderByDescending(x => x.TempleHp).FirstOrDefault();
                rows.Add(new { id = s.Id, wall, items = label, points = p, w = rep.W, by_strategy = rep.WinRateByStrategy,
                               best_win = best == null ? null : new { best.Strategy, best.Variant, best.TempleHp } });
                Console.WriteLine($"{s.Id} {label}({p}): W={rep.W:0.00} " + string.Join(" ", rep.WinRateByStrategy.Select(k => $"{k.Key}={k.Value:0.00}")));
            }
        }
        WriteLf(opt.GetValueOrDefault("out", "evidence.json"), JsonConvert.SerializeObject(rows, Formatting.Indented));
        return 0;
    }

    public static MapCandidate FromStage(StageSpec s)
    {
        var m = new MapCandidate();
        for (int r = 0; r < MapCandidate.N; r++)
            for (int c = 0; c < MapCandidate.N; c++)
            {
                m.G[r, c] = s.Map.Rows[r][c];
                if (m.G[r, c] == 'E') m.Entrance = new Cell(c, r);
            }
        foreach (var l in s.Map.Lanes) m.Lanes.Add(l.Cells.Select(x => new Cell(x[0], x[1])).ToList());
        m.EntranceSide = m.Entrance.R == 0 ? 0 : m.Entrance.C == MapCandidate.N - 1 ? 1 : m.Entrance.R == MapCandidate.N - 1 ? 2 : 3;
        return m;
    }
}
