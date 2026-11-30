using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Tensei.Core.Tests
{
    /// <summary>Every rule of 10-game-rules with the doc's worked numeric examples as test cases.</summary>
    public class RuleTests
    {
        private static (Simulation sim, SimWorld w) Solo(UnitSpec u, Placement p, StageSpec stage = null, IScriptHost host = null, params SpawnGroup[] groups)
        {
            var b = Kit.Bundle(stage ?? Kit.Straight(), new[] { (u, p) }, groups);
            var s = Kit.Sim(b, host);
            return (s, s.World);
        }

        // ---------------------------------------------------------------- §4 stats, §19 worked example

        [Fact]
        public void StatsWorkedExampleMina()
        {
            var (s, _) = Solo(Kit.Unit("mina", 4, 7, 5, 4), Kit.At("mina", 5.5m, 6.5m));
            var v = s.View.Units[0];
            Assert.Equal(300, v.MaxHp);
            Assert.Equal(26, v.Atk);
            Assert.Equal(2250, v.RangeLu);
            Assert.Equal(24, v.IntervalTicks);
        }

        [Fact]
        public void StatsWorkedExampleWithItemShippuNoKutsu()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("mina", 4, 7, 5, 4, 120, "ken"), Kit.At("mina", 5.5m, 6.5m)) });
            b.Items.Add(new ItemSpec { Id = "ken", Name = "疾風の靴", Stats = new StatBlock(-1, 0, 0, 2) });
            var v = Kit.Sim(b).View.Units[0];
            Assert.Equal(20, v.IntervalTicks); // speed p=6 → 1.0 s
            Assert.Equal(250, v.MaxHp);        // hp p=3
        }

        [Theory]
        [InlineData(1, 150, 8, 1250, 30)]
        [InlineData(5, 350, 20, 2250, 22)]
        [InlineData(10, 600, 35, 3500, 12)]
        [InlineData(15, 850, 50, 4750, 8)]
        public void StatFormulaTable(int p, int hp, int atk, int range, int interval)
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a", 10, 10, 10, 10, 120, "i1", "i2"), Kit.At("a", 5.5m, 6.5m)) });
            int delta = p - 10;
            // two items of ±3 at most bring 10 to 4..16; clamp at 15 is tested by p=15 + overshoot
            b.Items.Add(new ItemSpec { Id = "i1", Stats = new StatBlock(Clamp3(delta), Clamp3(delta), Clamp3(delta), Clamp3(delta)) });
            b.Items.Add(new ItemSpec { Id = "i2", Stats = new StatBlock(Clamp3(delta - Clamp3(delta)), Clamp3(delta - Clamp3(delta)), Clamp3(delta - Clamp3(delta)), Clamp3(delta - Clamp3(delta))) });
            if (p == 1) { b.Units[0].Stats = new StatBlock(1, 1, 1, 1); b.Items.Clear(); b.Units[0].Equipped.Clear(); }
            if (p == 15) { b.Items[1].Stats = new StatBlock(3, 3, 3, 3); } // 10 + 3 + 3 = 16 → clamped to 15
            var v = Kit.Sim(b).View.Units[0];
            Assert.Equal((hp, atk, range, interval), (v.MaxHp, v.Atk, v.RangeLu, v.IntervalTicks));
        }

        private static int Clamp3(int d) => d < -3 ? -3 : d > 3 ? 3 : d;

        [Fact]
        public void OnlyEquipSlotsItemsApply()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a", 5, 5, 5, 5, 120, "i1", "i2", "i3", "i4"), Kit.At("a", 5.5m, 6.5m)) });
            foreach (var id in new[] { "i1", "i2", "i3", "i4" }) b.Items.Add(new ItemSpec { Id = id, Stats = new StatBlock(1, 0, 0, 0) });
            var v = Kit.Sim(b).View.Units[0];
            Assert.Equal(100 + 50 * 8, v.MaxHp); // 3 slots → +3
            Assert.Equal(3, v.Equipped.Count);
        }

        // ---------------------------------------------------------------- §2 placement

        [Fact]
        public void PlacementOnBuildableCellIsKept()
        {
            var (s, _) = Solo(Kit.Unit("a"), new Placement { Unit = "a", X = 5230, Y = 6120, Facing = 450 });
            var p = s.View.Units[0];
            Assert.False(p.Misplaced);
            Assert.Equal((5230, 6120, 90), (p.X, p.Y, p.Facing));
        }

        [Fact]
        public void PlacementOnLaneSnapsToNearestGrassTieSmallerRow()
        {
            var (s, _) = Solo(Kit.Unit("a"), Kit.At("a", 5.5m, 8.5m)); // centre of lane cell (5,8)
            var p = s.View.Units[0];
            Assert.True(p.Misplaced);
            Assert.Equal((5500, 7500), (p.X, p.Y)); // (5,7) and (5,9) tie → smaller row
            Assert.Equal((5500, 8500), (p.ScannedX, p.ScannedY));
        }

        [Fact]
        public void PlacementOffBoardSnapsTieSmallerRowThenCol()
        {
            var (s, _) = Solo(Kit.Unit("a"), new Placement { Unit = "a", X = -100, Y = -100 });
            var p = s.View.Units[0];
            Assert.True(p.Misplaced);
            Assert.Equal((2500, 1500), (p.X, p.Y)); // (2,1) and (1,2) tie → row 1
        }

        [Fact]
        public void MissingPlacementIsMisplaced()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a"), Kit.At("a", 5.5m, 6.5m)) });
            b.Placements.Clear();
            Assert.True(Kit.Sim(b).View.Units[0].Misplaced);
        }

        [Fact]
        public void UnsortedUnitsAreRejected()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a"), Kit.At("a", 5.5m, 6.5m)), (Kit.Unit("b"), Kit.At("b", 6.5m, 6.5m)) });
            b.Units.Reverse();
            Assert.Throws<System.ArgumentException>(() => Kit.Sim(b));
        }

        // ---------------------------------------------------------------- §11 movement, leak, §12 win

        [Fact]
        public void GruntMovesExactly600LuPerSecondAndLeaks()
        {
            var b = Kit.Bundle(Kit.Straight(), new (UnitSpec, Placement)[0], Kit.Group("grunt", 1));
            var s = Kit.Sim(b);
            s.Step();
            Assert.Equal(30, s.View.Enemies[0].Progress);
            Kit.Run(s, 19);
            Assert.Equal(600, s.View.Enemies[0].Progress);
            Assert.Equal(500 + 600, s.View.Enemies[0].X);
            var r = new Simulation(b, NullScriptHost.Instance).RunToEndInstance();
            Assert.Equal("win", r.Outcome);
            Assert.Equal(19, r.TempleHp);
            Assert.Equal(1, r.Leaked);
            Assert.Equal(466, r.EndTick); // 14000 lu / 30 per tick → reached on the 467th tick
        }

        [Fact]
        public void FractionalSpeedAccumulatesExactly()
        {
            var b = Kit.Bundle(Kit.Straight(), new (UnitSpec, Placement)[0], Kit.Group("boss_dragon", 1));
            var s = Kit.Sim(b);
            s.Step();
            Assert.Equal(17, s.View.Enemies[0].Progress); // 350/20 = 17.5 → 17, remainder carried
            s.Step();
            Assert.Equal(35, s.View.Enemies[0].Progress);
            Kit.Run(s, 18);
            Assert.Equal(350, s.View.Enemies[0].Progress);
        }

        [Fact]
        public void SlowUsesMaxInstanceAndWorkedExample()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a"), Kit.At("a", 2.5m, 2.5m)) }, Kit.Group("grunt", 1));
            var s = Kit.Sim(b);
            s.Step(); // spawned, moved 30
            var w = s.World;
            var e = EntityRef.Enemy(w.Enemies[0].SpawnId);
            Assert.True(w.AddStatus(EntityRef.Unit(0), e, StatusKey.Slow, 60, 20));
            Assert.True(w.AddStatus(EntityRef.Unit(0), e, StatusKey.Slow, 60, 40));
            int before = w.Enemies[0].Progress;
            Kit.Run(s, 20);
            Assert.Equal(before + 360, w.Enemies[0].Progress); // 600 × 60 % = 360 lu/s (氷の輪 example)
        }

        [Fact]
        public void LevelScaling()
        {
            var b = Kit.Bundle(Kit.Straight(), new (UnitSpec, Placement)[0]);
            var w = Kit.Sim(b).World;
            var e3 = w.SpawnEnemy("grunt", 3, 5000, 5000, null, null);
            var e11 = w.SpawnEnemy("grunt", 11, 5000, 5000, null, null);
            Assert.Equal((156, 8), (e3.MaxHp, e3.Atk));     // 120×130/100, 8×112/100 = 8.96 → 8
            Assert.Equal((300, 12), (e11.MaxHp, e11.Atk));  // 120×250/100, 8×160/100
        }

        // ---------------------------------------------------------------- §5 basic attack, enemy stop/attack, kill

        [Fact]
        public void BasicAttackDuelWorkedOut()
        {
            // unit 5/5/5/5 at (5.5, 7.5), one row above the lane; grunt walks along row 8
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a"), Kit.At("a", 5.5m, 7.5m)) }, Kit.Group("grunt", 1));
            var s = Kit.Sim(b);
            var ev = Kit.RunCollect(s, 400);
            var unitAttacks = ev.Where(x => x.Kind == SimEventKind.Attack && x.Source.IsUnit).Select(x => x.Tick).ToList();
            var gruntAttacks = ev.Where(x => x.Kind == SimEventKind.Attack && x.Source.IsEnemy).Select(x => x.Tick).ToList();
            Assert.Equal(new[] { 91, 113, 135, 157, 179, 201 }, unitAttacks); // in range from x ≥ 3209; interval 22
            Assert.Equal(new[] { 139, 159, 179, 199 }, gruntAttacks);          // stops at x ≥ 4670; 1.0 s interval
            Assert.Equal(350 - 4 * 8, s.View.Units[0].Hp);
            var kill = ev.Single(x => x.Kind == SimEventKind.Kill);
            Assert.Equal(201, kill.Tick);
            Assert.Equal(EntityRef.Unit(0), kill.Source);
            Assert.Equal("win", s.Result.Outcome);
            Assert.Equal(20, s.Result.TempleHp);
            var ur = s.Result.Units[0];
            Assert.Equal((120L, 32L, 1, 0), (ur.Damage, ur.Taken, ur.Kills, ur.Casts));
            Assert.Equal(152, ur.MvpScore);
            Assert.Equal("a", s.Result.Mvp);
        }

        [Fact]
        public void RunnerNeverStops()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a", 10, 1, 1, 1), Kit.At("a", 5.5m, 7.5m)) }, Kit.Group("runner", 1));
            var s = Kit.Sim(b);
            var r = s.RunToEndInstance();
            Assert.Equal(1, r.Leaked);
            Assert.True(r.Units[0].Taken > 0); // it attacked while moving
        }

        // ---------------------------------------------------------------- §9 damage

        [Fact]
        public void MitigationWorkedExampleBruteDef30Mark20()
        {
            var (s, w) = Solo(Kit.Unit("a", 1, 10, 4, 5), Kit.At("a", 5.5m, 6.5m)); // atk p=10 → 35
            var brute = w.SpawnEnemy("brute", 1, 6500, 6500, null, null);
            var e = EntityRef.Enemy(brute.SpawnId);
            Assert.Equal(24, w.DealDamage(EntityRef.Unit(0), e, 100)); // 35 → ×70/100 = 24
            Assert.True(w.AddStatus(EntityRef.Unit(0), e, StatusKey.Mark, 100, 20));
            Assert.Equal(28, w.DealDamage(EntityRef.Unit(0), e, 100)); // 24 ×120/100 = 28
        }

        [Fact]
        public void SkillWorkedExampleIceRingDamage()
        {
            var (s, w) = Solo(Kit.Unit("mina", 4, 7, 5, 4), Kit.At("mina", 5.5m, 6.5m));
            var g = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
            Assert.Equal(31, w.DealDamage(EntityRef.Unit(0), EntityRef.Enemy(g.SpawnId), 120)); // 26 × 120 / 100
        }

        [Fact]
        public void DamageIsAtLeastOneAndCappedAtRemainingHp()
        {
            var (s, w) = Solo(Kit.Unit("a", 5, 1, 9, 5), Kit.At("a", 5.5m, 6.5m)); // atk 8
            var g = w.SpawnEnemy("brute", 1, 6500, 6500, null, 5);
            var e = EntityRef.Enemy(g.SpawnId);
            Assert.Equal(1, w.DealDamage(EntityRef.Unit(0), e, 1)); // 8×1/100 = 0 → max(1)
            Assert.Equal(4, w.DealDamage(EntityRef.Unit(0), e, 1000)); // capped at the 4 HP left
            Assert.Equal(0, g.Hp);
            Assert.False(w.IsAlive(e));
            Assert.Equal(0, w.DealDamage(EntityRef.Unit(0), e, 100));
        }

        [Fact]
        public void WeakenReducesEnemyAttack()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 5.5m, 6.5m));
            var g = w.SpawnEnemy("brute", 1, 6500, 6500, null, null); // atk 18
            var e = EntityRef.Enemy(g.SpawnId);
            w.AddStatus(EntityRef.Unit(0), e, StatusKey.Weaken, 100, 50);
            Assert.Equal(9, w.DealDamage(e, EntityRef.Unit(0), 100));
            w.AddStatus(EntityRef.Unit(0), e, StatusKey.Weaken, 100, 99);
            Assert.Equal(1, w.DealDamage(e, EntityRef.Unit(0), 100)); // max(1)
        }

        [Fact]
        public void WrongSideAffectsNobody()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 5.5m, 6.5m));
            var g = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
            Assert.Equal(0, w.Heal(EntityRef.Unit(0), EntityRef.Enemy(g.SpawnId), 10));
            Assert.False(w.AddStatus(EntityRef.Unit(0), EntityRef.Unit(0), StatusKey.Slow, 10, 10));
            Assert.False(w.AddStatus(EntityRef.Unit(0), EntityRef.Enemy(g.SpawnId), StatusKey.Hot, 10, 10));
            Assert.Equal(0, w.DealDamage(EntityRef.Unit(0), EntityRef.Unit(0), 100));
        }

        // ---------------------------------------------------------------- §8 statuses

        [Fact]
        public void ShieldAbsorbsOldestFirstAndTotalIsCappedAtMaxHp()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 5.5m, 6.5m)); // max HP 350
            var u = EntityRef.Unit(0);
            Assert.Equal(100, w.AddShield(u, u, 100, 200));
            Assert.Equal(250, w.AddShield(u, u, 300, 200)); // total ≤ 350
            Assert.Equal(0, w.AddShield(u, u, 10, 200));
            var g = w.SpawnEnemy("brute", 1, 6500, 6500, null, null);
            int lost = w.DealDamage(EntityRef.Enemy(g.SpawnId), u, 666); // 18×666/100 = 119
            Assert.Equal(0, lost);
            Assert.Equal(350, w.Units[0].Hp);
            Assert.Equal(350 - 119, SimWorld.ShieldTotal(w.Units[0]));
            Assert.Single(w.Units[0].Statuses); // the first (100) was used up and removed
            Assert.Equal(119, w.Units[0].Stats.Shield); // credited to the caster
        }

        [Fact]
        public void DotFiresEverySecondIncludingExpiryTick()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 2.5m, 2.5m));
            var g = w.SpawnEnemy("grunt", 1, 9500, 12500, null, null);
            var e = EntityRef.Enemy(g.SpawnId);
            Assert.True(w.AddStatus(EntityRef.Unit(0), e, StatusKey.Dot, 60, 10)); // 3 s, 10 per second
            Kit.Run(s, 70);
            Assert.Equal(120 - 30, g.Hp);
            Assert.Empty(g.Statuses);
            Assert.Equal(30, w.Units[0].Stats.Damage);
        }

        [Fact]
        public void HotHealsEverySecond()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 2.5m, 2.5m));
            var g = w.SpawnEnemy("brute", 1, 9500, 12500, null, null);
            w.DealDamage(EntityRef.Enemy(g.SpawnId), EntityRef.Unit(0), 1000); // 180
            Assert.Equal(170, w.Units[0].Hp);
            w.AddStatus(EntityRef.Unit(0), EntityRef.Unit(0), StatusKey.Hot, 40, 25);
            Kit.Run(s, 45);
            Assert.Equal(220, w.Units[0].Hp);
            Assert.Equal(50, w.Units[0].Stats.Healing);
        }

        [Fact]
        public void StunKeepsMaxRemainingAndBlocksAttacksButNotCooldown()
        {
            var host = new DelegateHost();
            var u = Kit.Unit("a", cooldownTicks: 30);
            u.Skill.Trigger.Kind = "always";
            host.Skills["a"] = (w, me) => { };
            var b = Kit.Bundle(Kit.Straight(), new[] { (u, Kit.At("a", 5.5m, 7.5m)) });
            var s = Kit.Sim(b, host);
            var w0 = s.World;
            var g = w0.SpawnEnemy("grunt", 1, 5500, 8500, null, 100000);
            w0.AddStatus(EntityRef.Enemy(g.SpawnId), EntityRef.Unit(0), StatusKey.Stun, 20, 0);
            w0.AddStatus(EntityRef.Enemy(g.SpawnId), EntityRef.Unit(0), StatusKey.Stun, 10, 0); // max(remaining) keeps 20
            Assert.Single(w0.Units[0].Statuses);
            var ev = Kit.RunCollect(s, 40);
            Assert.DoesNotContain(ev, x => x.Kind == SimEventKind.Attack && x.Source.IsUnit && x.Tick < 20);
            Assert.Contains(ev, x => x.Kind == SimEventKind.Attack && x.Source.IsUnit && x.Tick == 20);
            Assert.Equal(new[] { "29:cast:a" }, host.Calls.ToArray()); // cooldown counted down through the stun
        }

        [Fact]
        public void BuffSumsAndCapsAt100Percent()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 5.5m, 6.5m)); // atk 20, range 2250, interval 22
            var u = EntityRef.Unit(0);
            w.AddStatus(u, u, StatusKey.Buff, 100, 60, BuffStat.Atk);
            w.AddStatus(u, u, StatusKey.Buff, 100, 60, BuffStat.Atk);
            w.AddStatus(u, u, StatusKey.Buff, 100, 50, BuffStat.Speed);
            w.AddStatus(u, u, StatusKey.Buff, 100, 20, BuffStat.Range);
            var v = s.View.Units[0];
            Assert.Equal(40, v.Atk);            // +120 % capped at +100 %
            Assert.Equal(14, v.IntervalTicks);  // 22 × 100 / 150
            Assert.Equal(2700, v.RangeLu);
        }

        [Fact]
        public void InstancesPerKeyAreCappedAtEight()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 5.5m, 6.5m));
            var g = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
            for (int i = 1; i <= 10; i++) w.AddStatus(EntityRef.Unit(0), EntityRef.Enemy(g.SpawnId), StatusKey.Slow, 100, i);
            Assert.Equal(8, g.Statuses.Count);
            Assert.Equal(3, g.Statuses.Min(x => x.Value)); // oldest (1, 2) dropped
        }

        [Fact]
        public void StatusExpiresAtStartOfTickTPlusD()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 2.5m, 2.5m));
            var g = w.SpawnEnemy("grunt", 1, 9500, 12500, null, null);
            int t0 = s.Tick;
            w.AddStatus(EntityRef.Unit(0), EntityRef.Enemy(g.SpawnId), StatusKey.Mark, 10, 20);
            var ev = Kit.RunCollect(s, 12);
            Assert.Equal(t0 + 10, ev.Single(x => x.Kind == SimEventKind.StatusOff).Tick);
        }

        [Fact]
        public void BossRules()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 5.5m, 6.5m));
            var boss = w.SpawnEnemy("boss_gate", 1, 6500, 6500, null, null);
            var e = EntityRef.Enemy(boss.SpawnId);
            var u = EntityRef.Unit(0);
            Assert.True(w.AddStatus(u, e, StatusKey.Stun, 40, 0)); // → slow 50 % for 20 ticks
            Assert.Single(boss.Statuses);
            Assert.Equal((StatusKey.Slow, 50, 20), (boss.Statuses[0].Key, boss.Statuses[0].Value, boss.Statuses[0].ExpiresAt - s.Tick));
            Assert.True(w.AddStatus(u, e, StatusKey.Slow, 40, 80));
            Assert.Equal(30, boss.Statuses[1].Value); // slow capped at 30 for bosses
            Assert.False(w.AddStatus(u, e, StatusKey.Taunt, 40, 0));
            Assert.False(w.Knockback(u, e, 1000));
        }

        [Fact]
        public void TauntLatestWinsAndOverridesNearest()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a"), Kit.At("a", 5.5m, 7.5m)), (Kit.Unit("b"), Kit.At("b", 5.5m, 9.5m)) });
            var s = Kit.Sim(b);
            var w = s.World;
            var g = w.SpawnEnemy("grunt", 1, 5500, 8500, null, 100000); // a and b both 1000 away: tie → a
            w.AddStatus(EntityRef.Unit(0), EntityRef.Enemy(g.SpawnId), StatusKey.Taunt, 100, 0);
            w.AddStatus(EntityRef.Unit(1), EntityRef.Enemy(g.SpawnId), StatusKey.Taunt, 100, 0);
            Assert.Single(g.Statuses);
            var ev = Kit.RunCollect(s, 1);
            Assert.Equal(EntityRef.Unit(1), ev.First(x => x.Kind == SimEventKind.Attack && x.Source.IsEnemy).Target);
        }

        [Fact]
        public void StrictSpec36RulesIgnoreTauntForTargeting()
        {
            // REQ-0017: rules switch target_override_effects = false → spec 3.6 strictly (nearest unit in range).
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a"), Kit.At("a", 5.5m, 7.5m)), (Kit.Unit("b"), Kit.At("b", 5.5m, 9.5m)) });
            b.Rules.TargetOverrideEffects = false;
            var s = Kit.Sim(b);
            var w = s.World;
            var g = w.SpawnEnemy("grunt", 1, 5500, 8500, null, 100000); // a and b both 1000 away: tie → a
            w.AddStatus(EntityRef.Unit(1), EntityRef.Enemy(g.SpawnId), StatusKey.Taunt, 100, 0);
            Assert.Single(g.Statuses);                                  // the status is still applied (visible) …
            var ev = Kit.RunCollect(s, 1);
            Assert.Equal(EntityRef.Unit(0), ev.First(x => x.Kind == SimEventKind.Attack && x.Source.IsEnemy).Target);   // … but the nearest wins
        }

        [Fact]
        public void TargetOverrideSwitchIsOmittedFromBundleJsonWhileOnAndRoundTripsWhenOff()
        {
            var r = RulesConfig.CreateDefault();
            Assert.True(r.TargetOverrideEffects);
            Assert.DoesNotContain("target_override_effects", CanonicalJson.Serialize(r, false));   // old bundles/hashes unchanged
            r.TargetOverrideEffects = false;
            var json = CanonicalJson.Serialize(r, false);
            Assert.Contains("\"target_override_effects\":false", json);
            Assert.False(CanonicalJson.Deserialize<RulesConfig>(json).TargetOverrideEffects);
            Assert.True(CanonicalJson.Deserialize<RulesConfig>("{}").TargetOverrideEffects);
        }

        [Fact]
        public void KnockbackMovesBackAlongLaneNotBelowZero()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a"), Kit.At("a", 2.5m, 2.5m)) }, Kit.Group("grunt", 1));
            var s = Kit.Sim(b);
            Kit.Run(s, 100);
            var g = s.World.Enemies[0];
            Assert.Equal(3000, g.Progress);
            s.World.Knockback(EntityRef.Unit(0), EntityRef.Enemy(g.SpawnId), 1500);
            Assert.Equal((1500, 2000), (g.Progress, g.X));
            s.World.Knockback(EntityRef.Unit(0), EntityRef.Enemy(g.SpawnId), 5000);
            Assert.Equal(0, g.Progress);
        }

        // ---------------------------------------------------------------- §6 cooldown, triggers

        [Fact]
        public void SkillStartsOnFullCooldownAndRepeatsEveryCooldown()
        {
            var host = new DelegateHost();
            var u = Kit.Unit("a", cooldownTicks: 40);
            u.Skill.Trigger.Kind = "always";
            host.Skills["a"] = (w, me) => { };
            var s = Kit.Sim(Kit.Bundle(Kit.Straight(), new[] { (u, Kit.At("a", 5.5m, 6.5m)) }), host);
            s.World.Endless = true;
            Assert.Equal(40, s.View.Units[0].CdRemaining);
            Kit.Run(s, 130);
            Assert.Equal(new[] { "39:cast:a", "79:cast:a", "119:cast:a" }, host.Calls.ToArray());
        }

        [Theory]
        [InlineData("enemy_in_range", null, null, null, 1, true)]
        [InlineData("enemies_at_least", 3, null, null, 2, false)]
        [InlineData("enemies_at_least", 3, null, null, 3, true)]
        [InlineData("enemy_in_range", null, "1", null, 1, false)]  // range 1 マス: enemy 2000 away (+250 hr) not reached
        [InlineData("enemy_in_range", null, "1.75", null, 1, true)]
        [InlineData("boss_in_range", null, null, null, 3, false)]
        [InlineData("always", null, null, null, 0, true)]
        [InlineData("test_always", null, null, null, 0, true)]     // extension trigger via the host
        [InlineData("unknown_kind", null, null, null, 3, false)]
        public void Triggers(string kind, int? count, string range, int? pct, int enemies, bool fires)
        {
            var host = new DelegateHost();
            var u = Kit.Unit("a", cooldownTicks: 1);
            u.Skill.Trigger = new TriggerSpec { Kind = kind, Count = count, Range = range == null ? (decimal?)null : decimal.Parse(range, System.Globalization.CultureInfo.InvariantCulture), Pct = pct };
            host.Skills["a"] = (w, me) => { };
            var s = Kit.Sim(Kit.Bundle(Kit.Straight(), new[] { (u, Kit.At("a", 5.5m, 5.5m)) }), host);
            s.World.Endless = true;
            for (int i = 0; i < enemies; i++) s.World.SpawnEnemy("grunt", 1, 5500 + 2000, 5500, null, 100000);
            Kit.Run(s, 2);
            Assert.Equal(fires, host.Calls.Count > 0);
        }

        [Fact]
        public void AllyHurtTrigger()
        {
            var host = new DelegateHost();
            var u = Kit.Unit("a", cooldownTicks: 1);
            u.Skill.Trigger = new TriggerSpec { Kind = "ally_hurt", Pct = 50, Range = 3 };
            host.Skills["a"] = (w, me) => { };
            var b = Kit.Bundle(Kit.Straight(), new[] { (u, Kit.At("a", 5.5m, 5.5m)), (Kit.Unit("b"), Kit.At("b", 7.5m, 5.5m)) });
            var s = Kit.Sim(b, host);
            s.World.Endless = true;
            var g = s.World.SpawnEnemy("brute", 1, 12500, 12500, null, null);
            s.World.DealDamage(EntityRef.Enemy(g.SpawnId), EntityRef.Unit(1), 1000); // 180 of 350 → 170 = 48 %
            Kit.Run(s, 2);
            Assert.NotEmpty(host.Calls);
        }

        // ---------------------------------------------------------------- §10 down and revive

        [Fact]
        public void DownForTwelveSecondsThenReviveFullHpAndFullCooldown()
        {
            var host = new DelegateHost();
            var u = Kit.Unit("a", cooldownTicks: 100);
            host.Skills["a"] = (w, me) => { };
            var s = Kit.Sim(Kit.Bundle(Kit.Straight(), new[] { (u, Kit.At("a", 5.5m, 5.5m)) }), host);
            var w0 = s.World;
            w0.Endless = true;
            var g = w0.SpawnEnemy("brute", 1, 12500, 12500, null, null);
            w0.AddStatus(EntityRef.Unit(0), EntityRef.Unit(0), StatusKey.Buff, 1000, 10, BuffStat.Atk);
            w0.DealDamage(EntityRef.Enemy(g.SpawnId), EntityRef.Unit(0), 10000);
            var ev = Kit.RunCollect(s, 300);
            var down = ev.Single(x => x.Kind == SimEventKind.Down);
            var rev = ev.Single(x => x.Kind == SimEventKind.Revive);
            Assert.Equal(0, down.Tick);
            Assert.Equal(240, rev.Tick - down.Tick);
            Assert.Empty(w0.Units[0].Statuses); // cleared on down
            Assert.Equal(350, w0.Units[0].Hp);
            Assert.Equal(100 - 1 - (299 - 240), w0.Units[0].CdRemaining); // full at revive, decremented in the same step 2
            Assert.Equal(1, s.World.Units[0].Stats.Downs);
        }

        [Fact]
        public void DownUnitsAreNotTargetedAndHealCannotRevive()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 5.5m, 5.5m));
            w.Endless = true;
            var g = w.SpawnEnemy("brute", 1, 5500, 6500, null, null);
            w.DealDamage(EntityRef.Enemy(g.SpawnId), EntityRef.Unit(0), 10000);
            s.Step();
            Assert.True(w.Units[0].Down);
            Assert.Equal(0, w.Heal(EntityRef.Unit(0), EntityRef.Unit(0), 100));
            Assert.True(w.HastenRevive(EntityRef.Unit(0), EntityRef.Unit(0), 200));
            Assert.Equal(40, w.Units[0].DownTimer); // went down this tick (240), not decremented yet
            var ev = Kit.RunCollect(s, 30);
            Assert.DoesNotContain(ev, x => x.Kind == SimEventKind.Attack && x.Source.IsEnemy);
        }

        // ---------------------------------------------------------------- §11 enemy specials

        [Fact]
        public void MageSplashHitsUnitsAroundTarget()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("a", 10, 1, 1, 8), Kit.At("a", 5.5m, 6.5m)), (Kit.Unit("b", 10, 1, 1, 8), Kit.At("b", 6.5m, 6.5m)), (Kit.Unit("c", 10, 1, 1, 8), Kit.At("c", 9.5m, 4.5m)) });
            var s = Kit.Sim(b);
            s.World.SpawnEnemy("mage", 1, 5500, 8500, null, 100000);
            Kit.Run(s, 1);
            Assert.Equal((588, 588, 600), (s.View.Units[0].Hp, s.View.Units[1].Hp, s.View.Units[2].Hp));
        }

        [Fact]
        public void ShamanHealsNearbyEnemiesEveryThreeSeconds()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 2.5m, 15.5m));
            w.Endless = true;
            var sh = w.SpawnEnemy("shaman", 1, 9500, 12500, null, null);
            var g = w.SpawnEnemy("grunt", 1, 10500, 12500, null, null);
            w.DealDamage(EntityRef.Unit(0), EntityRef.Enemy(g.SpawnId), 300); // 60
            Kit.Run(s, 60);
            Assert.Equal(60 + 15, g.Hp);
            Kit.Run(s, 60);
            Assert.Equal(60 + 30, g.Hp);
        }

        [Fact]
        public void GateBossStunPulseEveryTenSeconds()
        {
            var (s, w) = Solo(Kit.Unit("a"), Kit.At("a", 5.5m, 5.5m));
            w.Endless = true;
            int t0 = s.Tick;
            w.SpawnEnemy("boss_gate", 1, 6500, 6500, null, null);
            var ev = Kit.RunCollect(s, 210);
            var stun = ev.Where(x => x.Kind == SimEventKind.StatusOn && x.Status == "stun").ToList();
            Assert.Single(stun);
            Assert.Equal(t0 + 199, stun[0].Tick);
            Assert.Equal(30, stun[0].Duration);
        }

        [Fact]
        public void LordSummonsFourGruntsNextTick()
        {
            var b = Kit.Bundle(Kit.Snake(), new (UnitSpec, Placement)[0], Kit.Group("boss_lord", 1));
            var s = Kit.Sim(b);
            var ev = Kit.RunCollect(s, 302);
            var summon = ev.Single(x => x.Kind == SimEventKind.Summon);
            Assert.Equal(299, summon.Tick);
            var spawns = ev.Where(x => x.Kind == SimEventKind.Spawn && x.EnemyType == "grunt").ToList();
            Assert.Equal(4, spawns.Count);
            Assert.All(spawns, x => Assert.Equal(300, x.Tick));
            var lord = s.World.Enemies[0];
            Assert.All(s.World.Enemies.Skip(1), g => Assert.True(g.Progress >= lord.Progress - 300 && g.Lane == lord.Lane));
        }

        [Fact]
        public void FlyerFliesStraightToTempleCentre()
        {
            var b = Kit.Bundle(Kit.Snake(), new (UnitSpec, Placement)[0], Kit.Group("flyer", 1));
            var s = Kit.Sim(b);
            var w = s.World;
            s.Step();
            var f = w.Enemies[0];
            Assert.True(f.Flying);
            int total = (int)IntMath.Isqrt(IntMath.Dist2(2500, 500, 13000, 12000));
            var r = s.RunToEndInstance();
            Assert.Equal(1, r.Leaked);
            Assert.Equal((total + 44) / 45 - 1, r.EndTick); // 900 lu/s = 45 per tick
        }

        // ---------------------------------------------------------------- §12 temple, time limit

        [Fact]
        public void LossWhenTempleFalls()
        {
            var st = Kit.Straight();
            st.TempleHp = 1;
            var r = Simulation.RunToEnd(Kit.Bundle(st, new (UnitSpec, Placement)[0], Kit.Group("grunt", 3, 0, 1)));
            Assert.Equal("loss", r.Outcome);
            Assert.Equal(0, r.TempleHp);
            Assert.Equal(1, r.Leaked);
        }

        [Fact]
        public void TimeLimitLeaksEveryoneThenEvaluates()
        {
            var st = Kit.Snake();
            st.TimeLimitS = 10;
            var r = Simulation.RunToEnd(Kit.Bundle(st, new (UnitSpec, Placement)[0], Kit.Group("grunt", 3, 0, 1), Kit.Group("brute", 1, 2)));
            Assert.Equal(199, r.EndTick);
            Assert.Equal(4, r.Leaked);
            Assert.Equal(20 - 3 - 2, r.TempleHp);
            Assert.Equal("win", r.Outcome);
        }

        [Fact]
        public void DefaultTimeLimitIsLastSpawnPlus120sCappedAt600()
        {
            var st = Kit.Snake();
            var s = Kit.Sim(Kit.Bundle(st, new (UnitSpec, Placement)[0], Kit.Group("grunt", 2, 10, 5)));
            Assert.Equal(300 + 2400 - 1, s.World.LastTick);
            var st2 = Kit.Snake();
            var s2 = Kit.Sim(Kit.Bundle(st2, new (UnitSpec, Placement)[0], Kit.Group("grunt", 1, 480)));
            Assert.Equal(12000 - 1, s2.World.LastTick);
        }

        [Fact]
        public void AlternateLanesRoundRobinByIndex()
        {
            var b = Kit.Bundle(Kit.Fork(), new (UnitSpec, Placement)[0], Kit.Group("grunt", 4, 0, 1, "alternate"));
            var s = Kit.Sim(b);
            Kit.Run(s, 61);
            Assert.Equal(new[] { 0, 1, 0, 1 }, s.World.Enemies.Select(e => e.Lane).ToArray());
        }

        // ---------------------------------------------------------------- §16 tick order, hooks

        [Fact]
        public void TickOrderDeferredBeforeUnitsAndHooks()
        {
            var host = new DelegateHost();
            var u = Kit.Unit("a", 5, 5, 5, 5, 20, "it");
            u.Skill.Trigger.Kind = "always";
            host.Skills["a"] = (w, me) => host.After(5, () => { });
            host.Hooks["it/on_wave_start"] = (w, me, arg, amt) => { };
            host.Hooks["it/on_skill"] = (w, me, arg, amt) => { };
            host.Hooks["it/on_timer"] = (w, me, arg, amt) => { };
            host.Hooks["it/on_attack"] = (w, me, arg, amt) => { };
            host.Hooks["it/on_kill"] = (w, me, arg, amt) => Assert.Equal(0, w.HpOf(arg));
            var b = Kit.Bundle(Kit.Straight(), new[] { (u, Kit.At("a", 5.5m, 7.5m)) }, Kit.Group("grunt", 1));
            b.Items.Add(new ItemSpec { Id = "it", Hooks = new List<string> { "on_wave_start", "on_skill", "on_timer", "on_attack", "on_kill" }, TimerSec = 2 });
            var s = Kit.Sim(b, host);
            s.RunToEndInstance();
            var c = host.Calls;
            Assert.Equal("0:on_wave_start:a:-:0", c[0]);
            Assert.Equal("19:cast:a", c[1]);
            Assert.Equal("19:on_skill:a:-:0", c[2]);
            Assert.Equal("24:deferred", c[3]);
            Assert.Contains("40:on_timer:a:-:0", c);
            Assert.Contains(c, x => x.StartsWith("91:on_attack:a:e1", System.StringComparison.Ordinal));
            Assert.Contains(c, x => x.StartsWith("201:on_kill:a:e1", System.StringComparison.Ordinal));
        }

        [Fact]
        public void OnHurtOncePerTickWithHpLost()
        {
            var host = new DelegateHost();
            var u = Kit.Unit("a", 5, 5, 5, 5, 20, "it");
            host.Hooks["it/on_hurt"] = (w, me, arg, amt) => { };
            var b = Kit.Bundle(Kit.Straight(), new[] { (u, Kit.At("a", 5.5m, 5.5m)) });
            b.Items.Add(new ItemSpec { Id = "it", Hooks = new List<string> { "on_hurt" } });
            var s = Kit.Sim(b, host);
            var g = s.World.SpawnEnemy("brute", 1, 12500, 12500, null, null);
            s.World.DealDamage(EntityRef.Enemy(g.SpawnId), EntityRef.Unit(0), 100);
            s.World.DealDamage(EntityRef.Enemy(g.SpawnId), EntityRef.Unit(0), 100);
            Assert.Equal(new[] { "0:on_hurt:a:e1:18" }, host.Calls.ToArray());
        }

        [Fact]
        public void LuaErrorReportMarksSkillStoppedAndIsInResult()
        {
            var host = new DelegateHost();
            var u = Kit.Unit("a", cooldownTicks: 5);
            u.Skill.Trigger.Kind = "always";
            host.Skills["a"] = (w, me) => w.ReportScriptError(me.Slot, "skill:a", "cast", "boom");
            var st = Kit.Straight();
            st.TimeLimitS = 1;
            var s = Kit.Sim(Kit.Bundle(st, new[] { (u, Kit.At("a", 5.5m, 5.5m)) }, Kit.Group("grunt", 1)), host);
            var r = s.RunToEndInstance();
            Assert.True(s.View.Units[0].SkillStopped);
            Assert.Equal("boom", r.Errors[0].Message);
            Assert.Equal("lua_error", r.Log[0].Kind);
        }
    }
}
