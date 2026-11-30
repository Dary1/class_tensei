using System.Collections.Generic;
using FsCheck;
using FsCheck.Xunit;

namespace Tensei.Core.Tests
{
    /// <summary>80-test-strategy §2 property tests over random valid bundles (FsCheck drives the seeds).</summary>
    public class PropertyTests
    {
        [Property(MaxTest = 60, Arbitrary = new[] { typeof(Seeds) })]
        public bool DeterministicAcrossRunsAndSerialisation(int seed)
        {
            var b = Scenarios.RandomBundle(seed);
            var r1 = Simulation.RunToEnd(BundleJson.Clone(b));
            var r2 = Simulation.RunToEnd(BundleJson.Parse(BundleJson.Write(b)));
            return r1.FinalHash == r2.FinalHash && string.Join(",", r1.Checkpoints) == string.Join(",", r2.Checkpoints)
                && WaveResultJson.Write(r1) == WaveResultJson.Write(r2);
        }

        [Property(MaxTest = 40, Arbitrary = new[] { typeof(Seeds) })]
        public bool InvariantsHoldEveryTick(int seed)
        {
            var b = Scenarios.RandomBundle(seed);
            using (var s = new Simulation(b, NullScriptHost.Instance))
            {
                var w = s.World;
                foreach (var u in w.Units) if (u.CdRemaining != u.CooldownTicks) return false; // cooldown starts full
                int temple = w.TempleHp;
                var buf = new List<EnemyState>();
                int guard = 0;
                while (s.Phase == SimPhase.Running)
                {
                    s.Step();
                    if (++guard > Units.MaxWaveTicks + 1) return false;
                    if (w.TempleHp > temple) return false;
                    temple = w.TempleHp;
                    foreach (var u in w.Units)
                    {
                        if (u.Hp < 0 || u.Hp > u.MaxHp) return false;
                        if (u.Down && u.Hp != 0) return false;
                        if (SimWorld.ShieldTotal(u) > u.MaxHp) return false;
                        if (!w.Geometry.IsBuildable(u.X / 1000, u.Y / 1000)) return false;
                    }
                    foreach (var e in w.Enemies)
                    {
                        if (e.Hp <= 0 || e.Hp > e.MaxHp) return false; // dead enemies are removed in step 6
                        if (!e.Flying && e.Lane >= 0 && e.Progress > w.Geometry.Lanes[e.Lane].Length) return false;
                        if (e.Progress < 0) return false;
                    }
                    foreach (var sel in SelectorNames.EnemySide)
                    {
                        buf.Clear();
                        w.SelectEnemies(sel, 9000, 9000, -1, buf);
                        foreach (var e in buf) if (!e.Alive) return false;
                    }
                    buf.Clear();
                    w.SelectEnemies(SelectorNames.MostAdvanced, 9000, 9000, 4000, buf);
                    if ((buf.Count > 0 ? buf[0] : null) != w.FirstEnemy(SelectorNames.MostAdvanced, 9000, 9000, 4000)) return false;
                }
                var r = s.Result;
                return r != null && r.EndTick <= Units.MaxWaveTicks - 1 && (r.Outcome == "loss" || r.Spawned == r.Killed + r.Leaked) && r.Spawned >= r.Killed + r.Leaked
                       && (r.Outcome == "win") == (r.TempleHp > 0);
            }
        }

        public static class Seeds
        {
            public static Arbitrary<int> Int() => Arb.From(Gen.Choose(0, int.MaxValue - 1));
        }
    }
}
