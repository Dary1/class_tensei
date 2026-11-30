using System;
using System.Collections.Generic;
using Tensei.Core;

namespace Tensei.Library
{
    /// <summary>Which side an effect / selector / shape acts on (20-lua-api §3, §5).</summary>
    public enum Side
    {
        Enemy = 0,
        Ally = 1,
        /// <summary>Valid on both sides; the Lua <c>side</c> option chooses (default enemy).</summary>
        Either = 2,
    }

    /// <summary>How a Lua option value is converted before it reaches an extension field (20-lua-api §9).</summary>
    public enum ParamKind
    {
        /// <summary>Lua seconds → int ticks (RoundHalfAwayFromZero(sec × 20), ≥ 1).</summary>
        Seconds,
        /// <summary>Lua マス → int lu.</summary>
        Cells,
        /// <summary>% of the caster's ATK → int; capped by the hook's power cap (20-lua-api §5).</summary>
        Power,
        /// <summary>Percent → int.</summary>
        Percent,
        /// <summary>Integer count.</summary>
        Count,
        /// <summary>Degrees → int 0..359.</summary>
        Degrees,
        /// <summary>Plain number → int (rounded half away from zero).</summary>
        Number,
        /// <summary>One of <see cref="ParamAttribute.Choices"/> → string.</summary>
        Choice,
        /// <summary>"facing" / handle / degrees → int degrees (shapes).</summary>
        Direction,
        /// <summary>handle or {x=, y=} in マス → <see cref="LuPoint"/> (shapes).</summary>
        Point,
    }

    /// <summary>A point in lu.</summary>
    public struct LuPoint
    {
        public int X;
        public int Y;
        public LuPoint(int x, int y) { X = x; Y = y; }
    }

    /// <summary>Common metadata of every registry entry. <see cref="Ja"/> and <see cref="Help"/> are required:
    /// the handout 「効果の一覧」 is generated from them (20-lua-api §11).</summary>
    public abstract class LuaEntryAttribute : Attribute
    {
        protected LuaEntryAttribute(string name) { Name = name; }
        /// <summary>snake_case ASCII, unique, not shadowing a built-in.</summary>
        public string Name { get; }
        public string Ja { get; set; } = "";
        /// <summary>Japanese description; may reference params as {name} (filled with the allowed range).</summary>
        public string Help { get; set; } = "";
        public Side Side { get; set; } = Side.Enemy;
        /// <summary>One-line Lua example for the handout.</summary>
        public string Example { get; set; } = "";
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class LuaEffectAttribute : LuaEntryAttribute
    {
        public LuaEffectAttribute(string name) : base(name) { }
        /// <summary>Treat like a built-in control effect for item-hook caps: "stun", "knockback", "slow" or null.</summary>
        public string CapsAs { get; set; }
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class LuaSelectorAttribute : LuaEntryAttribute
    {
        public LuaSelectorAttribute(string name) : base(name) { }
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class LuaShapeAttribute : LuaEntryAttribute
    {
        public LuaShapeAttribute(string name) : base(name) { }
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class LuaTriggerAttribute : LuaEntryAttribute
    {
        public LuaTriggerAttribute(string name) : base(name) { }
    }

    /// <summary>
    /// A Lua option filled into a public field of the extension instance. Out-of-range values are clamped with a
    /// <c>lua_warn</c>; a missing required value is an error. Min/Max are in the Lua-facing unit (seconds, マス, %).
    /// </summary>
    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class ParamAttribute : Attribute
    {
        public ParamAttribute(string name, ParamKind kind) { Name = name; Kind = kind; }
        public string Name { get; }
        public ParamKind Kind { get; }
        public double Min { get; set; } = double.NegativeInfinity;
        public double Max { get; set; } = double.PositiveInfinity;
        /// <summary>When true the field keeps its initial value if the option is absent.</summary>
        public bool Optional { get; set; }
        /// <summary>Comma-separated allowed values for <see cref="ParamKind.Choice"/>.</summary>
        public string Choices { get; set; } = "";
        /// <summary>Japanese description of the option for the handout.</summary>
        public string Ja { get; set; } = "";
    }

    /// <summary>An effect callable from Lua as <c>me:&lt;name&gt;(targets, opts)</c>. Returns the number affected.</summary>
    public interface IEffect
    {
        int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets);
    }

    /// <summary>A target selector for <c>me:find(name, opts)</c>: append candidates in selector order.</summary>
    public interface ISelector
    {
        void Select(SelectContext ctx, List<EntityRef> output);
    }

    /// <summary>An area shape for <c>me:area(name, opts)</c>.</summary>
    public interface IShape
    {
        /// <summary>The geometry actually used (carried by events so Unity draws it).</summary>
        ShapeInfo Resolve(ShapeContext ctx);
        /// <summary>True if the entity's hit radius touches the resolved shape.</summary>
        bool Contains(ShapeContext ctx, ShapeInfo shape, EntityRef entity);
    }

    /// <summary>A declarative skill trigger (unit.yaml <c>trigger.kind</c>), evaluated in C# every tick.</summary>
    public interface ITrigger
    {
        bool IsSatisfied(TriggerContext ctx);
    }

    /// <summary>Context of an effect call. Effects act as <see cref="Caster"/>.</summary>
    public sealed class EffectContext
    {
        public WorldApi World { get; internal set; }
        public EntityRef Caster { get; internal set; }
        /// <summary>The hook being run ("cast", "on_attack", …).</summary>
        public string Hook { get; internal set; } = "";
        /// <summary>Effect name as called.</summary>
        public string Effect { get; internal set; } = "";
    }

    public sealed class SelectContext
    {
        public WorldApi World { get; internal set; }
        public EntityRef Caster { get; internal set; }
        public Side Side { get; internal set; }
        /// <summary>Search range in lu (opts.range, default = the caster's range).</summary>
        public int RangeLu { get; internal set; }
    }

    public sealed class ShapeContext
    {
        public WorldApi World { get; internal set; }
        public EntityRef Caster { get; internal set; }
        public Side Side { get; internal set; }
    }

    public sealed class TriggerContext
    {
        public WorldApi World { get; internal set; }
        public int Slot { get; internal set; }
        public TriggerSpec Trigger { get; internal set; }
    }
}
