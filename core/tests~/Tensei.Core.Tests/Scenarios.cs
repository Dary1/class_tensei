using System;
using System.Collections.Generic;

namespace Tensei.Core.Tests
{
    /// <summary>Deterministic fixtures: the 25-student class (D12) and random bundles for property tests.</summary>
    public static class Scenarios
    {
        public static readonly string[] Class25 =
        {
            "aoi", "daichi", "emi", "fuka", "goro", "hana", "haru", "iori", "jun", "kaito", "ken", "mina", "nao",
            "riku", "rin", "ryo", "sakura", "shun", "sora", "taiga", "takumi", "yui", "yuki", "yuna", "yuto",
        };

        /// <summary>Stat allocations cycled over the class (each sums to 20).</summary>
        private static readonly int[][] Builds =
        {
            new[] { 4, 7, 5, 4 }, new[] { 9, 3, 3, 5 }, new[] { 3, 6, 7, 4 }, new[] { 5, 5, 5, 5 }, new[] { 2, 8, 4, 6 },
            new[] { 6, 4, 6, 4 }, new[] { 10, 2, 2, 6 }, new[] { 3, 9, 3, 5 }, new[] { 4, 4, 8, 4 }, new[] { 5, 6, 3, 6 },
        };

        /// <summary>Buildable cells within 2 cells (Chebyshev) of a lane cell, row-major.</summary>
        public static List<(int c, int r)> SpotsNearLanes(StageSpec stage)
        {
            var g = new StageGeometry(stage);
            var lane = new bool[18, 18];
            foreach (var l in stage.Map.Lanes) foreach (var cell in l.Cells) lane[cell[1], cell[0]] = true;
            var spots = new List<(int, int)>();
            for (int r = 0; r < 18; r++)
                for (int c = 0; c < 18; c++)
                {
                    if (!g.IsBuildable(c, r)) continue;
                    bool near = false;
                    for (int dr = -2; dr <= 2 && !near; dr++)
                        for (int dc = -2; dc <= 2 && !near; dc++)
                        {
                            int rr = r + dr, cc = c + dc;
                            if (rr >= 0 && rr < 18 && cc >= 0 && cc < 18 && lane[rr, cc]) near = true;
                        }
                    if (near) spots.Add((c, r));
                }
            return spots;
        }

        /// <summary>The 25-unit class on <paramref name="stage"/> with a mixed wave of about 55 enemies at <paramref name="level"/>.</summary>
        public static SimBundle Fixture25(StageSpec stage, int level, bool boss = false, int units = 25)
        {
            var spots = SpotsNearLanes(stage);
            var list = new List<(UnitSpec, Placement)>();
            for (int i = 0; i < units; i++)
            {
                var id = Class25[i];
                var bd = Builds[i % Builds.Length];
                var u = Kit.Unit(id, bd[0], bd[1], bd[2], bd[3], 100 + 20 * (i % 7));
                var (c, r) = spots[(i * 7) % spots.Count];
                // scanned positions are not cell centres: offset by a few lu like a real scan
                list.Add((u, new Placement { Unit = id, X = c * 1000 + 300 + (i * 37) % 400, Y = r * 1000 + 300 + (i * 53) % 400, Facing = (i * 45) % 360 }));
            }
            bool two = stage.Map.Lanes.Count > 1;
            var groups = new List<SpawnGroup>
            {
                Kit.Group("grunt", 15, 2, 1.0m, two ? "alternate" : "A", level),
                Kit.Group("runner", 8, 12, 0.8m, two ? "alternate" : "A", level),
                Kit.Group("brute", 6, 20, 2.0m, "A", level),
                Kit.Group("archer", 6, 30, 1.5m, two ? "B" : "A", level),
                Kit.Group("mage", 4, 40, 2.0m, "A", level),
                Kit.Group("shaman", 3, 45, 3.0m, "A", level),
                Kit.Group("grunt", 12, 55, 0.5m, "A", level),
            };
            if (boss) groups.Add(Kit.Group("boss_gate", 1, 70, 1, "A", level));
            return Kit.Bundle(stage, list, groups.ToArray());
        }

        /// <summary>Random but valid bundle from a seed (property tests). Uses System.Random in the TEST only.</summary>
        public static SimBundle RandomBundle(int seed)
        {
            var rnd = new Random(seed);
            StageSpec stage;
            switch (rnd.Next(3)) { case 0: stage = Kit.Straight(); break; case 1: stage = Kit.Snake(); break; default: stage = Kit.Fork(); break; }
            if (rnd.Next(4) == 0) stage.TempleHp = 1 + rnd.Next(30);
            if (rnd.Next(3) == 0) stage.TimeLimitS = 5 + rnd.Next(60);
            int n = rnd.Next(26);
            var units = new List<(UnitSpec, Placement)>();
            var ids = new List<string>(Class25);
            for (int i = 0; i < n; i++)
            {
                var pts = new[] { 1, 1, 1, 1 };
                for (int k = 0; k < 16; k++)
                {
                    int s;
                    do { s = rnd.Next(4); } while (pts[s] >= 10);
                    pts[s]++;
                }
                var u = Kit.Unit(ids[i], pts[0], pts[1], pts[2], pts[3], 1 + rnd.Next(400));
                u.Skill.Trigger.Kind = TriggerKinds.All[rnd.Next(TriggerKinds.All.Length)];
                units.Add((u, new Placement { Unit = ids[i], X = rnd.Next(-500, 18500), Y = rnd.Next(-500, 18500), Facing = rnd.Next(360) }));
            }
            var types = new[] { "grunt", "runner", "brute", "archer", "mage", "shaman", "flyer", "boss_gate", "boss_dragon", "boss_lord" };
            int ng = 1 + rnd.Next(5);
            var groups = new List<SpawnGroup>();
            for (int g = 0; g < ng; g++)
            {
                string lane = stage.Map.Lanes.Count > 1 ? (rnd.Next(2) == 0 ? "alternate" : "B") : "A";
                groups.Add(Kit.Group(types[rnd.Next(types.Length)], 1 + rnd.Next(12), rnd.Next(0, 60), rnd.Next(1, 30) / 10m, lane, 1 + rnd.Next(10)));
            }
            return Kit.Bundle(stage, units, groups.ToArray());
        }
    }
}
