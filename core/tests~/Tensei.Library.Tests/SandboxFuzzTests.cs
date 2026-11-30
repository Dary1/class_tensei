using System.Diagnostics;
using System.Linq;
using Tensei.Core;
using Xunit;

namespace Tensei.Library.Tests
{
    /// <summary>
    /// lua-sandbox-fuzz: hostile scripts are regression tests. Each must end its hook with lua_error (or do nothing),
    /// never stall or crash the sim, never reach .NET/IO, and never affect other units.
    /// </summary>
    public class SandboxFuzzTests
    {
        public static readonly object[][] Hostile =
        {
            new object[] { "loop", "function cast(me) while true do end end" },
            new object[] { "loop_repeat", "function cast(me) repeat local x = 1 until false end" },
            new object[] { "goto_loop", "function cast(me) ::a:: goto a end" },
            new object[] { "recursion", "local function f(n) return 1 + f(n + 1) end\nfunction cast(me) f(1) end" },
            new object[] { "tail_recursion", "local function f(n) return f(n + 1) end\nfunction cast(me) f(1) end" },
            new object[] { "huge_table", "function cast(me) local t = {} for i = 1, 1e9 do t[i] = i end end" },
            new object[] { "string_doubling", "function cast(me) local s = 'x' for i = 1, 40 do s = s .. s end end" },
            new object[] { "string_rep", "function cast(me) local s = string.rep('x', 1e9) end" },
            new object[] { "string_rep_method", "function cast(me) local s = ('x'):rep(5000) end" },
            new object[] { "format_width", "function cast(me) local s = string.format('%999999999d', 1) end" },
            new object[] { "unpack_huge", "function cast(me) local t = {} return unpack(t, 1, 1e8) end" },
            new object[] { "pattern_bomb", "function cast(me) local s = string.rep('a', 1000) s = s .. s .. s .. s .. s .. s .. s .. s .. s .. s .. s string.find(s, '(.-)(.-)(.-)(.-)b') end" },
            new object[] { "os_exit", "function cast(me) os.exit(1) end" },
            new object[] { "io_open", "function cast(me) io.open('/etc/passwd') end" },
            new object[] { "load", "function cast(me) load('return 1')() end" },
            new object[] { "loadstring", "function cast(me) loadstring('return 1')() end" },
            new object[] { "dofile", "function cast(me) dofile('x.lua') end" },
            new object[] { "require", "function cast(me) require('os') end" },
            new object[] { "debug", "function cast(me) debug.getinfo(1) end" },
            new object[] { "getmetatable", "function cast(me) getmetatable(me).__index = nil end" },
            new object[] { "setmetatable", "function cast(me) setmetatable(P, nil) end" },
            new object[] { "rawset", "function cast(me) rawset(P, 'power', 9999) end" },
            new object[] { "pcall_escape", "function cast(me) pcall(function() while true do end end) end" },
            new object[] { "coroutine", "function cast(me) coroutine.create(function() end) end" },
            new object[] { "clr", "function cast(me) local x = _MOONSHARP.version end" },
            new object[] { "random", "function cast(me) math.random() end" },
            new object[] { "collectgarbage", "function cast(me) collectgarbage('count') end" },
            new object[] { "package", "function cast(me) package.loaded.os.exit() end" },
            new object[] { "string_dump", "function cast(me) string.dump(cast) end" },
            new object[] { "dynamic", "function cast(me) dynamic.eval('1') end" },
            new object[] { "deep_tables", "function cast(me) local t = {} local c = t for i = 1, 1e7 do c[1] = {} c = c[1] end end" },
            new object[] { "many_afters", "function cast(me) for i = 1, 100 do me:after(0.05, function() end) end end" },
            new object[] { "after_loop", "function cast(me) me:after(0.05, function() while true do end end) end" },
            new object[] { "error_object", "function cast(me) error({}) end" },
            new object[] { "error_long", "function cast(me) error(string.rep('あ', 999)) end" },
            new object[] { "toplevel_loop", "while true do end\nfunction cast(me) end" },
            new object[] { "syntax", "function cast(me) end end" },
            new object[] { "no_cast", "local x = 1" },
            new object[] { "huge_source", "-- " + new string('x', 20000) + "\nfunction cast(me) end" },
            new object[] { "nan_values", "function cast(me) me:damage(me:first('nearest', { range = 0/0 }), { power = 0/0 }) end" },
            new object[] { "inf_values", "function cast(me) me:slow(me:area('self_circle', { radius = math.huge }), { pct = math.huge, sec = -math.huge }) end" },
        };

        [Theory]
        [MemberData(nameof(Hostile))]
        public void HostileScriptIsContainedAndTheWaveFinishes(string name, string lua)
        {
            // the hostile unit plus a well-behaved neighbour, on a full wave
            var bad = LK.Unit("bad", lua, trigger: "always", cooldownTicks: 5);
            var good = LK.Unit("good", "count = 0\nfunction cast(me) count = count + 1; me:log('ok ' .. count) end", trigger: "always", cooldownTicks: 20);
            var b = LK.Bundle(LK.Straight(), new[] { (bad, LK.At("bad", 5.5m, 7.5m)), (good, LK.At("good", 7.5m, 7.5m)) }, null, LK.Group("grunt", 3));
            var sw = Stopwatch.StartNew();
            var r = Simulation.RunToEnd(b);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 5000, name + " took " + sw.ElapsedMilliseconds + " ms");
            Assert.Equal("win", r.Outcome);
            Assert.True(r.Units.Single(u => u.Id == "bad").Damage > 0, "the hostile unit still basic-attacks");
            Assert.All(r.Errors, e => Assert.Equal("bad", e.Unit));
            Assert.True(r.Errors.Count <= 2, name + ": " + string.Join(" / ", r.Errors.Select(e => e.Message)));
            // the neighbour counts 1, 2, 3, …: no state leaked from or broken by the hostile script
            var oks = r.Log.Where(l => l.Unit == "good" && l.Kind == "lua_log").Select(l => l.Text).ToList();
            Assert.True(oks.Count >= 3);
            for (int i = 0; i < oks.Count; i++) Assert.Equal("ok " + (i + 1), oks[i]);
        }

        [Fact]
        public void HostileScriptsAreDeterministic()
        {
            foreach (var h in Hostile.Where(x => (string)x[0] != "string_doubling" && (string)x[0] != "deep_tables"))
            {
                var bad = LK.Unit("bad", (string)h[1], trigger: "always", cooldownTicks: 5);
                var b1 = LK.Bundle(LK.Straight(), new[] { (bad, LK.At("bad", 5.5m, 7.5m)) }, null, LK.Group("grunt", 2));
                var json = BundleJson.Write(b1);
                Assert.Equal(Simulation.RunToEnd(BundleJson.Parse(json)).FinalHash, Simulation.RunToEnd(BundleJson.Parse(json)).FinalHash);
            }
        }

        [Fact]
        public void GlobalsDoNotLeakBetweenUnitsOrItemHolders()
        {
            const string lua = "function cast(me) if leaked == nil then leaked = 0 end leaked = leaked + 1; me:log(me.id .. ' ' .. leaked); x_shared = me.id end";
            var a = LK.Unit("a", lua, trigger: "always", cooldownTicks: 10);
            var bb = LK.Unit("b", lua, trigger: "always", cooldownTicks: 10);
            var b = LK.Bundle(LK.Straight(), new[] { (a, LK.At("a", 5.5m, 6.5m)), (bb, LK.At("b", 7.5m, 6.5m)) }, null, LK.Group("grunt", 1));
            var r = Simulation.RunToEnd(b);
            var logs = r.Log.Where(l => l.Kind == "lua_log").Select(l => l.Text).ToList();
            Assert.Contains("a 1", logs); Assert.Contains("b 1", logs);
            Assert.Contains("a 2", logs); Assert.Contains("b 2", logs);
        }

        [Fact]
        public void SandboxGlobalsAreTheAllowedSetOnly()
        {
            var (s, w) = LK.Solo(@"function cast(me)
  local names = {}
  for k, v in pairs(_G) do names[#names + 1] = k end
  table.sort(names)
  me:log(#names)
  local m = {}
  for k, v in pairs(math) do m[#m + 1] = k end
  table.sort(m)
  me:log(#m .. ' ' .. tostring(math.sqrt ~= nil and math.random == nil and math.sin == nil))
  me:log(tostring({}) .. ' ' .. tostring(print) .. ' ' .. tostring(nil))
end");
            w.ForceCast(0);
            var ev = LK.Drain(s);
            Assert.DoesNotContain(ev, e => e.Kind == SimEventKind.LuaError);
            var logs = ev.Where(e => e.Kind == SimEventKind.LuaLog).Select(e => e.Text).ToList();
            Assert.Equal("10 true", logs[1]); // abs ceil floor fmod huge max min modf pi sqrt
            Assert.Equal("table function nil", logs[2]);
        }

        [Fact]
        public void SandboxGlobalNamesListed()
        {
            var (s, w) = LK.Solo(@"function cast(me)
  local names = {}
  for k, v in pairs(_G) do names[#names + 1] = k end
  table.sort(names)
  me:log(table.concat(names, ',', 1, 20))
end");
            w.ForceCast(0);
            var text = LK.Drain(s).Single(e => e.Kind == SimEventKind.LuaLog).Text;
            foreach (var banned in new[] { "os", "io", "load", "require", "debug", "pcall", "getmetatable", "setmetatable", "rawget", "coroutine", "collectgarbage", "package", "_MOONSHARP", "dofile" })
                Assert.DoesNotContain("," + banned + ",", "," + text + ",");
        }

        [Fact]
        public void PerHookOverheadIsSmall()
        {
            var (s, w) = LK.Solo("function cast(me) end");
            for (int i = 0; i < 2000; i++) w.ForceCast(0); // warm-up
            s.DrainEvents();
            var times = new System.Collections.Generic.List<double>();
            var sw = new Stopwatch();
            for (int k = 0; k < 20; k++)
            {
                sw.Restart();
                for (int i = 0; i < 1000; i++) w.Host.CastSkill(0);
                sw.Stop();
                times.Add(sw.Elapsed.TotalMilliseconds); // ms per 1000 calls = µs per call
            }
            times.Sort();
            double medianUs = times[times.Count / 2];
            System.Console.WriteLine("per-hook median µs: " + medianUs);
            var outFile = System.Environment.GetEnvironmentVariable("TENSEI_HOOK_PERF_OUT");
            if (!string.IsNullOrEmpty(outFile)) System.IO.File.WriteAllText(outFile, medianUs.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
#if !DEBUG
            Assert.True(medianUs <= 10.0, "per-hook overhead " + medianUs + " µs (budget 10 µs)");
#endif
        }
    }
}
