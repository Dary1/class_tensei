using Newtonsoft.Json;
using Tensei.Core;

namespace Tensei.StageGen;

/// <summary>Ablation between the pipeline's reference roster and a real class state (REQ-0015 root cause): a stored
/// wave bundle of the class (units with their voted cooldowns, bought/equipped items, scanned placements) is run as is,
/// with the pipeline's placement strategies, and with one ingredient at a time swapped for the reference model.</summary>
public static class Crosscheck
{
    public static Roster FromBundle(SimBundle b, string name)
    {
        var copy = BundleJson.Parse(BundleJson.Write(b));
        var r = new Roster { Name = name, Units = copy.Units, Items = copy.Items };
        foreach (var u in r.Units) { r.Roles[u.Id] = Rosters.RoleOf(u.Stats, u.Skill.Lua); r.Preview[u.Id] = ""; }
        r.Units.Sort((x, y) => string.CompareOrdinal(x.Id, y.Id));
        return r;
    }

    public sealed record Row(string Variant, string Strategy, int Runs, int Wins, double MedianTempleHp, double KillPct);

    static (WaveResult R, string S) RunOne(StageSpec stage, RulesConfig rules, Roster r, List<Placement> pl) =>
        (Simulation.RunToEnd(Balance.Bundle(stage, rules, r, pl)), "");

    public static List<Row> Ablate(Program.Context ctx, SimBundle b, int randomVariants)
    {
        var stage = b.Stage;
        var map = Program.FromStage(stage);
        int no = (stage.Act - 1) * 5 + stage.Index;
        var cls = FromBundle(b, "class");
        var reference = ctx.Rosters(no, new[] { "fixture25" })[0];

        // class units with the reference cooldown assumption (levels 5/6 by slot)
        var clsRefCd = FromBundle(b, "class_refcd");
        for (int i = 0; i < clsRefCd.Units.Count; i++) clsRefCd.Units[i].Skill.CooldownTicks = ctx.Cooldown[(i % 2 == 0 ? 5 : 6) - 1] * 20;
        // class units (stats, skills, voted cooldowns) with the reference equipment (own item + allowance items)
        var clsRefItems = FromBundle(b, "class_refitems");
        clsRefItems.Items = BundleJson.Parse(BundleJson.Write(new SimBundle { Items = reference.Items })).Items;
        foreach (var u in clsRefItems.Units)
            u.Equipped = reference.Units.First(x => x.Id == u.Id).Equipped.Where(e => clsRefItems.Items.Any(i => i.Id == e)).ToList();
        // class units without any item
        var clsNoItems = FromBundle(b, "class_noitems");
        clsNoItems.Items.Clear();
        foreach (var u in clsNoItems.Units) u.Equipped.Clear();

        var variants = new List<Roster> { cls, clsRefCd, clsRefItems, clsNoItems, reference };
        if (ctx.Class != null)
        {
            // the V9 class model on this day, and the class's units with the model's equipment / the model's units with
            // the class's equipment (which side of the model differs from the class that actually played)
            var model = ctx.ClassRoster(no, 0, true);
            variants.Add(new Roster { Name = "model", Units = model.Units, Items = model.Items, Roles = model.Roles, Preview = model.Preview });
            var clsModelItems = FromBundle(b, "class_modelitems");
            clsModelItems.Items = BundleJson.Parse(BundleJson.Write(new SimBundle { Items = model.Items })).Items;
            foreach (var u in clsModelItems.Units) u.Equipped = model.Units.First(x => x.Id == u.Id).Equipped.ToList();
            variants.Add(clsModelItems);
            var clsModelCd = FromBundle(b, "class_modelcd");
            foreach (var u in clsModelCd.Units) u.Skill.CooldownTicks = model.Units.First(x => x.Id == u.Id).Skill.CooldownTicks;
            variants.Add(clsModelCd);
        }
        var rows = new List<Row>();
        var simPl = b.Placements;
        foreach (var v in variants)
        {
            // the class's own scanned placement (ids identical between class and reference)
            var (res, _) = RunOne(stage, ctx.Rules, v, simPl.Select(p => new Placement { Unit = p.Unit, X = p.X, Y = p.Y, Facing = p.Facing }).ToList());
            rows.Add(new Row(v.Name, "class_placement", 1, res.Outcome == "win" ? 1 : 0, res.TempleHp, Pct(res)));
            foreach (var s in ctx.Cfg.PlacementStrategies)
            {
                int n = s == "random_valid" ? randomVariants : 1;
                var outs = new List<WaveResult>();
                for (int k = 0; k < n; k++)
                {
                    var rng = s == "random_valid" ? new Pcg32((ulong)(stage.Generator?.Seed ?? 1) ^ (ulong)(k * 7919 + 1), 9) : null;
                    outs.Add(RunOne(stage, ctx.Rules, v, PlacementStrategies.Place(s, map, v, rng)).R);
                }
                var hp = outs.Select(o => (double)o.TempleHp).OrderBy(x => x).ToList();
                rows.Add(new Row(v.Name, s, n, outs.Count(o => o.Outcome == "win"), hp[hp.Count / 2], outs.Average(Pct)));
            }
        }
        return rows;
    }

    static double Pct(WaveResult r) => r.Spawned == 0 ? 1 : Math.Round(r.Killed / (double)r.Spawned, 3);

    public static int Command(Program.Context ctx, Dictionary<string, string> opt)
    {
        var all = new List<object>();
        foreach (var path in opt["bundles"].Split(','))
        {
            var b = BundleJson.Parse(File.ReadAllText(path));
            var rows = Ablate(ctx, b, int.Parse(opt.GetValueOrDefault("random", "10")));
            Console.WriteLine($"== {path} stage {b.Stage.Id}");
            foreach (var r in rows) Console.WriteLine($"  {r.Variant,-15} {r.Strategy,-16} wins {r.Wins}/{r.Runs}  temple(med) {r.MedianTempleHp,4}  killed {r.KillPct:P0}");
            all.Add(new { bundle = path, stage = b.Stage.Id, rows });
        }
        if (opt.TryGetValue("out", out var o)) File.WriteAllText(o, JsonConvert.SerializeObject(all, Formatting.Indented));
        return 0;
    }
}
