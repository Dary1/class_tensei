using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Tensei.Core;
using Xunit;
using Xunit.Abstractions;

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

        /// <summary>The limit that must stop each runaway script (REQ-0029): proves the mechanism fired, not just that the
        /// wave ended. Instruction limit = 「処理が長すぎます」 (deterministic: 100 000 VM instructions per hook call, 20-lua-api §5);
        /// the allocation guard (256 MB per call, last resort) adds 「（メモリ）」; the string/unpack/after caps have their own messages.</summary>
        public static readonly Dictionary<string, (string hook, string message)> StoppedBy = new Dictionary<string, (string, string)>
        {
            ["loop"] = ("cast", LimitMessage), ["loop_repeat"] = ("cast", LimitMessage), ["goto_loop"] = ("cast", LimitMessage),
            ["recursion"] = ("cast", LimitMessage), ["tail_recursion"] = ("cast", LimitMessage), ["huge_table"] = ("cast", LimitMessage),
            ["deep_tables"] = ("cast", LimitMessage), ["after_loop"] = ("cast", LimitMessage), ["toplevel_loop"] = ("load", LimitMessage),
            ["string_doubling"] = ("cast", LimitMessage + "（メモリ）"),
            ["string_rep"] = ("cast", "string.rep の結果が長すぎます"), ["string_rep_method"] = ("cast", "string.rep の結果が長すぎます"),
            ["format_width"] = ("cast", "string.format の桁数が大きすぎます"), ["unpack_huge"] = ("cast", "unpack できるのは1000個まで"),
            ["pattern_bomb"] = ("cast", "文字列が長すぎます"), ["many_afters"] = ("cast", "me:after は同時に8個まで"),
            ["huge_source"] = ("load", "スクリプトが大きすぎます"),
        };

        private const string LimitMessage = "処理が長すぎます";

        /// <summary>Watchdog of one hostile wave. NOT a performance budget: the slowest case (string_doubling, stopped by the
        /// allocation guard) takes ~0.7 s on an idle host and 5.3 s was seen at load ~25; a script the sandbox does not stop
        /// runs forever. Two orders of magnitude above normal, so only a broken limit reaches it (REQ-0029).</summary>
        public const int WatchdogSeconds = 120;

        [Theory]
        [MemberData(nameof(Hostile))]
        public async Task HostileScriptIsContainedAndTheWaveFinishes(string name, string lua)
        {
            // the hostile unit plus a well-behaved neighbour, on a full wave
            var bad = LK.Unit("bad", lua, trigger: "always", cooldownTicks: 5);
            var good = LK.Unit("good", "count = 0\nfunction cast(me) count = count + 1; me:log('ok ' .. count) end", trigger: "always", cooldownTicks: 20);
            var b = LK.Bundle(LK.Straight(), new[] { (bad, LK.At("bad", 5.5m, 7.5m)), (good, LK.At("good", 7.5m, 7.5m)) }, null, LK.Group("grunt", 3));
            var run = Task.Run(() => Simulation.RunToEnd(b));
            // liveness watchdog 170x above the slowest case, not a budget (a script the sandbox does not stop never ends)
            if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(WatchdogSeconds))) != run)
                Assert.Fail(name + ": the wave was still running after " + WatchdogSeconds + " s — the sandbox did not stop the script");
            var r = await run;
            if (StoppedBy.TryGetValue(name, out var stop))
            {
                var e = Assert.Single(r.Errors);
                Assert.Equal(stop.hook, e.Hook);
                // the instruction limit exactly — not the allocation guard (「…（メモリ）」), which would also end a
                // runaway loop eventually (MoonSharp allocates on every forced yield) if the instruction limit broke
                if (stop.message == LimitMessage) Assert.Equal(LimitMessage, e.Message);
                else Assert.Contains(stop.message, e.Message);
            }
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

        /// <summary>Deterministic part of the per-hook cost (gate-safe, REQ-0029): a hook call goes through the persistent
        /// dispatcher coroutine (20-lua-api §6) and allocates ~1 KB; a coroutine (or Script) created per call allocates its
        /// value and call stacks — hundreds of KB — every time. Managed allocation of this thread is exact and independent
        /// of CPU load, so the budget is a property of the code, not of the machine.</summary>
        [Fact]
        public void HookCallAllocatesLittle()
        {
            var (s, w) = LK.Solo("function cast(me) end");
            for (int i = 0; i < 300; i++) w.Host.CastSkill(0); // warm-up (JIT, handle tables)
            s.DrainEvents();
            const int N = 2000;
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < N; i++) w.Host.CastSkill(0);
            long perCall = (GC.GetAllocatedBytesForCurrentThread() - a0) / N;
            Assert.DoesNotContain(s.DrainEvents(), e => e.Kind == SimEventKind.LuaError);
            Assert.True(perCall <= HookAllocBudgetBytes, "a hook call allocates " + perCall + " bytes (budget " + HookAllocBudgetBytes + "; ~1.1 KB expected)");
        }

        /// <summary>4x the measured 1 072 bytes per empty hook call (.NET 8, 2026-12-04).</summary>
        public const int HookAllocBudgetBytes = 4096;
    }

    [CollectionDefinition("library-perf", DisableParallelization = true)]
    public sealed class LibraryPerfCollection { }

    /// <summary>Performance checks of the sandbox (REQ-0029). Category <c>Perf</c>: NOT part of any gate (student PR,
    /// main-ci, the dotnet-test step); they run in the test_all step <c>perf</c> (tools/perf/core_perf.sh), alone, which
    /// asserts the relative bound and publishes the absolute numbers to the dashboard as a trend (suite <c>core-perf</c>).</summary>
    [Trait("Category", "Perf")]
    [Collection("library-perf")]
    public class SandboxPerfTests
    {
        private readonly ITestOutputHelper _out;
        public SandboxPerfTests(ITestOutputHelper o) { _out = o; }

        /// <summary>Loop iterations of the reference hook: a fixed amount of plain Lua work (~35 µs on the server).</summary>
        public const int RefIterations = 400;

        /// <summary>Budget: the fixed cost of a hook call is worth at most this many Lua loop iterations. Measured
        /// 12.0–13.5 in 300 runs, idle and on a third of a core alike (REQ-0029, 2026-12-04); a coroutine created per call
        /// measured 117, a hook path slower by 10 µs 132 (negative controls). 50 = 3.7x the largest measured value.</summary>
        public const double OverheadBudgetIterations = 50;

        /// <summary>Hook calls per timed batch (~25 µs empty, ~0.7 ms with the loop: far below a scheduler slice).</summary>
        public const int Batch = 20;

        /// <summary>The per-hook overhead relative to the cost of Lua work, measured in the same process and moment:
        /// interleaved short batches of an empty hook and of a hook running a 400-iteration loop, warmed up, GC settled,
        /// minimum per call over 200 rounds (interference only ever adds time, so the minimum is the machine's clean cost
        /// for both, and their ratio does not depend on how fast or loaded the machine is).</summary>
        [Fact]
        public void HookOverheadIsSmallComparedWithLuaWork()
        {
            var (s0, w0) = LK.Solo("function cast(me) end");
            var (s1, w1) = LK.Solo("function cast(me) for i = 1, " + RefIterations + " do end end");
            for (int i = 0; i < 2000; i++) { w0.Host.CastSkill(0); if (i % 10 == 0) w1.Host.CastSkill(0); } // warm-up: JIT tiers
            s0.DrainEvents(); s1.DrainEvents();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            double empty = double.MaxValue, loop = double.MaxValue;
            var sw = new Stopwatch(); // timing-ok: Category=Perf, ratio of two minima measured together; never a gate
            for (int round = 0; round < 200; round++)
            {
                // the same number of calls per batch for both, so per-call costs that are not CPU time (a GC caused by
                // the hook path's allocation) hit both batches alike
                sw.Restart();
                for (int i = 0; i < Batch; i++) w0.Host.CastSkill(0);
                sw.Stop();
                empty = Math.Min(empty, sw.Elapsed.TotalMilliseconds * 1000.0 / Batch); // timing-ok: Perf, minimum
                sw.Restart();
                for (int i = 0; i < Batch; i++) w1.Host.CastSkill(0);
                sw.Stop();
                loop = Math.Min(loop, sw.Elapsed.TotalMilliseconds * 1000.0 / Batch); // timing-ok: Perf, minimum
                if (round % 50 == 49) { s0.DrainEvents(); s1.DrainEvents(); }
            }
            double perIteration = (loop - empty) / RefIterations;
            double overheadIterations = empty / perIteration;
            _out.WriteLine(string.Format(CultureInfo.InvariantCulture, "hook: empty {0:0.000} µs, {1}-iteration loop {2:0.000} µs, overhead = {3:0.0} loop iterations",
                empty, RefIterations, loop, overheadIterations));
            var outFile = Environment.GetEnvironmentVariable("TENSEI_HOOK_PERF_OUT");
            if (!string.IsNullOrEmpty(outFile))
                System.IO.File.WriteAllText(outFile, string.Format(CultureInfo.InvariantCulture,
                    "{{\"hook_us\": {0:0.000}, \"loop_iter_ns\": {1:0.0}, \"hook_overhead_iters\": {2:0.0}}}\n", empty, perIteration * 1000, overheadIterations));
            Assert.True(perIteration > 0, string.Format(CultureInfo.InvariantCulture,
                "an empty hook call ({0:0.000} µs) costs at least as much as the hook with {1} loop iterations ({2:0.000} µs): the hook overhead dominates",
                empty, RefIterations, loop));
            Assert.True(overheadIterations <= OverheadBudgetIterations, string.Format(CultureInfo.InvariantCulture,
                "a hook call costs as much as {0:0} Lua loop iterations (budget {1:0}; ~13 expected): {2:0.000} µs vs {3:0.0} ns per iteration",
                overheadIterations, OverheadBudgetIterations, empty, perIteration * 1000));
        }
    }
}
