using System;
using System.Collections.Generic;
using MoonSharp.Interpreter;
using Newtonsoft.Json.Linq;
using Tensei.Core;
using Tensei.Library.Lua;

namespace Tensei.Library
{
    /// <summary>
    /// The Lua script host (IScriptHost, 20-lua-api §6–§7), found by <see cref="ScriptHosts"/> by name. One sandboxed
    /// script instance per unit skill and per (item, holder); errors and limit breaches disable only that instance.
    /// </summary>
    public sealed class LuaScriptHost : IScriptHost
    {
        public static readonly string[] ItemHooks = { "on_wave_start", "on_attack", "on_skill", "on_hurt", "on_kill", "on_down", "on_revive", "on_timer" };

        private SimWorld _world;
        private readonly List<ScriptInstance> _skills = new List<ScriptInstance>();            // by slot (null = none)
        private readonly List<List<ScriptInstance>> _items = new List<List<ScriptInstance>>();  // by slot, by equip index
        private readonly List<Deferred> _deferred = new List<Deferred>();
        private long _seq;
        private readonly Action<string> _print;

        internal LibraryRegistry Registry { get; }

        private sealed class Deferred
        {
            public int Tick;
            public long Seq;
            public ScriptInstance Owner;
            public DynValue Fn;
            public string Hook;
        }

        public LuaScriptHost() : this(null) { }

        /// <summary><paramref name="print"/> receives print() output (tests); waves pass null (no-op).</summary>
        public LuaScriptHost(Action<string> print)
        {
            Registry = LibraryRegistry.Default;
            _print = print;
        }

        public void Attach(SimWorld world)
        {
            _world = world;
            for (int slot = 0; slot < world.Units.Count; slot++) AttachUnit(slot);
        }

        /// <summary>Compile the skill and item scripts of a unit (wave start, or a unit added to a test world).</summary>
        public void AttachUnit(int slot)
        {
            while (_skills.Count <= slot) { _skills.Add(null); _items.Add(new List<ScriptInstance>()); }
            var u = _world.Units[slot];
            var spec = u.Spec;
            if (!string.IsNullOrEmpty(spec.Skill?.Lua))
            {
                var inst = new ScriptInstance(this, _world, slot, true, null);
                var err = inst.Load(spec.Skill.Lua, spec.Skill.Params, new[] { "cast" }, _print);
                if (err == null && !inst.Has("cast")) err = inst.Disable("function cast(me) がありません");
                if (err != null) _world.ReportScriptError(slot, inst.Name, "load", err);
                _skills[slot] = inst;
            }
            var list = _items[slot];
            list.Clear();
            foreach (var it in u.Items)
            {
                if (string.IsNullOrEmpty(it.Lua) || it.Hooks == null || it.Hooks.Count == 0) { list.Add(null); continue; }
                var inst = new ScriptInstance(this, _world, slot, false, it);
                var err = inst.Load(it.Lua, it.Params, it.Hooks, _print);
                if (err != null) _world.ReportScriptError(slot, inst.Name, "load", err);
                list.Add(inst);
            }
        }

        private ScriptInstance Skill(int slot) => slot >= 0 && slot < _skills.Count ? _skills[slot] : null;

        private ScriptInstance ItemInst(int slot, int index)
        {
            if (slot < 0 || slot >= _items.Count) return null;
            var l = _items[slot];
            return index >= 0 && index < l.Count ? l[index] : null;
        }

        public bool HasSkill(int slot) => Skill(slot)?.Has("cast") ?? false;

        public void CastSkill(int slot) => Skill(slot)?.Run("cast", "cast", DynValue.Nil, DynValue.Nil);

        public bool HasItemHook(int slot, int equipIndex, string hook)
        {
            var inst = ItemInst(slot, equipIndex);
            return inst != null && inst.Item.Hooks.Contains(hook) && inst.Has(hook);
        }

        public void RunItemHook(int slot, int equipIndex, string hook, EntityRef arg, int amount)
        {
            var inst = ItemInst(slot, equipIndex);
            if (inst == null) return;
            DynValue a = DynValue.Nil, b = DynValue.Nil;
            switch (hook)
            {
                case "on_attack": case "on_kill": a = inst.Handle(arg); break;
                case "on_hurt": a = inst.Handle(arg); b = DynValue.NewNumber(amount); break;
            }
            inst.Run(hook, hook, a, b);
        }

        internal void Schedule(ScriptInstance owner, int tick, DynValue fn, string hook)
            => _deferred.Add(new Deferred { Tick = tick, Seq = ++_seq, Owner = owner, Fn = fn, Hook = hook });

        public void RunDeferred(int tick)
        {
            if (_deferred.Count == 0) return;
            var due = new List<Deferred>();
            for (int i = 0; i < _deferred.Count; i++)
                if (_deferred[i].Tick <= tick) { due.Add(_deferred[i]); _deferred.RemoveAt(i--); }
            due.Sort((x, y) => x.Tick != y.Tick ? x.Tick.CompareTo(y.Tick) : x.Seq.CompareTo(y.Seq));
            foreach (var d in due)
            {
                d.Owner.PendingAfter--;
                var u = _world.UnitBySlot(d.Owner.Slot);
                if (u == null || !u.Alive) continue; // not called while the holder is down
                d.Owner.RunFunction(d.Fn, d.Hook, DynValue.Nil, DynValue.Nil);
            }
        }

        public bool TryEvaluateTrigger(int slot, TriggerSpec trigger, out bool satisfied)
        {
            satisfied = false;
            var entry = Registry.Find(EntryKind.Trigger, trigger?.Kind ?? "");
            if (entry == null || entry.BuiltIn) return false;
            try
            {
                var tr = (ITrigger)Activator.CreateInstance(entry.Type);
                for (int i = 0; i < entry.Params.Count; i++)
                {
                    var p = entry.Params[i];
                    decimal? v = null;
                    if (p.Name == "count" && trigger.Count.HasValue) v = trigger.Count.Value;
                    else if (p.Name == "range" && trigger.Range.HasValue) v = trigger.Range.Value;
                    else if (p.Name == "pct" && trigger.Pct.HasValue) v = trigger.Pct.Value;
                    else if (trigger.Extra != null && trigger.Extra.TryGetValue(p.Name, out var tok) && (tok.Type == JTokenType.Integer || tok.Type == JTokenType.Float)) v = tok.Value<decimal>();
                    if (!v.HasValue || p.Kind == ParamKind.Choice || p.Kind == ParamKind.Point || p.Kind == ParamKind.Direction) continue;
                    int iv = p.Kind == ParamKind.Seconds ? Units.SecondsToTicks(v.Value) : p.Kind == ParamKind.Cells ? Units.CellsToLu(v.Value) : IntMath.RoundToInt(v.Value);
                    entry.Fields[i].SetValue(tr, iv);
                }
                satisfied = tr.IsSatisfied(new TriggerContext { World = new WorldApi(_world, EntityRef.Unit(slot)), Slot = slot, Trigger = trigger });
            }
            catch (Exception) { satisfied = false; }
            return true;
        }

        /// <summary>Instance of a unit's skill script (test API).</summary>
        internal ScriptInstance SkillInstance(int slot) => Skill(slot);

        public void Dispose()
        {
            _deferred.Clear();
            _skills.Clear();
            _items.Clear();
        }
    }
}

namespace Tensei.Library
{
    /// <summary>MoonSharp sandbox entry points that need no world.</summary>
    internal static class LuaSandbox
    {
        /// <summary>Compile + run the chunk once in a fresh sandbox (instruction limit applies); list global functions.</summary>
        public static LuaCheckResult CheckSource(string source, string chunkName, string kind)
        {
            var res = new LuaCheckResult();
            var limits = new LuaLimits();
            try
            {
                if (System.Text.Encoding.UTF8.GetByteCount(source ?? "") > limits.SourceMaxBytes)
                {
                    res.Message = "スクリプトが大きすぎます（" + limits.SourceMaxBytes / 1024 + "KBまで）";
                    return res;
                }
                var rt = new LuaRuntime(limits, null);
                var s = rt.Script;
                if (kind == "test") Testing.TestApi.InstallStubs(s);
                var meta = new Table(s);
                meta.Set("__index", DynValue.NewCallback((c, a) => DynValue.NewNumber(1), "__index"));
                var p = new Table(s) { MetaTable = meta };
                s.Globals.Set("P", DynValue.NewTable(p));
                var chunk = rt.Compile(source ?? "", chunkName);
                rt.Call(chunk, null, null, null);
                var fns = new List<string>();
                foreach (var kv in s.Globals.Pairs)
                    if (kv.Key.Type == DataType.String && kv.Value.Type == DataType.Function) fns.Add(kv.Key.String);
                fns.Sort(StringComparer.Ordinal);
                res.Functions = fns;
                res.Ok = true;
            }
            catch (Exception ex)
            {
                res.Ok = false;
                res.Message = LuaRuntime.Message(ex);
                res.Line = LineOf(res.Message);
            }
            return res;
        }

        /// <summary>"chunk:(7,2-30): …" → 7.</summary>
        internal static int LineOf(string decorated)
        {
            if (decorated == null) return 0;
            int i = decorated.IndexOf(":(", StringComparison.Ordinal);
            if (i < 0) return 0;
            int j = i + 2, n = 0;
            while (j < decorated.Length && char.IsDigit(decorated[j])) { n = n * 10 + (decorated[j] - '0'); j++; }
            return n;
        }
    }
}
