using System.Collections.Generic;
using System.Linq;
using Tensei.Core;
using Xunit;

namespace Tensei.Library.Tests
{
    /// <summary>The student Lua API (20-lua-api §2–§5, §7): every effect, selector, shape, hook and value rule.</summary>
    public class LibraryTests
    {
        private const string IceRing = @"-- 氷の輪: 自分のまわりの敵にダメージとスロー
function cast(me)
  local foes = me:area(""self_circle"", { radius = P.radius })
  me:damage(foes, { power = P.power })
  me:slow(foes, { pct = P.slow_pct, sec = P.slow_sec })
  me:log(""氷の輪！"")
end";

        [Fact]
        public void RegistryIsValidSortedAndHashed()
        {
            var r = LibraryRegistry.Default;
            Assert.Empty(r.Problems);
            var effects = r.Effects.Select(e => e.Name).ToList();
            foreach (var n in new[] { "damage", "dot", "heal", "hot", "shield", "slow", "stun", "knockback", "buff", "weaken", "mark", "taunt", "cleanse", "hasten_revive", "cooldown_cut", "freeze" })
                Assert.Contains(n, effects);
            Assert.Equal(effects.OrderBy(x => x, System.StringComparer.Ordinal), effects);
            Assert.Equal(12, r.Selectors.Count);
            Assert.Equal(new[] { "all", "circle", "cone", "line", "self_circle" }, r.Shapes.Select(s => s.Name).ToArray());
            Assert.Equal(5, r.Triggers.Count);
            Assert.Matches("^[0-9a-f]{16}$", r.Hash);
            Assert.Equal(r.Hash, LibraryRegistry.Build(typeof(LibraryRegistry).Assembly).Hash);
            Assert.Equal("スロー", r.JaName("effect", "slow"));
            Assert.Equal("自分中心の円", r.JaName("shape", "self_circle"));
            Assert.False(r.Find(EntryKind.Effect, "freeze").BuiltIn);
        }

        [Fact]
        public void IceRingWorkedExample()
        {
            var (s, w) = LK.Solo(IceRing, LK.P(("radius", 2), ("power", 120), ("slow_pct", 40), ("slow_sec", 3)), atk: 7);
            var g1 = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
            var g2 = w.SpawnEnemy("grunt", 1, 4500, 7500, null, null);
            var far = w.SpawnEnemy("grunt", 1, 9500, 6500, null, null);
            Assert.True(w.ForceCast(0));
            Assert.Equal(120 - 26 * 120 / 100, g1.Hp); // 26 × 120 / 100 = 31
            Assert.Equal(89, g2.Hp);
            Assert.Equal(120, far.Hp);
            Assert.Equal(40, g1.Statuses.Single(x => x.Key == StatusKey.Slow).Value);
            Assert.Equal(60, g1.Statuses.Single().ExpiresAt - s.Tick);
            var ev = LK.Drain(s);
            var cast = ev.Single(e => e.Kind == SimEventKind.SkillCast);
            Assert.Equal("circle", cast.Shape.Kind);
            Assert.Equal(2000, cast.Shape.R);
            Assert.Equal("氷の輪！", ev.Single(e => e.Kind == SimEventKind.LuaLog).Text);
            Assert.Equal(2, ev.Count(e => e.Kind == SimEventKind.Effect));
        }

        [Fact]
        public void HandlesExposeLiveReadOnlyFields()
        {
            var lua = @"function cast(me)
  local e = me:first(""nearest"", { range = 9 })
  me:log(me.kind .. "" "" .. me.id .. "" "" .. me.hp .. ""/"" .. me.max_hp .. "" "" .. me.atk .. "" "" .. me.range .. "" "" .. me.interval .. "" "" .. me.x .. "","" .. me.y .. "" "" .. me.facing)
  me:log(e.kind .. "" "" .. e.type .. "" "" .. e.name .. "" "" .. e.hp .. "" "" .. tostring(e.is_boss) .. "" "" .. e.remaining)
  local ok = e:has(""slow"")
  me:log(tostring(ok) .. "" "" .. tostring(e == me:first(""nearest"", { range = 9 })))
end";
            var (s, w) = LK.Solo(lua, facing: 90);
            w.SpawnEnemy("grunt", 1, 6500, 8500, "A", null);
            w.ForceCast(0);
            var all = LK.Drain(s);
            Assert.Empty(all.Where(e => e.Kind == SimEventKind.LuaError).Select(e => e.Text));
            var logs = all.Where(e => e.Kind == SimEventKind.LuaLog).Select(e => e.Text).ToList();
            Assert.Equal("unit me 350/350 20 2.25 1.1 5.5,6.5 90", logs[0]);
            Assert.Equal("enemy grunt 小鬼兵 120 false 14", logs[1]);
            Assert.Equal("false true", logs[2]);
        }

        [Fact]
        public void ParamsAreReadOnlyAndHandlesTooCannotBeWritten()
        {
            var (s, w) = LK.Solo("function cast(me) P.power = 5 end", LK.P(("power", 100)));
            w.ForceCast(0);
            Assert.Contains("P は書きかえられません", LK.Drain(s).Single(e => e.Kind == SimEventKind.LuaError).Text);
            var (s2, w2) = LK.Solo("function cast(me) me.hp = 1 end");
            w2.ForceCast(0);
            Assert.Contains("読み取り専用", LK.Drain(s2).Single(e => e.Kind == SimEventKind.LuaError).Text);
        }

        [Theory]
        [InlineData("me:damage(e, { power = 1200 })", "power は 1〜1000 です（1200 → 1000）")]
        [InlineData("me:slow(e, { pct = 0, sec = 3 })", "pct は 1〜80 です（0 → 1）")]
        [InlineData("me:stun(e, { sec = 9 })", "sec は 0.25〜5 です（9 → 5）")]
        public void OutOfRangeValuesAreClampedWithWarning(string call, string warn)
        {
            var (s, w) = LK.Solo("function cast(me) local e = me:first(\"nearest\", { range = 5 })\n " + call + " end");
            w.SpawnEnemy("grunt", 1, 6500, 6500, null, 100000);
            w.ForceCast(0);
            var ev = LK.Drain(s);
            Assert.Contains(ev, e => e.Kind == SimEventKind.LuaWarn && e.Text.EndsWith(warn, System.StringComparison.Ordinal));
            Assert.DoesNotContain(ev, e => e.Kind == SimEventKind.LuaError);
        }

        [Theory]
        [InlineData("me:damage(e, { power = \"lots\" })", "数が必要")]
        [InlineData("me:damage(e, {})", "power がありません")]
        [InlineData("me:heal(me, {})", "power か pct")]
        [InlineData("me:buff(me, { stat = \"luck\", pct = 10, sec = 1 })", "atk / speed / range")]
        [InlineData("me:find(\"strongest_ever\")", "知らない選び方")]
        [InlineData("me:area(\"star\", {})", "知らない範囲の形")]
        [InlineData("me:damage(42, { power = 10 })", "標的が正しくありません")]
        [InlineData("me:damage({ me, 3 }, { power = 10 })", "2番目")]
        [InlineData("local f = me.damage; f(nil, nil, { power = 10 })", "me:damage")]
        [InlineData("me:find(\"nearest\", { side = \"both\" })", "side")]
        public void StudentMistakesAreLuaErrorsThatStopTheScript(string body, string message)
        {
            var (s, w) = LK.Solo("function cast(me) local e = me:first(\"nearest\", { range = 5 })\n " + body + " end");
            w.SpawnEnemy("grunt", 1, 6500, 6500, null, 100000);
            w.ForceCast(0);
            var err = LK.Drain(s).Single(e => e.Kind == SimEventKind.LuaError);
            Assert.Contains(message, err.Text);
            Assert.Contains("skill:me:(2,", err.Text); // line number of the student's code
            Assert.True(w.Units[0].SkillStopped);
            Assert.False(w.Host.HasSkill(0));
        }

        public static IEnumerable<object[]> EffectCases()
        {
            // effect call, enemy check, ally check
            yield return new object[] { "me:dot(e, { power = 50, sec = 2 })", "dot" };
            yield return new object[] { "me:slow(e, { pct = 30, sec = 2 })", "slow" };
            yield return new object[] { "me:stun(e, { sec = 1 })", "stun" };
            yield return new object[] { "me:weaken(e, { pct = 30, sec = 2 })", "weaken" };
            yield return new object[] { "me:mark(e, { pct = 30, sec = 2 })", "mark" };
            yield return new object[] { "me:taunt(e, { sec = 2 })", "taunt" };
            yield return new object[] { "me:freeze(e, { sec = 1 })", "stun" };
            yield return new object[] { "me:hot(me, { pct = 10, sec = 2 })", "hot" };
            yield return new object[] { "me:shield(me, { pct = 20, sec = 2 })", "shield" };
            yield return new object[] { "me:buff(me, { stat = \"atk\", pct = 20, sec = 2 })", "buff" };
        }

        [Theory]
        [MemberData(nameof(EffectCases))]
        public void EachStatusEffectApplies(string call, string status)
        {
            var (s, w) = LK.Solo("function cast(me) local e = me:first(\"nearest\", { range = 5 })\n n = " + call + "\n me:log(n) end");
            var g = w.SpawnEnemy("grunt", 1, 6500, 6500, null, 100000);
            w.ForceCast(0);
            var ev = LK.Drain(s);
            Assert.DoesNotContain(ev, e => e.Kind == SimEventKind.LuaError);
            Assert.Equal("1", ev.Single(e => e.Kind == SimEventKind.LuaLog).Text);
            StatusKeys.TryParse(status, out var key);
            Assert.True(w.HasStatus(EntityRef.Enemy(g.SpawnId), key) || w.HasStatus(EntityRef.Unit(0), key));
        }

        [Fact]
        public void WrongSideAffectsNobodyWithoutError()
        {
            var (s, w) = LK.Solo("function cast(me) local e = me:first(\"nearest\", { range = 5 })\n me:log(me:heal(e, { power = 10 }) .. ' ' .. me:damage(me, { power = 10 }) .. ' ' .. me:damage(nil, { power = 10 })) end");
            w.SpawnEnemy("grunt", 1, 6500, 6500, null, 100000);
            w.ForceCast(0);
            Assert.Equal("0 0 0", LK.Drain(s).Single(e => e.Kind == SimEventKind.LuaLog).Text);
        }

        [Fact]
        public void HealShieldKnockbackCleanseCooldownCutHastenRevive()
        {
            var lua = @"function cast(me)
  local a = me:first(""nearest"", { side = ""ally"", range = 5 })
  me:heal(a, { pct = 10 })
  me:shield(a, { power = 100, sec = 3 })
  me:cleanse(a)
  me:cooldown_cut(a, { pct = 50 })
  me:knockback(me:first(""most_advanced"", { range = 4 }), { cells = 2 })
  me:hasten_revive(me:find(""down"", { side = ""ally"", range = 9 }), { sec = 5 })
end";
            var b = LK.Bundle(LK.Straight(), new[]
            {
                (LK.Unit("a", lua), LK.At("a", 5.5m, 6.5m)),
                (LK.Unit("b", null, cooldownTicks: 400), LK.At("b", 6.5m, 6.5m)),
                (LK.Unit("c", null), LK.At("c", 4.5m, 5.5m)),
            });
            var s = new Simulation(b, new LuaScriptHost());
            var w = s.World;
            w.Endless = true;
            var brute = w.SpawnEnemy("brute", 1, 12500, 12500, null, null);
            w.DealDamage(EntityRef.Enemy(brute.SpawnId), EntityRef.Unit(1), 1000); // b: 350 → 170
            w.AddStatus(EntityRef.Enemy(brute.SpawnId), EntityRef.Unit(1), StatusKey.Stun, 100, 0);
            w.DealDamage(EntityRef.Enemy(brute.SpawnId), EntityRef.Unit(2), 10000);
            var g = w.SpawnEnemy("grunt", 1, 0, 0, "A", null);
            LK.Run(s, 101); // c goes down; grunt walks 3000
            int cdBefore = w.Units[1].CdRemaining, downBefore = w.Units[2].DownTimer, progBefore = g.Progress;
            Assert.True(w.ForceCast(0));
            var ev = LK.Drain(s);
            Assert.DoesNotContain(ev, e => e.Kind == SimEventKind.LuaError);
            Assert.Equal(170 + 35, w.Units[1].Hp);
            Assert.Equal(20, SimWorld.ShieldTotal(w.Units[1]));
            Assert.False(w.HasStatus(EntityRef.Unit(1), StatusKey.Stun));
            Assert.Equal(cdBefore - cdBefore / 2, w.Units[1].CdRemaining);
            Assert.Equal(progBefore - 2000, g.Progress);
            Assert.Equal(downBefore - 100, w.Units[2].DownTimer);
        }

        [Fact]
        public void SelectorsOrderAndCount()
        {
            var lua = @"function cast(me)
  local function ids(list) local s = '' for i, h in ipairs(list) do s = s .. h.id .. ',' end return s end
  me:log(ids(me:find('most_advanced', { range = 18, count = 25 })) .. '|' .. ids(me:find('weakest', { range = 18, count = 2 })))
  me:log(ids(me:find('strongest', { range = 18, count = 1 })))
  me:log(ids(me:find('boss', { range = 18, count = 9 })) .. '|' .. ids(me:find('ranged', { range = 18, count = 9 })))
end";
            var (s, w) = LK.Solo(lua);
            var e1 = w.SpawnEnemy("grunt", 1, 0, 0, "A", null);
            var e2 = w.SpawnEnemy("archer", 1, 0, 0, "A", null);
            var e3 = w.SpawnEnemy("boss_gate", 1, 9500, 12500, null, null);
            LK.Run(s, 10); // grunt 300 lu, archer 300 lu (same speed) → tie → spawn id
            w.DealDamage(EntityRef.Unit(0), EntityRef.Enemy(e2.SpawnId), 100);
            w.ForceCast(0);
            var logs = LK.Drain(s).Where(e => e.Kind == SimEventKind.LuaLog).Select(e => e.Text).ToList();
            Assert.Equal("3,1,2,|2,1,", logs[0]);   // boss (stationary): remaining = distance to temple < lane remaining
            Assert.Equal("3,", logs[1]);
            Assert.Equal("3,|2,", logs[2]);
        }

        [Fact]
        public void LineAlongFacingAndConeAndCircleAtHandle()
        {
            var lua = @"function cast(me)
  me:log(#me:area('line', { length = 6 }) .. ' ' .. #me:area('line', { length = 6, dir = 180 }) .. ' ' .. #me:area('cone', { radius = 3, angle = 60 })
     .. ' ' .. #me:area('circle', { at = me:first('nearest', { range = 9 }), radius = 0.5 }) .. ' ' .. #me:area('circle', { at = { x = 9.5, y = 8.5 }, radius = 1 })
     .. ' ' .. #me:area('all', { side = 'ally' }))
end";
            var (s, w) = LK.Solo(lua, col: 5.5m, row: 7.5m, facing: 90); // facing right, along the lane row 8? (one row above)
            for (int i = 0; i < 4; i++) w.SpawnEnemy("grunt", 1, 6500 + 1000 * i, 7500, null, null); // in front, same row
            w.SpawnEnemy("grunt", 1, 3500, 7500, null, null); // behind
            w.ForceCast(0);
            Assert.Equal("4 0 3 1 1 1", LK.Drain(s).Single(e => e.Kind == SimEventKind.LuaLog).Text);
        }

        [Fact]
        public void LineDirTowardHandleUsesIntegerHeading()
        {
            var (s, w) = LK.Solo("function cast(me) local t = me:first('nearest', { range = 9 }); me:log(#me:area('line', { dir = t, length = 9, width = 0.5 })) end", col: 5.5m, row: 5.5m);
            w.SpawnEnemy("grunt", 1, 8500, 8500, null, null);   // nearest: heading 135°
            w.SpawnEnemy("grunt", 1, 10500, 10500, null, null); // further along the same diagonal
            w.SpawnEnemy("grunt", 1, 5500, 10500, null, null);  // off the line
            w.ForceCast(0);
            Assert.Equal("2", LK.Drain(s).Single(e => e.Kind == SimEventKind.LuaLog).Text);
        }

        [Fact]
        public void AfterLogNowAndLimits()
        {
            var lua = @"function cast(me)
  me:after(0.5, function() me:log('later ' .. me:now()) end)
  for i = 1, 5 do me:log('x' .. i) end
  me:log(string.rep('長', 50))
end";
            var (s, w) = LK.Solo(lua);
            w.ForceCast(0);
            var ev = LK.Drain(s).Concat(LK.Run(s, 12)).ToList();
            var logs = ev.Where(e => e.Kind == SimEventKind.LuaLog).Select(e => e.Text).ToList();
            Assert.Equal(new[] { "x1", "x2", "x3", "later 0.5" }, logs.ToArray());
            Assert.Contains(ev, e => e.Kind == SimEventKind.LuaWarn && e.Text.Contains("3行まで"));
            var (s2, w2) = LK.Solo("function cast(me) for i = 1, 9 do me:after(1, function() end) end end");
            w2.ForceCast(0);
            Assert.Contains("8個まで", LK.Drain(s2).Single(e => e.Kind == SimEventKind.LuaError).Text);
            var (s3, w3) = LK.Solo("function cast(me) me:log(string.rep('長', 50)) end");
            w3.ForceCast(0);
            Assert.Equal(40, LK.Drain(s3).Single(e => e.Kind == SimEventKind.LuaLog).Text.Length);
        }

        [Fact]
        public void CallLimitPerHook()
        {
            var (s, w) = LK.Solo("function cast(me) for i = 1, 100 do me:find('nearest') end end");
            w.ForceCast(0);
            Assert.Contains("処理が長すぎます", LK.Drain(s).Single(e => e.Kind == SimEventKind.LuaError).Text);
        }

        [Fact]
        public void TargetApplicationsAreTruncatedAt200()
        {
            var (s, w) = LK.Solo("function cast(me) local all = me:area('all', {}) for i = 1, 10 do me:mark(all, { pct = 1, sec = 1 }) end end");
            for (int i = 0; i < 30; i++) w.SpawnEnemy("grunt", 1, 3000 + 300 * i, 3000, null, null);
            w.ForceCast(0);
            var ev = LK.Drain(s);
            Assert.Equal(200, ev.Count(e => e.Kind == SimEventKind.StatusOn));
            Assert.Single(ev, e => e.Kind == SimEventKind.LuaWarn);
        }

        // ---------------------------------------------------------------- item hooks and caps

        [Fact]
        public void ItemHooksRunAsHolderWithCaps()
        {
            var item = LK.Item("ken", @"count = 0
function on_attack(me, t) count = count + 1; me:damage(t, { power = 300 }); me:stun(t, { sec = 1 }); me:log('hit ' .. count) end
function on_wave_start(me) me:log('start') end
function on_timer(me) me:log('timer') end", "on_attack", "on_wave_start", "on_timer");
            var b = LK.Bundle(LK.Straight(), new[] { (LK.Unit("a", null, items: "ken"), LK.At("a", 5.5m, 7.5m)), (LK.Unit("b", null, items: "ken"), LK.At("b", 6.5m, 7.5m)) }, new[] { item }, LK.Group("grunt", 1));
            var s = new Simulation(b, new LuaScriptHost());
            var ev = LK.Run(s, 160);
            Assert.Empty(ev.Where(e => e.Kind == SimEventKind.LuaError).Select(e => e.Text));
            Assert.Equal(new string[0], ev.Where(e => e.Kind == SimEventKind.LuaWarn).Select(e => e.Text).Distinct().Where(t => !t.Contains("power") && !t.Contains("stun")).ToArray());
            var logs = ev.Where(e => e.Kind == SimEventKind.LuaLog).ToList();
            Assert.Equal(2, logs.Count(e => e.Text == "start" && e.Tick == 0));
            Assert.Contains(logs, e => e.Text == "timer" && e.Tick == 40);
            // each holder has its own instance: both count from 1
            Assert.Contains(logs, e => e.Unit == "a" && e.Text == "hit 1");
            Assert.Contains(logs, e => e.Unit == "b" && e.Text == "hit 1");
            Assert.Contains(ev, e => e.Kind == SimEventKind.LuaWarn && e.Text.Contains("power は 1〜50 です"));
            Assert.Contains(ev, e => e.Kind == SimEventKind.LuaWarn && e.Text.Contains("stun は on_attack では使えません"));
            var first = ev.First(e => e.Kind == SimEventKind.Attack && e.Source.IsUnit);
            var dmg = ev.Where(e => e.Kind == SimEventKind.Damage && e.Tick == first.Tick && e.Source == first.Source).Select(e => e.Amount).ToList();
            Assert.Equal(new[] { 20, 10 }, dmg); // basic 20, then on_attack capped at 50 % → 10
        }

        [Fact]
        public void HooksListMustMatchAndDefinedHooksOnly()
        {
            var item = LK.Item("ken", "function on_attack(me, t) me:log('x') end\nfunction on_kill(me, e) me:log('kill ' .. e.hp) end", "on_attack");
            var b = LK.Bundle(LK.Straight(), new[] { (LK.Unit("a", null, items: "ken"), LK.At("a", 5.5m, 7.5m)) }, new[] { item }, LK.Group("grunt", 1));
            var s = new Simulation(b, new LuaScriptHost());
            var ev = LK.Run(s, 400);
            Assert.DoesNotContain(ev, e => e.Kind == SimEventKind.LuaLog && e.Text.StartsWith("kill", System.StringComparison.Ordinal)); // not listed in hooks
        }

        [Fact]
        public void OnKillSeesTheDeadEnemyAndOnHurtGetsAmount()
        {
            var item = LK.Item("ken", "function on_kill(me, e) me:log('kill ' .. e.hp .. ' ' .. tostring(e.alive) .. ' ' .. e.type) end\nfunction on_hurt(me, a, n) me:log('hurt ' .. n .. ' ' .. a.type) end", "on_kill", "on_hurt");
            var b = LK.Bundle(LK.Straight(), new[] { (LK.Unit("a", null, items: "ken"), LK.At("a", 5.5m, 7.5m)) }, new[] { item }, LK.Group("grunt", 1));
            var ev = LK.Run(new Simulation(b, new LuaScriptHost()), 400);
            var logs = ev.Where(e => e.Kind == SimEventKind.LuaLog).Select(e => e.Text).ToList();
            Assert.Contains("kill 0 false grunt", logs);
            Assert.Contains("hurt 8 grunt", logs);
        }

        // ---------------------------------------------------------------- error containment (20-lua-api §7)

        [Fact]
        public void OneBrokenScriptDoesNotBreakTheWaveOrOthers()
        {
            var broken = LK.Unit("bad", "function cast(me) error('わざと') end", trigger: "always", cooldownTicks: 5);
            var syntax = LK.Unit("syn", "function cast(me) me:damage( end", trigger: "always", cooldownTicks: 5);
            var good = LK.Unit("good", "function cast(me) me:log('ok') end", trigger: "always", cooldownTicks: 5);
            var b = LK.Bundle(LK.Straight(), new[] { (broken, LK.At("bad", 5.5m, 7.5m)), (syntax, LK.At("syn", 7.5m, 7.5m)), (good, LK.At("good", 9.5m, 7.5m)) }, null, LK.Group("grunt", 5));
            var r = Simulation.RunToEnd(b);
            Assert.Equal("win", r.Outcome);
            Assert.Equal(2, r.Errors.Count);
            Assert.Contains(r.Errors, e => e.Unit == "syn" && e.Hook == "load");
            Assert.Contains(r.Errors, e => e.Unit == "bad" && e.Hook == "cast" && e.Message.Contains("わざと"));
            Assert.True(r.Log.Count(l => l.Kind == "lua_log" && l.Unit == "good") > 3);
            Assert.True(r.Units.Single(u => u.Id == "bad").Damage > 0); // keeps basic-attacking
            Assert.Equal(1, r.Units.Single(u => u.Id == "bad").LuaErrors);
        }

        [Fact]
        public void DefaultUnitMinaraiSkillWorks()
        {
            const string lua = "-- 見習いの一撃\nfunction cast(me)\n  local t = me:first(\"most_advanced\")\n  if t then me:damage(t, { power = P.power }) end\nend\n";
            var (s, w) = LK.Solo(lua, LK.P(("power", 200)));
            var g = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
            w.ForceCast(0);
            Assert.Equal(80, g.Hp);
        }
    }
}
