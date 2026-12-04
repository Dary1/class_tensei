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
            {
                // REQ-0030: numbers from Lua that are not ordinary — a 0 division at the 3rd cast (error at a known tick), huge
                // values clamped (warning texts), log texts of fractions / huge / infinite numbers, nan, an overflowing
                // literal (load error; Unity's Mono used to refuse it alone), huge string indices and an empty unpack
                var zero = LK.Unit("zero", "n = 0\nfunction cast(me)\n  n = n + 1\n  me:log(\"cast \" .. n)\n  me:slow(me:first(\"nearest\", { range = 6 }), { pct = 20, sec = 3 / (3 - n) })\nend\n", trigger: "always", cooldownTicks: 40);
                var big = LK.Unit("big", "function cast(me)\n  local t = me:first(\"most_advanced\", { range = 1e300 })\n  me:damage(t, { power = 1e300 })\n  me:log(1e17)\n  me:log(2 / 3)\n  me:log(-1 / 0)\nend\n", trigger: "always", cooldownTicks: 60);
                var nan = LK.Unit("nan", "function cast(me) me:find(\"nearest\", { range = 0 / 0 }) end\n", trigger: "always", cooldownTicks: 30);
                var lit = LK.Unit("lit", "local INF = 1e999\nfunction cast(me) me:log(INF) end\n", trigger: "always", cooldownTicks: 30);
                var str = LK.Unit("str", "function cast(me)\n  me:log(string.sub(\"abcdef\", 2, 1e17))\n  me:log(select(\"#\", unpack({ 1, 2, 3 }, 3, 1)))\n  me:log(string.char(65, 1 / 0))\nend\n", trigger: "always", cooldownTicks: 30);
                yield return ("l07_nonfinite_numbers", LK.Bundle(LK.Straight(), new[] { (zero, LK.At("zero", 4.5m, 7.5m)), (big, LK.At("big", 6.5m, 7.5m)), (nan, LK.At("nan", 8.5m, 7.5m)), (lit, LK.At("lit", 10.5m, 7.5m)), (str, LK.At("str", 12.5m, 9.5m)) }, null, LK.Group("grunt", 8, 0, 1, "A", 2)));
            }
            {
                // REQ-0031: scripts whose state depends on number text and text numbers — lengths of tostring of fractions,
                // string.format with ties and flags, hex / spaced numeric text, string ordering, upper/lower, table.sort ties,
                // pairs order after a nil assignment, bit32 beyond 32 bits — plus a seeded random ("fuzz") script of the same
                // kind. Before REQ-0031 these ran differently on CoreCLR and on Unity's Mono.
                var txt = LK.Unit("txt", "n = 0\nfunction cast(me)\n  n = n + 1\n  local x = n / 3\n  local s = tostring(x)\n  local p = 10 + #s\n  if tostring(x * 3) == \"1\" then p = p + 5 end\n  local f = string.format(\"%.2f\", n * 1.005)\n  if f:sub(-1) == \"5\" then p = p + 7 end\n  if tonumber(s) == x then p = p + 11 end\n  if \"\" .. (x * 1e15) < \"4\" then p = p + 13 end\n  me:log(\"n=\" .. n .. \" s=\" .. s .. \" f=\" .. f)\n  me:damage(me:first(\"most_advanced\", { range = 6 }), { power = p })\nend\n", trigger: "always", cooldownTicks: 40);
                var hex = LK.Unit("hex", "k = 0\nfunction cast(me)\n  k = k + 1\n  local v = tonumber(\" 0x1\" .. k .. \" \") or 0\n  local w = (\"1e3\" + 0) / 1000\n  local c = (\"abc\" < \"ABD\") and 3 or 1\n  local u = string.upper(\"hp\" .. k .. string.char(233))\n  me:damage(me:first(\"nearest\", { range = 6 }), { power = 5 + (v % 7) + c + #u + w })\n  me:log(u .. \" \" .. string.format(\"%5.1f|%-6d|%x|%+.3e\", k / 7, k, 255 + k, k / 3))\nend\n", trigger: "always", cooldownTicks: 50);
                var ord = LK.Unit("ord", "function cast(me)\n  local t = {}\n  for i = 1, 20 do t[i] = { k = i % 3, i = i } end\n  table.sort(t, function(a, b) return a.k < b.k end)\n  local p = t[1].i + t[2].i + t[7].i\n  p = p + bit32.band(-1, 255) % 13 + bit32.lshift(1, 33) + bit32.arshift(-8, 1) % 5\n  local m = { x = 1, y = 2, z = 3 }\n  m.y = nil\n  m.w = 4\n  local keys = {}\n  for key in pairs(m) do keys[#keys + 1] = key end\n  me:log(table.concat(keys, \",\") .. \" \" .. p)\n  me:damage(me:first(\"strongest\", { range = 6 }), { power = p })\nend\n", trigger: "always", cooldownTicks: 60);
                var fz = LK.Unit("fuzz", FuzzScript(20261204), trigger: "always", cooldownTicks: 45);
                yield return ("l08_text_branching", LK.Bundle(LK.Straight(), new[] { (txt, LK.At("txt", 4.5m, 7.5m)), (hex, LK.At("hex", 6.5m, 9.5m)), (ord, LK.At("ord", 8.5m, 7.5m)), (fz, LK.At("fuzz", 10.5m, 9.5m)) }, null, LK.Group("grunt", 10, 0, 1, "A", 3)));
            }
        }

        /// <summary>REQ-0031 fuzz: a seeded random script that turns numbers into text in different ways (tostring, .., string.format
        /// with random verbs and flags) and text back into numbers, and lets lengths, characters, comparisons and round trips
        /// decide the damage it deals — any runtime-dependent conversion changes the state hash.</summary>
        internal static string FuzzScript(ulong seed)
        {
            ulong st = seed;
            int R(int n) { st ^= st << 13; st ^= st >> 7; st ^= st << 17; return (int)(st % (ulong)n); }
            string[] fmts = { "%.14g", "%g", "%.3f", "%e", "%.0f", "%5.2f", "%#g", "%.10g", "%+.1e", "%.17g" };
            var sb = new System.Text.StringBuilder("c = 0\nfunction cast(me)\n  c = c + 1\n  local acc = 0\n  local s, x\n");
            for (int i = 0; i < 24; i++)
            {
                string num = (R(2000) - 1000) + " / " + (1 + R(97)) + (R(3) == 0 ? " * 1e" + (R(40) - 20) : "") + " + c";
                string conv = R(3) == 0 ? "tostring(x)" : R(2) == 0 ? "\"\" .. x" : "string.format(\"" + fmts[R(fmts.Length)] + "\", x)";
                sb.Append("  x = ").Append(num).Append("\n  s = ").Append(conv).Append("\n");
                switch (R(4))
                {
                    case 0: sb.Append("  if #s % 2 == 0 then acc = acc + ").Append(1 + R(9)).Append(" end\n"); break;
                    case 1: sb.Append("  if tonumber(s) == x then acc = acc + ").Append(1 + R(9)).Append(" end\n"); break;
                    case 2: sb.Append("  if s < \"").Append(R(10)).Append("\" then acc = acc + ").Append(1 + R(9)).Append(" end\n"); break;
                    default: sb.Append("  acc = acc + (string.byte(s, #s) % 5)\n"); break;
                }
            }
            sb.Append("  me:log(\"fuzz \" .. acc .. \" \" .. s)\n  me:damage(me:first(\"weakest\", { range = 6 }), { power = 1 + acc })\nend\n");
            return sb.ToString();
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
                    ["name"] = name, ["outcome"] = r.Outcome, ["temple_hp"] = r.TempleHp, ["end_tick"] = r.EndTick, ["final_hash"] = r.FinalHash, ["checkpoints"] = r.Checkpoints, ["text_digest"] = r.TextDigest(),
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
            var r7 = Simulation.RunToEnd(cases["l07_nonfinite_numbers"]);
            Assert.DoesNotContain(r7.Errors, e => e.Message.Contains("ライブラリの内部エラー"));
            Assert.Equal(new[] { "lit", "nan", "str", "zero" }, r7.Errors.Select(e => e.Unit).OrderBy(u => u, StringComparer.Ordinal).ToArray());
            Assert.EndsWith("me:slow の sec が無限大（inf）です。0 で割ると無限大になります。割る数が 0 になっていないか確かめてください", r7.Errors.Single(e => e.Unit == "zero").Message);
            Assert.Equal(new[] { "cast 1", "cast 2", "cast 3" }, r7.Log.Where(l => l.Unit == "zero" && l.Kind == "lua_log").Select(l => l.Text).ToArray());
            Assert.Equal("skill:lit:(1,12-16): 数が大きすぎます: 1e999（無限大になる数は書けません。とても大きい数には math.huge を使います）", r7.Errors.Single(e => e.Unit == "lit").Message);
            Assert.Contains(r7.Log, l => l.Unit == "big" && l.Kind == "lua_warn" && l.Text == "damage.power は 1〜1000 です（1E+300 → 1000）");
            Assert.Equal(new[] { "1E+17", "0.67", "-Infinity" }, r7.Log.Where(l => l.Unit == "big" && l.Kind == "lua_log").Take(3).Select(l => l.Text).ToArray());
            Assert.Equal(new[] { "bcdef", "0" }, r7.Log.Where(l => l.Unit == "str" && l.Kind == "lua_log").Select(l => l.Text).ToArray());
            var r8 = Simulation.RunToEnd(cases["l08_text_branching"]);
            Assert.Empty(r8.Errors);
            Assert.Contains(r8.Log, l => l.Unit == "txt" && l.Text == "n=1 s=0.33333333333333 f=1.00");
            Assert.Contains(r8.Log, l => l.Unit == "hex" && l.Text.StartsWith("HP1\u00e9   0.1|1     |100|+3.333e-01", StringComparison.Ordinal));
            Assert.Contains(r8.Log, l => l.Unit == "ord" && l.Text.StartsWith("x,y,z,w ", StringComparison.Ordinal) == false && l.Text.StartsWith("x,z,w ", StringComparison.Ordinal));
            Assert.Contains(r8.Log, l => l.Unit == "fuzz" && l.Text.StartsWith("fuzz ", StringComparison.Ordinal));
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
