using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using MoonSharp.Interpreter;
using Tensei.Core;
using Tensei.Library.Lua;

namespace Tensei.Library.Testing
{
    /// <summary>Forwards to the Lua host and records which item hooks of a unit actually ran (gate 4 coverage).</summary>
    internal sealed class RecordingHost : IScriptHost
    {
        public readonly LuaScriptHost Inner;
        public readonly HashSet<string> HooksRun = new HashSet<string>(StringComparer.Ordinal);
        public int WatchSlot = -1;
        public RecordingHost(LuaScriptHost inner) { Inner = inner; }
        public void Attach(SimWorld world) => Inner.Attach(world);
        public bool HasSkill(int slot) => Inner.HasSkill(slot);
        public void CastSkill(int slot) => Inner.CastSkill(slot);
        public bool HasItemHook(int slot, int equipIndex, string hook) => Inner.HasItemHook(slot, equipIndex, hook);
        public void RunItemHook(int slot, int equipIndex, string hook, EntityRef arg, int amount)
        {
            if (slot == WatchSlot) HooksRun.Add(hook);
            Inner.RunItemHook(slot, equipIndex, hook, arg, amount);
        }
        public void RunDeferred(int tick) => Inner.RunDeferred(tick);
        public bool TryEvaluateTrigger(int slot, TriggerSpec trigger, out bool satisfied) => Inner.TryEvaluateTrigger(slot, trigger, out satisfied);
        public void Dispose() => Inner.Dispose();
    }

    /// <summary>One <c>test.world{…}</c> (20-lua-api §8): an endless test world, its handles and its event log.</summary>
    internal sealed class TestWorld
    {
        private readonly TestSession _s;
        public readonly Simulation Sim;
        public readonly RecordingHost Host;
        public readonly ScriptInstance Handles;
        public readonly List<SimEvent> Events = new List<SimEvent>();
        public int MySlot = -1;
        public Table Lua;

        public TestWorld(TestSession s, string map)
        {
            _s = s;
            if (!s.Env.Maps.TryGetValue(map, out var stage)) throw new ScriptRuntimeException("知らないテスト用マップです: " + map);
            var b = new SimBundle
            {
                Mode = BundleModes.Test, Rules = CloneRules(s.Env.Rules), Stage = CloneStage(stage), LibraryHash = LibraryInfo.Hash,
            };
            b.Stage.Groups.Clear();
            if (s.Input.Item != null) b.Items.Add(s.Input.Item);
            Host = new RecordingHost(new LuaScriptHost(s.Print));
            Sim = new Simulation(b, Host);
            Sim.World.Endless = true;
            foreach (var kv in s.SortedOtherItems()) Sim.World.AddItem(kv);
            Handles = ScriptInstance.Observer(Host.Inner, Sim.World, s.Runtime);
            Drain();
        }

        private static RulesConfig CloneRules(RulesConfig r) => BundleJson.Parse(BundleJson.Write(new SimBundle { Rules = r })).Rules;
        private static StageSpec CloneStage(StageSpec st) => BundleJson.Parse(BundleJson.Write(new SimBundle { Stage = st })).Stage;

        public void Drain() => Events.AddRange(Sim.DrainEvents());

        public SimWorld W => Sim.World;
    }

    /// <summary>One test function run: a fresh sandbox with <c>test</c> and <c>expect</c>.</summary>
    internal sealed class TestSession
    {
        public readonly TestEnvironment Env;
        public readonly StudentTestInput Input;
        public readonly LuaRuntime Runtime;
        public readonly List<string> Output = new List<string>();
        public bool CastCovered;
        public readonly HashSet<string> HooksTouched = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<TestWorld> _worlds = new List<TestWorld>();
        private readonly Dictionary<Table, TestWorld> _worldOf = new Dictionary<Table, TestWorld>(RefEq<Table>.Instance);
        public Action<string> Print => s => { if (Output.Count < 200) Output.Add(SimWorld.TruncateChars(s ?? "", 200)); };

        public TestSession(TestEnvironment env, StudentTestInput input)
        {
            Env = env; Input = input;
            Runtime = new LuaRuntime(new LuaLimits { InstrLimit = TestRunnerImpl.TestInstrLimit }, Print);
            TestApi.Install(this);
        }

        public IEnumerable<ItemSpec> SortedOtherItems()
        {
            var keys = new List<string>(Input.OtherItems.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (var k in keys) yield return Input.OtherItems[k];
        }

        public TestWorld NewWorld(string map)
        {
            var w = new TestWorld(this, map);
            _worlds.Add(w);
            w.Lua = new Table(Runtime.Script);
            _worldOf[w.Lua] = w;
            TestApi.BindWorld(this, w);
            return w;
        }

        public bool TryResolve(DynValue h, out TestWorld world, out EntityRef r)
        {
            foreach (var w in _worlds)
                if (w.Handles.TryRef(h, out r)) { world = w; return true; }
            world = null; r = EntityRef.None;
            return false;
        }

        public TestWorld WorldOf(DynValue v)
        {
            if (v.Type == DataType.Table && _worldOf.TryGetValue(v.Table, out var w)) return w;
            throw new ScriptRuntimeException("W:… の形で呼んでください（W = test.world{…}）");
        }
    }

    /// <summary>Lua side of the test API: <c>test.world</c>, the world methods and <c>expect.*</c>.</summary>
    internal static class TestApi
    {
        private static DynValue Fn(string name, Func<CallbackArguments, DynValue> f) => DynValue.NewCallback((c, a) => f(a), name);

        /// <summary>For static checks (LuaCheck kind "test"): test and expect exist, every call is a no-op.</summary>
        public static void InstallStubs(Script s)
        {
            foreach (var name in new[] { "test", "expect" })
            {
                var t = new Table(s);
                var meta = new Table(s);
                meta.Set("__index", DynValue.NewCallback((c, a) => DynValue.NewCallback((c2, a2) => DynValue.Nil, "stub"), "__index"));
                t.MetaTable = meta;
                s.Globals.Set(name, DynValue.NewTable(t));
            }
        }

        public static void Install(TestSession s)
        {
            var sc = s.Runtime.Script;
            var test = new Table(sc);
            test.Set("world", Fn("world", a =>
            {
                string map = "test_open";
                if (a.Count > 0 && a[0].Type == DataType.Table)
                {
                    var m = a[0].Table.Get("map");
                    if (m.Type == DataType.String) map = m.String;
                }
                return DynValue.NewTable(s.NewWorld(map).Lua);
            }));
            sc.Globals.Set("test", DynValue.NewTable(test));

            var ex = new Table(sc);
            ex.Set("eq", Fn("eq", a => Cmp(a, "eq", (x, y) => Same(x, y), "と等しい")));
            ex.Set("ne", Fn("ne", a => Cmp(a, "ne", (x, y) => !Same(x, y), "と違う")));
            ex.Set("lt", Fn("lt", a => Num(a, "lt", (x, y) => x < y, "より小さい")));
            ex.Set("le", Fn("le", a => Num(a, "le", (x, y) => x <= y, "以下")));
            ex.Set("gt", Fn("gt", a => Num(a, "gt", (x, y) => x > y, "より大きい")));
            ex.Set("ge", Fn("ge", a => Num(a, "ge", (x, y) => x >= y, "以上")));
            ex.Set("near", Fn("near", a =>
            {
                double x = N(a, 0, "near"), y = N(a, 1, "near"), tol = a.Count > 2 && a[2].Type == DataType.Number ? N(a, 2, "near") : 0.01;
                if (Math.Abs(x - y) > tol) Fail(a, 3, "ほぼ " + Show(a[1]) + "（±" + F(tol) + "）のはず / 実際: " + Show(a[0]));
                return DynValue.Nil;
            }));
            ex.Set("truthy", Fn("truthy", a =>
            {
                var v = a.Count > 0 ? a[0] : DynValue.Nil;
                if (v.IsNil() || (v.Type == DataType.Boolean && !v.Boolean)) Fail(a, 1, "true のはず / 実際: " + Show(v));
                return DynValue.Nil;
            }));
            ex.Set("has", Fn("has", a =>
            {
                if (a.Count < 2 || a[1].Type != DataType.String) throw new ScriptRuntimeException("expect.has(h, \"slow\") の形で書きます");
                if (!s.TryResolve(a[0], out var hw, out var href)) throw new ScriptRuntimeException("expect.has の1つめは標的です");
                if (!StatusKeys.TryParse(a[1].String, out var key)) throw new ScriptRuntimeException("知らない状態です: " + a[1].String);
                var r = DynValue.NewBoolean(hw.W.HasStatus(href, key));
                if (!r.Boolean) Fail(a, 2, "「" + a[1].String + "」の状態のはず / 実際: なし");
                return DynValue.Nil;
            }));
            ex.Set("no_error", Fn("no_error", a =>
            {
                var w = s.WorldOf(a.Count > 0 ? a[0] : DynValue.Nil);
                w.Drain();
                foreach (var e in w.Events)
                    if (e.Kind == SimEventKind.LuaError) throw new ScriptRuntimeException("スクリプトのエラー: " + e.Text);
                return DynValue.Nil;
            }));
            sc.Globals.Set("expect", DynValue.NewTable(ex));
        }

        private static string F(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

        private static string Show(DynValue v)
        {
            switch (v.Type)
            {
                case DataType.Number: return F(v.Number);
                case DataType.String: return "\"" + v.String + "\"";
                case DataType.Boolean: return v.Boolean ? "true" : "false";
                case DataType.Nil: return "nil";
                default: return v.Type.ToString().ToLowerInvariant();
            }
        }

        private static bool Same(DynValue x, DynValue y)
        {
            if (x.Type == DataType.Number && y.Type == DataType.Number) return x.Number == y.Number;
            if (x.Type != y.Type) return false;
            if (x.Type == DataType.String) return x.String == y.String;
            if (x.Type == DataType.Boolean) return x.Boolean == y.Boolean;
            if (x.Type == DataType.Nil) return true;
            if (x.Type == DataType.Table) return ReferenceEquals(x.Table, y.Table);
            return false;
        }

        private static void Fail(CallbackArguments a, int msgIndex, string detail)
        {
            string msg = a.Count > msgIndex && a[msgIndex].Type == DataType.String ? a[msgIndex].String + "（" + detail + "）" : detail;
            throw new ScriptRuntimeException(msg);
        }

        private static DynValue Cmp(CallbackArguments a, string name, Func<DynValue, DynValue, bool> ok, string rel)
        {
            var x = a.Count > 0 ? a[0] : DynValue.Nil;
            var y = a.Count > 1 ? a[1] : DynValue.Nil;
            if (!ok(x, y)) Fail(a, 2, Show(y) + " " + rel + "はず / 実際: " + Show(x));
            return DynValue.Nil;
        }

        /// <summary>A number argument of expect.*: inf / nan are an error (REQ-0030) — a nan would make every comparison
        /// false, so expect.near(0/0, 5) used to pass.</summary>
        private static double N(CallbackArguments a, int i, string name)
        {
            if (a.Count <= i || a[i].Type != DataType.Number) throw new ScriptRuntimeException("expect." + name + " には数を渡します（" + (i + 1) + "つめ）");
            double d = a[i].Number;
            if (!LuaNumbers.IsFinite(d)) throw new ScriptRuntimeException(LuaNumbers.NonFiniteMessage("expect." + name + " の" + (i + 1) + "つめ", d));
            return d;
        }

        /// <summary>An optional number field of a test call (W:enemy{ level = }, …): not a number → null (the default, as
        /// before); inf / nan → error; otherwise the finite value.</summary>
        private static double? Opt(DynValue v, string what)
        {
            if (v == null || v.Type != DataType.Number) return null;
            return LuaNumbers.Finite(v, what);
        }

        private static DynValue Num(CallbackArguments a, string name, Func<double, double, bool> ok, string rel)
        {
            double x = N(a, 0, name), y = N(a, 1, name);
            if (!ok(x, y)) Fail(a, 2, F(y) + " " + rel + "はず / 実際: " + F(x));
            return DynValue.Nil;
        }

        private static int Lu(DynValue v, string what, string call)
        {
            if (v.Type == DataType.Number && !LuaNumbers.IsFinite(v.Number)) throw new ScriptRuntimeException(LuaNumbers.NonFiniteMessage(call + " の " + what, v.Number));
            if (v.Type != DataType.Number || Math.Abs(v.Number) > 100) throw new ScriptRuntimeException(what + " にはマス単位の数が必要です");
            return LuaNumbers.RoundSat(v.Number * 1000.0);
        }

        private static Placement Place(string id, Table o, string call)
        {
            if (o == null) throw new ScriptRuntimeException("{ x = , y = } が必要です");
            var f = Opt(o.Get("facing"), call + " の facing");
            int facing = f.HasValue ? LuaNumbers.RoundSat(f.Value) : 0;
            return new Placement { Unit = id, X = Lu(o.Get("x"), "x", call), Y = Lu(o.Get("y"), "y", call), Facing = Trig.Norm(facing) };
        }

        private static UnitSpec CloneUnit(UnitSpec u) => BundleJson.Parse(BundleJson.Write(new SimBundle { Units = new List<UnitSpec> { u } })).Units[0];

        public static void BindWorld(TestSession s, TestWorld w)
        {
            var t = w.Lua;
            Table O(CallbackArguments a, int i) => a.Count > i && a[i].Type == DataType.Table ? a[i].Table : null;
            int SlotOf(DynValue h, string what)
            {
                if (!w.Handles.TryRef(h, out var r) || !r.IsUnit) throw new ScriptRuntimeException(what + " にはユニット（W:me や W:ally の戻り値）を渡します");
                return r.Id;
            }

            t.Set("me", Fn("me", a =>
            {
                s.WorldOf(a[0]);
                if (w.MySlot >= 0) throw new ScriptRuntimeException("W:me は1つの世界で1回だけです");
                var o = O(a, 1);
                var spec = CloneUnit(s.Input.Unit);
                spec.Skill.CooldownTicks = s.Env.CooldownTicks;
                spec.Equipped = new List<string>();
                var items = o?.Get("items") ?? DynValue.Nil;
                if (items.Type == DataType.Table)
                    for (int i = 1; ; i++)
                    {
                        var v = items.Table.Get(i);
                        if (v.IsNil()) break;
                        if (v.Type != DataType.String) throw new ScriptRuntimeException("items には文字列を並べます");
                        if (v.String == "self")
                        {
                            if (s.Input.Item == null) throw new ScriptRuntimeException("自分のアイテムがありません");
                            spec.Equipped.Add(s.Input.Item.Id);
                        }
                        else if (s.Input.OtherItems.ContainsKey(v.String)) spec.Equipped.Add(v.String);
                        else throw new ScriptRuntimeException("知らないアイテムです: " + v.String);
                    }
                var u = w.W.AddUnit(spec, Place(spec.Id, o, "W:me"));
                w.MySlot = u.Slot;
                w.Host.WatchSlot = u.Slot;
                w.Host.Inner.AttachUnit(u.Slot);
                w.Drain();
                return w.Handles.Handle(EntityRef.Unit(u.Slot));
            }));
            t.Set("ally", Fn("ally", a =>
            {
                s.WorldOf(a[0]);
                var o = O(a, 1);
                var name = o?.Get("template");
                if (name == null || name.Type != DataType.String || !s.Env.Allies.TryGetValue(name.String, out var tmpl))
                    throw new ScriptRuntimeException("知らないテスト用の味方です: " + (name?.ToPrintString() ?? "nil"));
                var spec = CloneUnit(tmpl);
                int n = 1;
                foreach (var u2 in w.W.Units) if (u2.Id.StartsWith(spec.Id, StringComparison.Ordinal)) n++;
                if (n > 1) spec.Id = spec.Id + "_" + n.ToString(CultureInfo.InvariantCulture);
                spec.Skill.CooldownTicks = s.Env.CooldownTicks;
                var u = w.W.AddUnit(spec, Place(spec.Id, o, "W:ally"));
                w.Host.Inner.AttachUnit(u.Slot);
                w.Drain();
                return w.Handles.Handle(EntityRef.Unit(u.Slot));
            }));
            t.Set("enemy", Fn("enemy", a =>
            {
                s.WorldOf(a[0]);
                var o = O(a, 1) ?? throw new ScriptRuntimeException("W:enemy{ type = , x = , y = } の形で書きます");
                var type = o.Get("type").Type == DataType.String ? o.Get("type").String : "dummy";
                if (!w.W.Rules.Enemies.ContainsKey(type)) throw new ScriptRuntimeException("知らない敵です: " + type);
                string lane = o.Get("lane").Type == DataType.String ? o.Get("lane").String : null;
                var lv = Opt(o.Get("level"), "W:enemy の level");
                var hpv = Opt(o.Get("hp"), "W:enemy の hp");
                int level = lv.HasValue ? Math.Max(1, Math.Min(20, LuaNumbers.TruncSat(lv.Value))) : 1;
                int? hp = hpv.HasValue ? (int?)Math.Max(1, Math.Min(1000000, LuaNumbers.TruncSat(hpv.Value))) : null;
                int x = lane == null ? Lu(o.Get("x"), "x", "W:enemy") : 0, y = lane == null ? Lu(o.Get("y"), "y", "W:enemy") : 0;
                EnemyState e;
                try { e = w.W.SpawnEnemy(type, level, x, y, lane, hp); }
                catch (ArgumentException ex) { throw new ScriptRuntimeException(ex.Message); }
                w.Drain();
                return w.Handles.Handle(EntityRef.Enemy(e.SpawnId));
            }));
            t.Set("cast", Fn("cast", a =>
            {
                s.WorldOf(a[0]);
                int slot = SlotOf(a.Count > 1 ? a[1] : DynValue.Nil, "W:cast");
                if (slot == w.MySlot) s.CastCovered = true;
                bool fired = w.W.ForceCast(slot);
                w.Drain();
                return DynValue.NewBoolean(fired);
            }));
            t.Set("fire", Fn("fire", a =>
            {
                s.WorldOf(a[0]);
                int slot = SlotOf(a.Count > 1 ? a[1] : DynValue.Nil, "W:fire");
                if (a.Count < 3 || a[2].Type != DataType.String) throw new ScriptRuntimeException("W:fire(h, \"on_attack\", 標的) の形で書きます");
                var arg = EntityRef.None;
                if (a.Count > 3 && !a[3].IsNil() && !w.Handles.TryRef(a[3], out arg)) throw new ScriptRuntimeException("W:fire の標的が正しくありません");
                var am = a.Count > 4 ? Opt(a[4], "W:fire の5つめ") : null;
                int amount = am.HasValue ? LuaNumbers.TruncSat(am.Value) : 0;
                if (slot == w.MySlot) s.HooksTouched.Add(a[2].String);
                int n = w.W.FireItemHook(slot, a[2].String, arg, amount);
                w.Drain();
                return DynValue.NewNumber(n);
            }));
            t.Set("run", Fn("run", a =>
            {
                s.WorldOf(a[0]);
                double sec = (a.Count > 1 ? Opt(a[1], "W:run の秒数") : null) ?? 0;
                if (sec < 0) sec = 0;
                if (sec > 600) sec = 600;
                int ticks = LuaNumbers.RoundSat(sec * 20.0);
                for (int i = 0; i < ticks; i++) { w.Sim.Step(); w.Drain(); }
                foreach (var h in w.Host.HooksRun) s.HooksTouched.Add(h);
                return DynValue.Nil;
            }));
            t.Set("events", Fn("events", a =>
            {
                s.WorldOf(a[0]);
                string kind = a.Count > 1 && a[1].Type == DataType.String ? a[1].String : null;
                w.Drain();
                var arr = new Table(s.Runtime.Script);
                foreach (var e in w.Events)
                {
                    var name = EventName(e.Kind);
                    if (kind != null && name != kind) continue;
                    var et = new Table(s.Runtime.Script);
                    et.Set("tick", DynValue.NewNumber(e.Tick));
                    et.Set("kind", DynValue.NewString(name));
                    if (!e.Source.IsNone) et.Set("src", w.Handles.Handle(e.Source));
                    if (!e.Target.IsNone && e.Target.Kind != EntityKind.Temple) et.Set("dst", w.Handles.Handle(e.Target));
                    if (e.Amount != 0) et.Set("amount", DynValue.NewNumber(e.Amount));
                    if (e.Status != null) et.Set("status", DynValue.NewString(e.Status));
                    if (e.Effect != null) et.Set("effect", DynValue.NewString(e.Effect));
                    if (e.Text != null) et.Set("text", DynValue.NewString(e.Text));
                    if (e.Hook != null) et.Set("hook", DynValue.NewString(e.Hook));
                    if (e.Duration != 0) et.Set("sec", DynValue.NewNumber(e.Duration / 20.0));
                    arr.Append(DynValue.NewTable(et));
                }
                return DynValue.NewTable(arr);
            }));
        }

        public static string EventName(SimEventKind k)
        {
            switch (k)
            {
                case SimEventKind.SkillCast: return "skill_cast";
                case SimEventKind.StatusOn: return "status_on";
                case SimEventKind.StatusOff: return "status_off";
                case SimEventKind.LuaLog: return "lua_log";
                case SimEventKind.LuaWarn: return "lua_warn";
                case SimEventKind.LuaError: return "lua_error";
                case SimEventKind.WaveEnd: return "wave_end";
                default: return k.ToString().ToLowerInvariant();
            }
        }
    }

    internal static class TestRunnerImpl
    {
        public const int TestInstrLimit = 2000000;

        public static TestReport Run(TestEnvironment env, StudentTestInput input, TestRunOptions options)
        {
            var report = new TestReport { Student = input.StudentId };
            var sw = Stopwatch.StartNew();
            bool cast = false;
            var touched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in input.TestFiles)
            {
                string file = kv.Key, src = kv.Value;
                List<string> names;
                try { names = Discover(env, input, file, src); }
                catch (Exception ex)
                {
                    report.Problems.Add(file + ": " + LuaRuntime.Message(ex));
                    report.Tests.Add(new TestCaseResult { File = file, Name = "(読み込み)", Passed = false, Message = LuaRuntime.Message(ex), Line = LuaSandbox.LineOf(LuaRuntime.Message(ex)) });
                    continue;
                }
                foreach (var name in names)
                {
                    if (options.Filter != null && name.IndexOf(options.Filter, StringComparison.Ordinal) < 0) continue;
                    var tc = new TestCaseResult { File = file, Name = name };
                    if (sw.ElapsedMilliseconds > options.TotalTimeoutMs)
                    {
                        tc.Message = "時間切れ（テスト全体で" + options.TotalTimeoutMs / 1000 + "秒まで）";
                        report.Tests.Add(tc);
                        continue;
                    }
                    var t0 = sw.ElapsedMilliseconds;
                    TestSession session = null;
                    try
                    {
                        session = new TestSession(env, input);
                        var chunk = session.Runtime.Compile(src, file);
                        session.Runtime.Call(chunk, null, null, null);
                        var fn = session.Runtime.Script.Globals.Get(name);
                        session.Runtime.Call(fn, null, null, null);
                        tc.Passed = true;
                    }
                    catch (Exception ex)
                    {
                        tc.Message = LuaRuntime.Message(ex);
                        tc.Line = LuaSandbox.LineOf(tc.Message);
                    }
                    if (session != null)
                    {
                        cast |= session.CastCovered;
                        foreach (var h in session.HooksTouched) touched.Add(h);
                        tc.Output = session.Output;
                    }
                    tc.DurationMs = (int)(sw.ElapsedMilliseconds - t0);
                    report.Tests.Add(tc);
                }
            }
            foreach (var t in report.Tests) { if (t.Passed) report.Passed++; else report.Failed++; }
            report.CastCovered = cast;
            if (input.Item != null)
                foreach (var h in input.Item.Hooks)
                    if (!touched.Contains(h)) report.HooksMissing.Add(h);
            report.DurationMs = (int)sw.ElapsedMilliseconds;
            if (report.Tests.Count == 0) report.Problems.Add("test_ で始まる関数がありません");
            if (!cast) report.Problems.Add("自分のユニットに W:cast をするテストがありません");
            foreach (var h in report.HooksMissing) report.Problems.Add("フック " + h + " を試すテストがありません");
            if (report.DurationMs > options.TotalTimeoutMs) report.Problems.Add("テスト全体が" + options.TotalTimeoutMs / 1000 + "秒をこえました");
            report.GateOk = report.Failed == 0 && report.Passed > 0 && report.Problems.Count == 0;
            return report;
        }

        /// <summary>Run the chunk once and list its test_* functions in definition order.</summary>
        private static List<string> Discover(TestEnvironment env, StudentTestInput input, string file, string src)
        {
            var session = new TestSession(env, input);
            var chunk = session.Runtime.Compile(src, file);
            session.Runtime.Call(chunk, null, null, null);
            var names = new List<string>();
            foreach (var kv in session.Runtime.Script.Globals.Pairs)
                if (kv.Key.Type == DataType.String && kv.Key.String.StartsWith("test_", StringComparison.Ordinal) && kv.Value.Type == DataType.Function)
                    names.Add(kv.Key.String);
            return names;
        }
    }
}

namespace Tensei.Library
{
    internal static class TestReportFormatter
    {
        public static string Japanese(TestReport r)
        {
            var sb = new StringBuilder();
            sb.Append("テスト結果: ").Append(r.Student).Append('\n');
            foreach (var t in r.Tests)
            {
                sb.Append(t.Passed ? "  ○ " : "  × ").Append(t.Name).Append("（").Append(t.File);
                if (!t.Passed && t.Line > 0) sb.Append(' ').Append(t.Line.ToString(CultureInfo.InvariantCulture)).Append("行目");
                sb.Append("）");
                if (!t.Passed) sb.Append("\n      ").Append(StripLocation(t.Message));
                sb.Append('\n');
                foreach (var o in t.Output) sb.Append("      print: ").Append(o).Append('\n');
            }
            sb.Append("合格 ").Append(r.Passed.ToString(CultureInfo.InvariantCulture)).Append(" / 不合格 ").Append(r.Failed.ToString(CultureInfo.InvariantCulture))
              .Append("（").Append((r.DurationMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)).Append("秒）\n");
            foreach (var p in r.Problems) sb.Append("  ! ").Append(p).Append('\n');
            sb.Append(r.GateOk ? "→ OK（ゲート4を通ります）\n" : "→ まだです（上の「×」と「!」を直しましょう）\n");
            return sb.ToString();
        }

        /// <summary>"tests/x.lua:(7,2-30): msg" → "msg".</summary>
        private static string StripLocation(string m)
        {
            if (m == null) return "";
            int i = m.IndexOf("):", StringComparison.Ordinal);
            return i >= 0 && m.IndexOf(":(", StringComparison.Ordinal) >= 0 && i < 80 ? m.Substring(i + 2).TrimStart() : m;
        }
    }
}
