using System;
using System.Collections.Generic;
using MoonSharp.Interpreter;
using Tensei.Core;

namespace Tensei.Library.Lua
{
    /// <summary>
    /// One student script bound to one unit: the unit's skill, or one item as run by one holder (20-lua-api §4, §6).
    /// Owns its own MoonSharp Script — nothing is shared between instances (no state leaks between units).
    /// </summary>
    internal sealed class ScriptInstance
    {
        public readonly LuaScriptHost Host;
        public readonly SimWorld World;
        public readonly int Slot;
        public readonly string Name;      // "skill:<id>" | "item:<item id>"
        public readonly bool IsSkill;
        public readonly ItemSpec Item;    // items only
        public LuaRuntime Runtime { get; private set; }
        public bool Disabled { get; private set; }
        public int PendingAfter;

        private readonly Dictionary<string, DynValue> _functions = new Dictionary<string, DynValue>(StringComparer.Ordinal);
        private readonly Dictionary<Table, EntityRef> _refOf = new Dictionary<Table, EntityRef>(RefEq<Table>.Instance);
        private readonly Dictionary<EntityRef, Table> _handleOf = new Dictionary<EntityRef, Table>();
        private readonly Dictionary<EntityRef, LastKnown> _last = new Dictionary<EntityRef, LastKnown>();
        private readonly Dictionary<string, DynValue> _methods = new Dictionary<string, DynValue>(StringComparer.Ordinal);
        private Table _handleMeta;
        private Table _me;
        private readonly EntityRef _self;

        // per hook call
        private string _hook = "";
        private int _calls, _targets, _logs;
        private bool _warnedTargets, _warnedLogs;
        private ShapeInfo _lastShape;

        private sealed class LastKnown { public int MaxHp, X, Y; }

        public ScriptInstance(LuaScriptHost host, SimWorld world, int slot, bool isSkill, ItemSpec item)
        {
            Host = host; World = world; Slot = slot; IsSkill = isSkill; Item = item;
            _self = EntityRef.Unit(slot);
            Name = isSkill ? "skill:" + world.Units[slot].Id : "item:" + item.Id;
        }

        /// <summary>Observer mode (student test scripts): handles only, no `me`, on an existing runtime.</summary>
        public static ScriptInstance Observer(LuaScriptHost host, SimWorld world, LuaRuntime runtime)
        {
            var si = new ScriptInstance(host, world, -1, false, new ItemSpec { Id = "test" });
            si.Runtime = runtime;
            si._handleMeta = new Table(runtime.Script);
            si._handleMeta.Set("__index", DynValue.NewCallback((ctx, args) => si.Index(args[0].Table, args[1]), "__index"));
            si._handleMeta.Set("__newindex", DynValue.NewCallback((ctx, args) => throw new ScriptRuntimeException("読み取り専用です"), "__newindex"));
            return si;
        }

        private LuaLimits Limits => World.Rules.Lua;
        private LibraryRegistry Reg => Host.Registry;

        /// <summary>Compile and run the chunk (defines functions). Returns an error message or null.</summary>
        public string Load(string source, IDictionary<string, decimal> parameters, IEnumerable<string> expectedFunctions, Action<string> print)
        {
            try
            {
                if (source == null) source = "";
                if (System.Text.Encoding.UTF8.GetByteCount(source) > Limits.SourceMaxBytes) return Disable("スクリプトが大きすぎます（" + Limits.SourceMaxBytes / 1024 + "KBまで）");
                Runtime = new LuaRuntime(Limits, print);
                var s = Runtime.Script;
                _handleMeta = new Table(s);
                _handleMeta.Set("__index", DynValue.NewCallback((ctx, args) => Index(args[0].Table, args[1]), "__index"));
                _handleMeta.Set("__newindex", DynValue.NewCallback((ctx, args) => throw new ScriptRuntimeException("読み取り専用です"), "__newindex"));
                _me = HandleFor(_self);
                s.Globals.Set("P", DynValue.NewTable(ReadOnlyParams(s, parameters)));
                var chunk = Runtime.Compile(source, Name);
                Begin("load");
                Runtime.Call(chunk, null, null, null);
                foreach (var fn in expectedFunctions)
                {
                    var f = s.Globals.Get(fn);
                    if (f.Type == DataType.Function) _functions[fn] = f;
                }
                return null;
            }
            catch (Exception ex)
            {
                return Disable(LuaRuntime.Message(ex));
            }
        }

        public string Disable(string message)
        {
            Disabled = true;
            return message;
        }

        public bool Has(string fn) => !Disabled && _functions.ContainsKey(fn);

        public IEnumerable<string> Functions => _functions.Keys;

        private Table ReadOnlyParams(Script s, IDictionary<string, decimal> ps)
        {
            var values = new Table(s);
            if (ps != null)
            {
                var keys = new List<string>(ps.Keys);
                keys.Sort(StringComparer.Ordinal);
                foreach (var k in keys) values.Set(k, DynValue.NewNumber(LuaRuntime.DecimalToDouble(ps[k])));
            }
            var proxy = new Table(s);
            var meta = new Table(s);
            meta.Set("__index", DynValue.NewTable(values));
            meta.Set("__newindex", DynValue.NewCallback((ctx, args) => throw new ScriptRuntimeException("P は書きかえられません"), "__newindex"));
            proxy.MetaTable = meta;
            return proxy;
        }

        private void Begin(string hook)
        {
            _hook = hook;
            _calls = 0; _targets = 0; _logs = 0;
            _warnedTargets = false; _warnedLogs = false;
            _lastShape = null;
        }

        /// <summary>Run a hook function as this instance. Errors disable the script and are reported (20-lua-api §7).</summary>
        public void Run(string fn, string hook, DynValue a, DynValue b)
        {
            if (!Has(fn)) return;
            RunFunction(_functions[fn], hook, a, b);
        }

        public void RunFunction(DynValue f, string hook, DynValue a, DynValue b)
        {
            if (Disabled) return;
            Begin(hook);
            try
            {
                Runtime.Call(f, DynValue.NewTable(_me), a, b);
            }
            catch (Exception ex)
            {
                string msg = ex is InterpreterException || ex is LuaLimitException ? LuaRuntime.Message(ex) : "ライブラリの内部エラー: " + LuaRuntime.Message(ex);
                Disabled = true;
                World.ReportScriptError(Slot, Name, hook, msg);
            }
        }

        // ------------------------------------------------------------------ handles

        public DynValue Handle(EntityRef e) => e.IsNone ? DynValue.Nil : DynValue.NewTable(HandleFor(e));

        public Table HandleFor(EntityRef e)
        {
            if (_handleOf.TryGetValue(e, out var t)) return t;
            t = new Table(Runtime.Script) { MetaTable = _handleMeta };
            _handleOf[e] = t;
            _refOf[t] = e;
            return t;
        }

        public bool TryRef(DynValue v, out EntityRef e)
        {
            e = EntityRef.None;
            return v.Type == DataType.Table && _refOf.TryGetValue(v.Table, out e);
        }

        private DynValue Index(Table t, DynValue key)
        {
            if (!_refOf.TryGetValue(t, out var e) || key.Type != DataType.String) return DynValue.Nil;
            string k = key.String;
            if (ReferenceEquals(t, _me))
            {
                var m = MeMethod(k);
                if (m != null) return m;
            }
            if (k == "has") return Method("has", Has);
            if (e.IsUnit)
            {
                var u = World.UnitBySlot(e.Id);
                if (u == null) return DynValue.Nil;
                switch (k)
                {
                    case "kind": return DynValue.NewString("unit");
                    case "id": return DynValue.NewString(u.Id);
                    case "name": return DynValue.NewString(u.Spec.Name ?? "");
                    case "nickname": return DynValue.NewString(u.Spec.Nickname ?? "");
                    case "hp": return DynValue.NewNumber(u.Hp);
                    case "max_hp": return DynValue.NewNumber(u.MaxHp);
                    case "atk": return DynValue.NewNumber(World.EffectiveAtk(u));
                    case "range": return DynValue.NewNumber(World.EffectiveRange(u) / 1000.0);
                    case "interval": return DynValue.NewNumber(World.EffectiveInterval(u) / 20.0);
                    case "x": return DynValue.NewNumber(u.X / 1000.0);
                    case "y": return DynValue.NewNumber(u.Y / 1000.0);
                    case "facing": return DynValue.NewNumber(u.Facing);
                    case "alive": return DynValue.NewBoolean(u.Alive);
                    default: return DynValue.Nil;
                }
            }
            if (e.IsEnemy)
            {
                var en = World.EnemyById(e.Id);
                if (en != null) _last[e] = new LastKnown { MaxHp = en.MaxHp, X = en.X, Y = en.Y };
                _last.TryGetValue(e, out var lk);
                switch (k)
                {
                    case "kind": return DynValue.NewString("enemy");
                    case "id": return DynValue.NewNumber(e.Id);
                    case "name": return en != null ? DynValue.NewString(en.Archetype.Ja ?? "") : DynValue.Nil;
                    case "type": return en != null ? DynValue.NewString(en.Type) : DynValue.Nil;
                    case "hp": return DynValue.NewNumber(en != null && en.Alive ? en.Hp : 0);
                    case "max_hp": return lk != null ? DynValue.NewNumber(lk.MaxHp) : DynValue.Nil;
                    case "x": return lk != null ? DynValue.NewNumber(lk.X / 1000.0) : DynValue.Nil;
                    case "y": return lk != null ? DynValue.NewNumber(lk.Y / 1000.0) : DynValue.Nil;
                    case "alive": return DynValue.NewBoolean(en != null && en.Alive);
                    case "is_boss": return DynValue.NewBoolean(en != null && en.IsBoss);
                    case "is_ranged": return DynValue.NewBoolean(en != null && en.Archetype.Range >= SelectorNames.RangedThreshold);
                    case "remaining": return en != null ? DynValue.NewNumber(World.Remaining(en) / 1000.0) : DynValue.NewNumber(0);
                    default: return DynValue.Nil;
                }
            }
            return DynValue.Nil;
        }

        private DynValue Method(string name, Func<CallbackArguments, DynValue> body)
        {
            if (_methods.TryGetValue(name, out var m)) return m;
            m = DynValue.NewCallback((ctx, args) => body(args), name);
            _methods[name] = m;
            return m;
        }

        private DynValue Has(CallbackArguments args)
        {
            if (args.Count < 2 || !TryRef(args[0], out var e)) throw new ScriptRuntimeException("h:has(\"slow\") の形で呼んでください");
            if (args[1].Type != DataType.String || !StatusKeys.TryParse(args[1].String, out var key)) throw new ScriptRuntimeException("知らない状態です: " + args[1].ToPrintString());
            return DynValue.NewBoolean(World.HasStatus(e, key));
        }

        private DynValue MeMethod(string k)
        {
            switch (k)
            {
                case "find": return Method("find", a => Find(a, false));
                case "first": return Method("first", a => Find(a, true));
                case "area": return Method("area", Area);
                case "after": return Method("after", After);
                case "log": return Method("log", Log);
                case "now": return Method("now", a => DynValue.NewNumber(World.Tick / 20.0));
            }
            var eff = Reg.Find(EntryKind.Effect, k);
            if (eff != null) return Method(k, a => Effect(eff, a));
            return null;
        }

        private void CheckMe(CallbackArguments a, string what)
        {
            if (a.Count < 1 || a[0].Type != DataType.Table || !ReferenceEquals(a[0].Table, _me))
                throw new ScriptRuntimeException("me:" + what + "(…) の形で呼んでください");
        }

        private void CountCall()
        {
            if (++_calls > Limits.CallsLimit) throw new LuaLimitException(LuaRuntime.TooLong + "（1回に呼べるのは" + Limits.CallsLimit + "回まで）");
        }

        private void Warn(string message) => World.ReportScriptWarning(Slot, Name, _hook, message);

        private static Table Opts(CallbackArguments a, int i)
        {
            if (a.Count <= i || a[i].IsNil()) return null;
            if (a[i].Type != DataType.Table) throw new ScriptRuntimeException("オプションは { … } の形で書きます");
            return a[i].Table;
        }

        private Side ReadSide(Table opts)
        {
            var v = opts?.Get("side") ?? DynValue.Nil;
            if (v.IsNil()) return Side.Enemy;
            if (v.Type == DataType.String && v.String == "enemy") return Side.Enemy;
            if (v.Type == DataType.String && v.String == "ally") return Side.Ally;
            throw new ScriptRuntimeException("side は \"enemy\" か \"ally\" です");
        }

        /// <summary>Every Lua number that enters the library goes through <see cref="LuaNumbers"/> (REQ-0030):
        /// <paramref name="what"/> names the call and the argument ("me:slow の sec") for the student's error message.</summary>
        private static double Number(DynValue v, string what) => LuaNumbers.Finite(v, what);

        /// <summary>Documented range: clamp with a lua_warn (20-lua-api §5). <paramref name="name"/> is the warning label.</summary>
        private double Clamp(double v, double min, double max, string name)
        {
            if (v < min) { Warn(name + " は " + Fmt(min) + "〜" + Fmt(max) + " です（" + Fmt(v) + " → " + Fmt(min) + "）"); return min; }
            if (v > max) { Warn(name + " は " + Fmt(min) + "〜" + Fmt(max) + " です（" + Fmt(v) + " → " + Fmt(max) + "）"); return max; }
            return v;
        }

        private static string Fmt(double d) => LuaNumbers.Text(d);

        private static int Round(double v) => LuaNumbers.RoundSat(v);

        // ------------------------------------------------------------------ find / first / area

        private DynValue Find(CallbackArguments a, bool firstOnly)
        {
            CheckMe(a, firstOnly ? "first" : "find");
            CountCall();
            if (a.Count < 2 || a[1].Type != DataType.String) throw new ScriptRuntimeException("選び方（\"most_advanced\" など）を書いてください");
            var entry = Reg.Find(EntryKind.Selector, a[1].String);
            if (entry == null) throw new ScriptRuntimeException("知らない選び方です: " + a[1].String);
            var opts = Opts(a, 2);
            var side = ReadSide(opts);
            string call = firstOnly ? "me:first" : "me:find";
            int count = 1;
            if (!firstOnly && opts != null && !opts.Get("count").IsNil()) count = Round(Clamp(Number(opts.Get("count"), call + " の count"), 1, 25, "count"));
            int range = World.EffectiveRange(_self);
            if (opts != null && !opts.Get("range").IsNil()) range = Round(Clamp(Number(opts.Get("range"), call + " の range"), 0, 18, "range") * 1000.0);
            var res = new List<EntityRef>();
            bool sideOk = entry.Side == Side.Either || entry.Side == side;
            if (sideOk)
            {
                var sel = (ISelector)Activator.CreateInstance(entry.Type);
                Fill(sel, entry, opts, entry.Name, null, call + "(\"" + entry.Name + "\")");
                sel.Select(new SelectContext { World = new WorldApi(World, _self), Caster = _self, Side = side, RangeLu = range }, res);
            }
            if (firstOnly) return res.Count > 0 ? Handle(res[0]) : DynValue.Nil;
            var arr = new Table(Runtime.Script);
            for (int i = 0; i < res.Count && i < count; i++) arr.Append(Handle(res[i]));
            return DynValue.NewTable(arr);
        }

        private DynValue Area(CallbackArguments a)
        {
            CheckMe(a, "area");
            CountCall();
            if (a.Count < 2 || a[1].Type != DataType.String) throw new ScriptRuntimeException("範囲の形（\"circle\" など）を書いてください");
            var entry = Reg.Find(EntryKind.Shape, a[1].String);
            if (entry == null) throw new ScriptRuntimeException("知らない範囲の形です: " + a[1].String);
            var opts = Opts(a, 2);
            var side = ReadSide(opts);
            var shape = (IShape)Activator.CreateInstance(entry.Type);
            Fill(shape, entry, opts, entry.Name, null, "me:area(\"" + entry.Name + "\")");
            var ctx = new ShapeContext { World = new WorldApi(World, _self), Caster = _self, Side = side };
            var info = shape.Resolve(ctx);
            _lastShape = info;
            if (World.CurrentCast != null && World.CurrentCast.Shape == null && IsSkill) World.CurrentCast.Shape = info;
            var res = new List<EntityRef>();
            Builtins.ShapeFill.Collect(ctx, shape, info, res);
            var arr = new Table(Runtime.Script);
            foreach (var r in res) arr.Append(Handle(r));
            return DynValue.NewTable(arr);
        }

        // ------------------------------------------------------------------ effects

        private static readonly HashSet<string> MidHooks = new HashSet<string> { "on_timer", "on_kill", "on_skill", "on_down", "on_revive" };
        private static readonly HashSet<string> FastHooks = new HashSet<string> { "on_attack", "on_hurt" };

        /// <summary>Power cap per hook (20-lua-api §5 item caps).</summary>
        public static int PowerCap(string hook)
        {
            if (hook == "on_timer") return 300;
            if (MidHooks.Contains(hook)) return 200;
            if (FastHooks.Contains(hook)) return 50;
            return int.MaxValue;
        }

        private DynValue Effect(RegistryEntry entry, CallbackArguments a)
        {
            CheckMe(a, entry.Name);
            CountCall();
            var targets = new List<EntityRef>();
            if (a.Count > 1 && !a[1].IsNil())
            {
                if (TryRef(a[1], out var single)) targets.Add(single);
                else if (a[1].Type == DataType.Table)
                {
                    var t = a[1].Table;
                    for (int i = 1; ; i++)
                    {
                        var v = t.Get(i);
                        if (v.IsNil()) break;
                        if (!TryRef(v, out var r)) throw new ScriptRuntimeException(entry.Name + " の標的が正しくありません（" + i + "番目）");
                        targets.Add(r);
                    }
                }
                else throw new ScriptRuntimeException(entry.Name + " の標的が正しくありません");
            }
            var opts = Opts(a, 2);
            if (FastHooks.Contains(_hook) && (entry.CapsAs == "stun" || entry.CapsAs == "knockback"))
            {
                Warn(entry.Name + " は " + _hook + " では使えません");
                return DynValue.NewNumber(0);
            }
            int room = Limits.TargetsLimit - _targets;
            if (targets.Count > room)
            {
                if (!_warnedTargets) { Warn("1回に効果を与えられるのは" + Limits.TargetsLimit + "回までです"); _warnedTargets = true; }
                targets.RemoveRange(Math.Max(0, room), targets.Count - Math.Max(0, room));
            }
            _targets += targets.Count;
            var effect = (IEffect)Activator.CreateInstance(entry.Type);
            Fill(effect, entry, opts, entry.Name, entry.CapsAs, "me:" + entry.Name);
            int n;
            try
            {
                n = effect.Apply(new EffectContext { World = new WorldApi(World, _self), Caster = _self, Hook = _hook, Effect = entry.Name }, targets);
            }
            catch (LuaApiException ex) { throw new ScriptRuntimeException(ex.Message); }
            catch (Exception ex) when (!(ex is InterpreterException) && !(ex is LuaLimitException))
            {
                throw new ScriptRuntimeException("ライブラリの内部エラー（" + entry.Name + "）: " + ex.Message);
            }
            World.Emit(new SimEvent { Kind = SimEventKind.Effect, Source = _self, Effect = entry.Name, Amount = n, Shape = _lastShape, Unit = World.Units[Slot].Id, Script = Name, Hook = _hook });
            return DynValue.NewNumber(n);
        }

        /// <summary>Fill [Param] fields from the Lua opts table, clamping with lua_warn (20-lua-api §5). <paramref name="call"/>
        /// ("me:slow", "me:area(\"circle\")") names the call in error messages (REQ-0030).</summary>
        private void Fill(object target, RegistryEntry entry, Table opts, string what, string capsAs, string call)
        {
            var ps = entry.Params;
            for (int i = 0; i < ps.Count; i++)
            {
                var p = ps[i];
                var f = entry.Fields[i];
                var v = opts?.Get(p.Name) ?? DynValue.Nil;
                if (v.IsNil())
                {
                    if (p.Optional) continue;
                    throw new ScriptRuntimeException(what + " の " + p.Name + " がありません");
                }
                string label = what + "." + p.Name;      // warnings (unchanged wording)
                string arg = call + " の " + p.Name;     // errors: the call and the argument
                switch (p.Kind)
                {
                    case ParamKind.Choice:
                    {
                        var choices = (p.Choices ?? "").Split(',');
                        if (v.Type != DataType.String || Array.IndexOf(choices, v.String) < 0)
                            throw new ScriptRuntimeException(label + " は " + string.Join(" / ", choices) + " のどれかです");
                        f.SetValue(target, v.String);
                        continue;
                    }
                    case ParamKind.Point:
                    {
                        if (TryRef(v, out var r))
                        {
                            if (!World.TryPosition(r, out int x, out int y)) throw new ScriptRuntimeException(label + " の標的はもういません");
                            f.SetValue(target, new LuPoint(x, y));
                        }
                        else if (v.Type == DataType.Table)
                        {
                            double x = Number(v.Table.Get("x"), arg + ".x"), y = Number(v.Table.Get("y"), arg + ".y");
                            x = Clamp(x, -1, 19, label + ".x"); y = Clamp(y, -1, 19, label + ".y");
                            f.SetValue(target, new LuPoint(Round(x * 1000.0), Round(y * 1000.0)));
                        }
                        else throw new ScriptRuntimeException(label + " は標的か { x = , y = } です");
                        continue;
                    }
                    case ParamKind.Direction:
                    {
                        int deg;
                        if (v.Type == DataType.String && v.String == "facing") deg = World.FacingOf(_self);
                        else if (TryRef(v, out var r)) deg = DirectionTo(r);
                        else deg = Trig.Norm(Round(Number(v, arg)));   // any finite angle; saturating, then 0..359
                        f.SetValue(target, deg);
                        continue;
                    }
                }
                double d = Number(v, arg);
                double max = p.Max, min = p.Min;
                if (p.Kind == ParamKind.Power) max = Math.Min(max, PowerCap(_hook));
                if (capsAs == "stun" && p.Kind == ParamKind.Seconds && MidHooks.Contains(_hook)) max = Math.Min(max, 1);
                if (capsAs == "slow" && p.Kind == ParamKind.Percent && FastHooks.Contains(_hook)) max = Math.Min(max, 30);
                d = Clamp(d, min, max, label);
                double scaled = p.Kind == ParamKind.Seconds ? d * 20.0 : p.Kind == ParamKind.Cells ? d * 1000.0 : d;
                // a param without a documented range (extensions may omit Min/Max) that does not fit the int field:
                // an error, never a silent wrap or saturation (REQ-0030, proposed)
                if (!LuaNumbers.FitsInt(scaled)) throw new ScriptRuntimeException(arg + " が大きすぎます（" + Fmt(d) + "）");
                int iv = Round(scaled);
                if (p.Kind == ParamKind.Seconds) iv = Math.Max(1, iv);
                f.SetValue(target, iv);
            }
        }

        /// <summary>Integer heading (0 = board top, clockwise) from me to an entity: the table angle with the largest dot product.</summary>
        private int DirectionTo(EntityRef r)
        {
            World.TryPosition(_self, out int sx, out int sy);
            if (!World.TryPosition(r, out int tx, out int ty)) return World.FacingOf(_self);
            long vx = (long)tx - sx, vy = (long)ty - sy;
            if (vx == 0 && vy == 0) return World.FacingOf(_self);
            int best = 0; long bestDot = long.MinValue;
            for (int d = 0; d < 360; d++)
            {
                Trig.Direction(d, out int dx, out int dy);
                long dot = vx * dx + vy * dy;
                if (dot > bestDot) { bestDot = dot; best = d; }
            }
            return best;
        }

        // ------------------------------------------------------------------ after / log

        private DynValue After(CallbackArguments a)
        {
            CheckMe(a, "after");
            CountCall();
            double sec = Clamp(Number(a.Count > 1 ? a[1] : DynValue.Nil, "me:after の秒数"), 0.05, 30, "after の秒数");
            if (a.Count < 3 || a[2].Type != DataType.Function) throw new ScriptRuntimeException("me:after(秒, function() … end) の形で呼んでください");
            if (PendingAfter >= Limits.AfterLimit) throw new ScriptRuntimeException("me:after は同時に" + Limits.AfterLimit + "個までです");
            int ticks = Math.Max(1, Round(sec * 20.0));
            Host.Schedule(this, World.Tick + ticks, a[2], _hook);
            PendingAfter++;
            return DynValue.Nil;
        }

        private DynValue Log(CallbackArguments a)
        {
            CheckMe(a, "log");
            if (++_logs > Limits.LogLimit)
            {
                if (!_warnedLogs) { Warn("me:log は1回に" + Limits.LogLimit + "行までです"); _warnedLogs = true; }
                return DynValue.Nil;
            }
            var v = a.Count > 1 ? a[1] : DynValue.Nil;
            // a number is shown with LuaNumbers.Text (≤ 2 decimals; Infinity / NaN as text, not an error: me:log is for looking)
            string text =v.Type == DataType.String ? v.String : v.Type == DataType.Number ? Fmt(v.Number) : v.Type == DataType.Boolean ? (v.Boolean ? "true" : "false") : v.IsNil() ? "nil" : v.Type.ToString().ToLowerInvariant();
            World.LogText(_self, text, Name, _hook);
            return DynValue.Nil;
        }
    }
}
