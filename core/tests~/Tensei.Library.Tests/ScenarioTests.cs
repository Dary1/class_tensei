using System.Collections.Generic;
using System.Linq;
using Tensei.Core;
using Xunit;
using Xunit.Abstractions;

namespace Tensei.Library.Tests
{
    /// <summary>
    /// core-scenarios: the five conversations of spec 3.3 as executable A/B scenarios. Each shows that the placement the
    /// students talk about really makes the difference the conversation expects (10-game-rules §9).
    /// </summary>
    public class ScenarioTests
    {
        private readonly ITestOutputHelper _out;
        public ScenarioTests(ITestOutputHelper o) { _out = o; }

        private const string HealLowest = "function cast(me) local a = me:first('lowest_hp_pct', { side = 'ally', range = P.range }) if a then me:heal(a, { pct = P.pct }) end end";
        private const string Taunt = "function cast(me) me:taunt(me:area('self_circle', { radius = 3 }), { sec = 4 }) end";

        private static WaveResult Run(SimBundle b) => Simulation.RunToEnd(b);

        private static List<SimEvent> RunEvents(SimBundle b)
        {
            var s = new Simulation(b, new LuaScriptHost());
            var l = new List<SimEvent>();
            while (s.Phase == SimPhase.Running) { s.Step(); l.AddRange(s.DrainEvents()); }
            return l;
        }

        // 1 「俺が、ここで遠距離攻撃受けるから、少し離れたところにヒーラー頼む」
        [Fact]
        public void TankTakesRangedFireHealerStandsBack()
        {
            SimBundle Make(bool healer)
            {
                var units = new List<(UnitSpec, Placement)>
                {
                    (LK.Unit("tank", Taunt, hp: 10, atk: 4, range: 2, speed: 4, cooldownTicks: 100), LK.At("tank", 6.5m, 7.5m)),
                    (LK.Unit("dps", null, hp: 2, atk: 8, range: 6, speed: 4), LK.At("dps", 5.5m, 4.5m)),
                };
                if (healer) units.Add((LK.Unit("healer", HealLowest, hp: 3, atk: 6, range: 7, speed: 4, cooldownTicks: 40, trigger: "ally_hurt",
                    ps: LK.P(("pct", 40), ("range", 4))), LK.At("healer", 6.5m, 4.5m)));
                var b = LK.Bundle(LK.Straight(), units, null, LK.Group("archer", 6, 0, 1.5m, "A", 2), LK.Group("grunt", 6, 4, 1.5m, "A", 2));
                if (healer) b.Units.Single(u => u.Id == "healer").Skill.Trigger = new TriggerSpec { Kind = "ally_hurt", Pct = 80, Range = 4 };
                return b;
            }
            var withHealer = Run(Make(true));
            var alone = Run(Make(false));
            var tankA = withHealer.Units.Single(u => u.Id == "tank");
            var tankB = alone.Units.Single(u => u.Id == "tank");
            _out.WriteLine($"tank downs with healer {tankA.Downs}, alone {tankB.Downs}; healer healing {withHealer.Units.Single(u => u.Id == "healer").Healing}");
            Assert.True(tankA.Taken > 0, "the tank is the one taking the ranged fire");
            Assert.True(withHealer.Units.Single(u => u.Id == "healer").Taken < tankA.Taken / 4, "the healer standing back is not the target");
            Assert.True(withHealer.Units.Single(u => u.Id == "healer").Healing > 0);
            Assert.True(tankA.Downs < tankB.Downs || (tankA.Downs == 0 && tankB.Downs == 0 && withHealer.TempleHp >= alone.TempleHp));
            Assert.True(withHealer.TempleHp >= alone.TempleHp);
        }

        // 2 「わたしがここで範囲スロー入れて、敵とダマにするから、AOEおねがい」
        [Fact]
        public void SlowClumpsEnemiesForTheAoeAlly()
        {
            const string slow = "function cast(me) me:slow(me:area('self_circle', { radius = 2.5 }), { pct = 70, sec = 4 }) end";
            const string aoe = "function cast(me) local t = me:first('most_advanced', { range = 5 }) if t then local n = me:damage(me:area('circle', { at = t, radius = 1.5 }), { power = 100 }) me:log(n) end end";
            SimBundle Make(bool withSlow)
            {
                var units = new List<(UnitSpec, Placement)>
                {
                    (LK.Unit("aoe", aoe, hp: 5, atk: 6, range: 5, speed: 4, cooldownTicks: 80), LK.At("aoe", 9.5m, 6.5m)),
                    (LK.Unit("slow", withSlow ? slow : null, hp: 6, atk: 2, range: 6, speed: 6, cooldownTicks: 60), LK.At("slow", 7.5m, 9.5m)),
                };
                return LK.Bundle(LK.Straight(), units, null, LK.Group("runner", 16, 0, 0.6m, "A", 1));
            }
            double AvgHit(SimBundle b) { var logs = Run(b).Log.Where(l => l.Kind == "lua_log" && l.Unit == "aoe").Select(l => int.Parse(l.Text)).ToList(); return logs.Count == 0 ? 0 : logs.Average(); }
            double with = AvgHit(Make(true)), without = AvgHit(Make(false));
            _out.WriteLine($"AoE enemies per cast: with slow {with:F2}, without {without:F2}");
            Assert.True(with > without, "slowed enemies bunch up, so each AoE cast hits more of them");
        }

        // 3 「クールダウン長いけど単体火力がやばいスキル持ってるから、絶対ボスだけがここにくるように雑魚処理頼む」
        [Fact]
        public void BossKillerSavesTheBigHitForTheBoss()
        {
            const string bossOnly = "function cast(me) local b = me:first('boss', { range = 6 }) if b then me:damage(b, { power = 1000 }) end end";
            const string anyone = "function cast(me) local b = me:first('most_advanced', { range = 6 }) if b then me:damage(b, { power = 1000 }) end end";
            SimBundle Make(string killerLua)
            {
                var killer = LK.Unit("killer", killerLua, hp: 3, atk: 10, range: 6, speed: 1, cooldownTicks: 300);
                killer.Skill.Trigger = new TriggerSpec { Kind = killerLua == bossOnly ? "boss_in_range" : "enemy_in_range", Range = 6 };
                var units = new List<(UnitSpec, Placement)>
                {
                    (killer, LK.At("killer", 11.5m, 6.5m)),
                    (LK.Unit("sweep1", null, hp: 4, atk: 6, range: 4, speed: 6), LK.At("sweep1", 3.5m, 7.5m)),
                    (LK.Unit("sweep2", null, hp: 4, atk: 6, range: 4, speed: 6), LK.At("sweep2", 4.5m, 9.5m)),
                };
                return LK.Bundle(LK.Straight(), units, null, LK.Group("grunt", 12, 0, 1m, "A", 2), LK.Group("boss_gate", 1, 6, 1, "A", 1));
            }
            long BossDamageFromSkill(SimBundle b)
            {
                var ev = RunEvents(b);
                var bossIds = new HashSet<EntityRef>(ev.Where(e => e.Kind == SimEventKind.Spawn && e.Boss).Select(e => e.Target));
                // skill damage = damage events right after a skill_cast of the killer in the same tick
                var castTicks = new HashSet<int>(ev.Where(e => e.Kind == SimEventKind.SkillCast && e.Unit == "killer").Select(e => e.Tick));
                return ev.Where(e => e.Kind == SimEventKind.Damage && e.Source == EntityRef.Unit(0) && castTicks.Contains(e.Tick) && bossIds.Contains(e.Target) && e.Amount > 100).Sum(e => (long)e.Amount);
            }
            long saved = BossDamageFromSkill(Make(bossOnly)), wasted = BossDamageFromSkill(Make(anyone));
            _out.WriteLine($"skill damage on the boss: boss-only {saved}, any target {wasted}");
            Assert.True(saved > wasted, "the long-cooldown nuke must land on the boss, not on minions");
            var r = Run(Make(bossOnly));
            Assert.True(r.Units.Single(u => u.Id == "sweep1").Kills + r.Units.Single(u => u.Id == "sweep2").Kills > 0, "allies clear the minions");
        }

        // 4 「直線スキル持ってるから、ここの直線の位置は譲ってくれ」
        [Fact]
        public void LineSkillNeedsTheStraightAlongItsFacing()
        {
            const string line = "function cast(me) local n = me:damage(me:area('line', { length = 8, width = 1 }), { power = 150 }) me:log(n) end";
            SimBundle Make(decimal col, decimal row, int facing) =>
                LK.Bundle(LK.Corner(), new[] { (LK.Unit("lancer", line, hp: 6, atk: 6, range: 4, speed: 4, cooldownTicks: 60, trigger: "enemies_at_least"), LK.At("lancer", col, row, facing)) },
                    null, LK.Group("runner", 20, 0, 0.3m, "A", 3));
            double Avg(SimBundle b)
            {
                b.Units[0].Skill.Trigger = new TriggerSpec { Kind = "enemies_at_least", Count = 2, Range = 3 };
                var res = Run(b);
                Assert.Empty(res.Errors);
                var l = res.Log.Where(x => x.Kind == "lua_log").Select(x => int.Parse(x.Text)).ToList();
                return l.Count == 0 ? 0 : l.Average();
            }
            // Corner stage: the lane runs along row 4 from x 0 to 12, then turns down. The spot (13, 4) just past the
            // turn is in line with the whole straight; facing 270 (toward the entrance) the line covers it lengthwise.
            // (Standing one row beside the lane does not work with width 1: the lane centre is 1000 lu away.)
            double along = Avg(Make(13.5m, 4.5m, 270));
            double across = Avg(Make(13.5m, 4.5m, 0));
            _out.WriteLine($"enemies per line cast: facing along the straight {along:F2}, facing across {across:F2}");
            Assert.True(along > across + 1, "the line along the straight hits a column of enemies");
        }

        // 5 「円形自分中心範囲持ちだから、ここのラウンドコーナーは立たせてほしいけど、ヒーラーの射程届いててほしい」
        [Fact]
        public void SelfCircleAtTheRoundCornerWithHealerCover()
        {
            const string ring = "function cast(me) local n = me:damage(me:area('self_circle', { radius = 2 }), { power = 120 }) me:log(n) end";
            SimBundle Make(decimal col, decimal row, bool healer)
            {
                var units = new List<(UnitSpec, Placement)> { (LK.Unit("ring", ring, hp: 5, atk: 7, range: 4, speed: 4, cooldownTicks: 60), LK.At("ring", col, row)) };
                if (healer)
                {
                    var h = LK.Unit("healer", HealLowest, hp: 4, atk: 6, range: 6, speed: 4, cooldownTicks: 60, ps: LK.P(("pct", 25), ("range", 5)));
                    h.Skill.Trigger = new TriggerSpec { Kind = "ally_hurt", Pct = 80, Range = 5 };
                    units.Add((h, LK.At("healer", 8.5m, 7.5m)));
                }
                return LK.Bundle(LK.Corner(), units, null, LK.Group("runner", 24, 0, 0.4m, "A", 3), LK.Group("archer", 4, 3, 2m, "A", 3));
            }
            double Avg(WaveResult r) { var l = r.Log.Where(x => x.Kind == "lua_log" && x.Unit == "ring").Select(x => int.Parse(x.Text)).ToList(); return l.Count == 0 ? 0 : l.Average(); }
            var corner = Run(Make(11.5m, 5.5m, true));    // inside the U-turn, touching both legs of the corner
            var straight = Run(Make(7.5m, 5.5m, true));   // beside the straight part only
            _out.WriteLine($"enemies per self-circle cast: corner {Avg(corner):F2}, straight {Avg(straight):F2}; healer healing at the corner {corner.Units.Single(u => u.Id == "healer").Healing}");
            Assert.True(Avg(corner) > Avg(straight), "the round corner keeps enemies inside the circle longer");
            var noHeal = Run(Make(11.5m, 5.5m, false));
            Assert.True(corner.Units.Single(u => u.Id == "healer").Healing > 0, "the healer's range reaches the corner");
            Assert.True(corner.Units.Single(u => u.Id == "ring").Downs <= noHeal.Units.Single(u => u.Id == "ring").Downs);
        }
    }
}
