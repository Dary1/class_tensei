using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tensei.Core;
using Xunit;

namespace Tensei.Library.Tests
{
    /// <summary>Lua golden bundles (written to tests/golden with TENSEI_GOLDEN_WRITE=1; replayed by Tensei.Core.Tests).</summary>
    public class LuaGoldenTests
    {
        private static string GoldenDir()
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "Tensei.sln"))) d = d.Parent;
            return Path.Combine(d.FullName, "tests", "golden");
        }

        private const string IceRing = "function cast(me)\n  local foes = me:area(\"self_circle\", { radius = P.radius })\n  me:damage(foes, { power = P.power })\n  me:slow(foes, { pct = P.slow_pct, sec = P.slow_sec })\n  me:log(\"氷の輪！\")\nend\n";
        private const string Heal = "function cast(me)\n  local a = me:first(\"lowest_hp_pct\", { side = \"ally\", range = P.range })\n  if a then me:heal(a, { pct = P.pct }) end\nend\n";
        private const string Taunt = "function cast(me)\n  me:taunt(me:area(\"self_circle\", { radius = P.radius }), { sec = P.sec })\n  me:shield(me, { pct = P.pct, sec = P.sec })\nend\n";
        private const string Line = "function cast(me)\n  local n = me:damage(me:area(\"line\", { length = P.length }), { power = P.power })\n  me:log(\"貫いた: \" .. n)\nend\n";
        private const string Boss = "function cast(me)\n  local b = me:first(\"boss\", { range = P.range })\n  if b then me:damage(b, { power = P.power }); me:mark(b, { pct = P.pct, sec = P.sec }) end\nend\n";
        private const string Buff = "function cast(me)\n  me:buff(me:find(\"all\", { side = \"ally\", range = P.range, count = 25 }), { stat = \"atk\", pct = P.pct, sec = P.sec })\nend\n";

        public static IEnumerable<(string name, SimBundle bundle)> Cases()
        {
            {
                var ice = LK.Unit("mina", IceRing, 4, 7, 5, 4, 180, "enemies_at_least", LK.P(("radius", 2), ("power", 120), ("slow_pct", 40), ("slow_sec", 3)));
                ice.Skill.Trigger = new TriggerSpec { Kind = "enemies_at_least", Count = 3, Range = 2 };
                var aoe = LK.Unit("ken", "function cast(me)\n  local t = me:first(\"most_advanced\", { range = 5 })\n  if t then me:damage(me:area(\"circle\", { at = t, radius = 1.5 }), { power = 100 }) end\nend\n", 5, 6, 5, 4, 80);
                yield return ("l01_slow_aoe", LK.Bundle(LK.Straight(), new[] { (ice, LK.At("mina", 7.5m, 9.5m)), (aoe, LK.At("ken", 9.5m, 6.5m)) }, null, LK.Group("grunt", 14, 0, 0.6m, "A", 2), LK.Group("runner", 8, 6, 0.5m, "A", 2)));
            }
            {
                var tank = LK.Unit("goro", Taunt, 10, 4, 2, 4, 100, "enemy_in_range", LK.P(("radius", 3), ("sec", 4), ("pct", 30)));
                var healer = LK.Unit("hana", Heal, 3, 6, 7, 4, 40, "ally_hurt", LK.P(("pct", 40), ("range", 4)));
                healer.Skill.Trigger = new TriggerSpec { Kind = "ally_hurt", Pct = 80, Range = 4 };
                yield return ("l02_tank_healer", LK.Bundle(LK.Straight(), new[] { (tank, LK.At("goro", 6.5m, 7.5m)), (healer, LK.At("hana", 6.5m, 4.5m)) }, null, LK.Group("archer", 6, 0, 1.5m, "A", 2), LK.Group("mage", 3, 5, 2, "A", 2)));
            }
            {
                var lancer = LK.Unit("riku", Line, 6, 6, 4, 4, 60, "enemies_at_least", LK.P(("length", 8), ("power", 150)));
                lancer.Skill.Trigger = new TriggerSpec { Kind = "enemies_at_least", Count = 2, Range = 3 };
                yield return ("l03_line_facing", LK.Bundle(LK.Corner(), new[] { (lancer, LK.At("riku", 13.5m, 4.5m, 270)) }, null, LK.Group("runner", 20, 0, 0.3m, "A", 3)));
            }
            {
                var item = LK.Item("sora", "hits = 0\nfunction on_attack(me, t)\n  hits = hits + 1\n  if hits % 3 == 0 then me:dot(t, { power = P.power, sec = 2 }) end\nend\nfunction on_kill(me, e)\n  me:after(0.5, function() me:heal(me, { pct = 5 }) end)\nend\nfunction on_timer(me)\n  me:log(\"タイマー\")\nend\n", "on_attack", "on_kill", "on_timer");
                item.Params = LK.P(("power", 40));
                var a = LK.Unit("aoi", null, 5, 6, 5, 4, items: "sora");
                var b2 = LK.Unit("sora", Buff, 5, 5, 5, 5, 200, "always", LK.P(("range", 4), ("pct", 30), ("sec", 5)), "sora");
                yield return ("l04_item_hooks", LK.Bundle(LK.Straight(), new[] { (a, LK.At("aoi", 5.5m, 7.5m)), (b2, LK.At("sora", 6.5m, 9.5m)) }, new[] { item }, LK.Group("grunt", 10, 0, 1, "A", 2), LK.Group("brute", 2, 8, 3, "A", 1)));
            }
            {
                var bad = LK.Unit("bad", "function cast(me)\n  me:log(\"いくぞ\")\n  error(\"わざと\")\nend\n", trigger: "always", cooldownTicks: 30);
                var loop = LK.Unit("loop", "function cast(me) while true do end end", trigger: "always", cooldownTicks: 30);
                var syn = LK.Unit("syn", "function cast(me) me:damage( end", trigger: "always", cooldownTicks: 30);
                var good = LK.Unit("yui", IceRing, 4, 7, 5, 4, 60, "enemy_in_range", LK.P(("radius", 2), ("power", 120), ("slow_pct", 40), ("slow_sec", 3)));
                yield return ("l05_lua_error_containment", LK.Bundle(LK.Straight(), new[] { (bad, LK.At("bad", 4.5m, 7.5m)), (loop, LK.At("loop", 6.5m, 7.5m)), (syn, LK.At("syn", 8.5m, 7.5m)), (good, LK.At("yui", 10.5m, 7.5m)) }, null, LK.Group("grunt", 8, 0, 1, "A", 2)));
            }
            {
                var bk = LK.Unit("taiga", Boss, 3, 10, 6, 1, 300, "boss_in_range", LK.P(("range", 6), ("power", 1000), ("pct", 30), ("sec", 5)));
                bk.Skill.Trigger = new TriggerSpec { Kind = "boss_in_range", Range = 6 };
                var fr = LK.Unit("yuto", "function cast(me)\n  me:freeze(me:first(\"most_advanced\"), { sec = 1 })\nend\n", 5, 5, 5, 5, 100);
                yield return ("l06_boss_freeze_ext", LK.Bundle(LK.Straight(), new[] { (bk, LK.At("taiga", 11.5m, 6.5m)), (fr, LK.At("yuto", 8.5m, 9.5m)), (LK.Unit("jun", null, 4, 6, 4, 6), LK.At("jun", 3.5m, 7.5m)) }, null, LK.Group("grunt", 10, 0, 1, "A", 2), LK.Group("boss_gate", 1, 6, 1, "A", 1)));
            }
        }

        [Fact]
        public void WriteLuaGoldensWhenRequested()
        {
            if (Environment.GetEnvironmentVariable("TENSEI_GOLDEN_WRITE") != "1") return;
            var dir = GoldenDir();
            foreach (var (name, b) in Cases())
            {
                b.WaveId = 0;
                var text = BundleJson.Write(b);
                File.WriteAllText(Path.Combine(dir, "bundles", name + ".json"), text + "\n");
                var r = Simulation.RunToEnd(BundleJson.Parse(text));
                var exp = new Dictionary<string, object>
                {
                    ["name"] = name, ["outcome"] = r.Outcome, ["temple_hp"] = r.TempleHp, ["end_tick"] = r.EndTick, ["final_hash"] = r.FinalHash, ["checkpoints"] = r.Checkpoints,
                };
                File.WriteAllText(Path.Combine(dir, "expected", name + ".json"), CanonicalJson.Serialize(exp, true) + "\n");
            }
        }

        [Fact]
        public void LuaGoldensExerciseWhatTheyClaim()
        {
            var cases = Cases().ToDictionary(c => c.name, c => c.bundle);
            var r5 = Simulation.RunToEnd(cases["l05_lua_error_containment"]);
            Assert.Equal(3, r5.Errors.Count);
            Assert.Contains(r5.Errors, e => e.Unit == "loop" && e.Message.Contains("処理が長すぎます"));
            var r6 = Simulation.RunToEnd(cases["l06_boss_freeze_ext"]);
            Assert.Empty(r6.Errors);
            var r4 = Simulation.RunToEnd(cases["l04_item_hooks"]);
            Assert.Contains(r4.Log, l => l.Text == "タイマー");
            Assert.Empty(r4.Errors);
        }

        [Fact]
        public void LuaGoldensAreInTheRepo()
        {
            var dir = GoldenDir();
            foreach (var (name, _) in Cases())
            {
                Assert.True(File.Exists(Path.Combine(dir, "bundles", name + ".json")), name);
                Assert.True(File.Exists(Path.Combine(dir, "expected", name + ".json")), name);
            }
        }
    }

    /// <summary>The worked extension example (20-lua-api §9) and the registry's extension rules.</summary>
    public class ExtensionTests
    {
        [Fact]
        public void FreezeStopsAndMarksTheEnemy()
        {
            var (s, w) = LK.Solo("function cast(me) me:log(me:freeze(me:first('nearest', { range = 5 }), { sec = 9 })) end");
            var g = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
            w.ForceCast(0);
            var ev = LK.Drain(s);
            Assert.Equal("1", ev.Single(e => e.Kind == SimEventKind.LuaLog).Text);
            Assert.Contains(ev, e => e.Kind == SimEventKind.LuaWarn && e.Text.Contains("sec は 0.25〜3 です"));
            Assert.Equal(60, g.Statuses.Single(x => x.Key == StatusKey.Stun).ExpiresAt - s.Tick);
            Assert.Equal(10, g.Statuses.Single(x => x.Key == StatusKey.Mark).Value);
            var boss = w.SpawnEnemy("boss_gate", 1, 6500, 6000, null, null);
            w.ForceCast(0);
            Assert.DoesNotContain(boss.Statuses, x => x.Key == StatusKey.Stun || x.Key == StatusKey.Taunt);
        }

        [Fact]
        public void FreezeIsCappedLikeStunInItemHooks()
        {
            var item = LK.Item("it", "function on_skill(me) me:freeze(me:first('nearest', { range = 5 }), { sec = 3 }) end", "on_skill");
            var (s, w) = LK.Solo("function cast(me) end", item: item);
            var g = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
            w.ForceCast(0);
            Assert.Equal(20, g.Statuses.Single(x => x.Key == StatusKey.Stun).ExpiresAt - s.Tick); // ≤ 1 s in on_skill
        }

        [Fact]
        public void RegistryRejectsBadExtensions()
        {
            var r = LibraryRegistry.Build(typeof(BadExtensions.Shadow).Assembly);
            var p = string.Join("\n", r.Problems);
            Assert.Contains("'damage' is defined twice", p);   // shadowing a built-in? (test assembly has no built-ins: duplicate)
            Assert.Contains("name must be snake_case", p);
            Assert.Contains("Ja is required", p);
            Assert.Contains("must implement IEffect", p);
            Assert.Contains("wrong type", p);
        }

        [Fact]
        public void LibraryHashChangesWithTheRegistrySignature()
        {
            var a = LibraryRegistry.Default.Hash;
            var b = LibraryRegistry.Build(typeof(BadExtensions.Shadow).Assembly).Hash;
            Assert.NotEqual(a, b);
        }
    }
}

namespace Tensei.Library.Tests.BadExtensions
{
    using System.Collections.Generic;
    using Tensei.Core;

    [LuaEffect("damage", Ja = "ダメージ", Help = "x")] public sealed class Shadow : IEffect { public int Apply(EffectContext c, IReadOnlyList<EntityRef> t) => 0; }
    [LuaEffect("damage", Ja = "ダメージ2", Help = "x")] public sealed class Shadow2 : IEffect { public int Apply(EffectContext c, IReadOnlyList<EntityRef> t) => 0; }
    [LuaEffect("BadName", Ja = "x", Help = "x")] public sealed class BadName : IEffect { public int Apply(EffectContext c, IReadOnlyList<EntityRef> t) => 0; }
    [LuaEffect("no_ja", Help = "x")] public sealed class NoJa : IEffect { public int Apply(EffectContext c, IReadOnlyList<EntityRef> t) => 0; }
    [LuaEffect("not_effect", Ja = "x", Help = "x")] public sealed class NotEffect { }
    [LuaEffect("wrong_field", Ja = "x", Help = "x")] public sealed class WrongField : IEffect
    {
        [Param("sec", ParamKind.Seconds, Min = 1, Max = 2)] public double Sec;
        public int Apply(EffectContext c, IReadOnlyList<EntityRef> t) => 0;
    }
}
