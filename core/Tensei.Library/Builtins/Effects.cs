using System.Collections.Generic;
using Tensei.Core;

namespace Tensei.Library
{
    /// <summary>Thrown by effects/selectors/shapes for a student mistake; becomes a Lua runtime error with the line number.</summary>
    public sealed class LuaApiException : System.Exception
    {
        public LuaApiException(string messageJa) : base(messageJa) { }
    }
}

namespace Tensei.Library.Builtins
{
    // Built-in effects (20-lua-api §5). Every effect acts as the caster through WorldApi; wrong-side targets are
    // skipped (count 0, no error). Ranges are in Lua units (秒, マス, %) and are clamped with a lua_warn.

    [LuaEffect("damage", Ja = "ダメージ", Side = Side.Enemy, Help = "攻撃力の{power}%のダメージを与える", Example = "me:damage(t, { power = P.power })")]
    public sealed class Damage : IEffect
    {
        [Param("power", ParamKind.Power, Min = 1, Max = 1000, Ja = "攻撃力の何%か")] public int Power;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsEnemy && ctx.World.IsAlive(t)) { ctx.World.ApplyDamage(t, Power); n++; }
            return n;
        }
    }

    [LuaEffect("dot", Ja = "継続ダメージ", Side = Side.Enemy, Help = "{sec}秒のあいだ、毎秒 攻撃力の{power}%のダメージを与える", Example = "me:dot(t, { power = P.power, sec = P.sec })")]
    public sealed class Dot : IEffect
    {
        [Param("power", ParamKind.Power, Min = 1, Max = 300, Ja = "毎秒、攻撃力の何%か")] public int Power;
        [Param("sec", ParamKind.Seconds, Min = 0.5, Max = 10, Ja = "続く秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int perSecond = (int)((long)ctx.World.AtkOf(ctx.Caster) * Power / 100);
            if (perSecond < 1) perSecond = 1;
            int n = 0;
            foreach (var t in targets) if (t.IsEnemy && ctx.World.AddStatus(t, StatusKey.Dot, Ticks, perSecond)) n++;
            return n;
        }
    }

    internal static class Amounts
    {
        /// <summary>power → caster ATK × power / 100; pct → target max HP × pct / 100. Exactly one is required.</summary>
        public static int Of(EffectContext ctx, EntityRef target, int power, int pct, string effect)
        {
            if (power > 0) return (int)((long)ctx.World.AtkOf(ctx.Caster) * power / 100);
            if (pct > 0) return (int)((long)ctx.World.MaxHp(target) * pct / 100);
            throw new LuaApiException(effect + " には power か pct のどちらかが必要です");
        }
    }

    [LuaEffect("heal", Ja = "回復", Side = Side.Ally, Help = "攻撃力の{power}%、または最大体力の{pct}%だけ回復する", Example = "me:heal(me:first(\"lowest_hp_pct\", { side = \"ally\" }), { power = P.power })")]
    public sealed class Heal : IEffect
    {
        [Param("power", ParamKind.Power, Min = 1, Max = 1000, Optional = true, Ja = "攻撃力の何%か")] public int Power;
        [Param("pct", ParamKind.Percent, Min = 1, Max = 100, Optional = true, Ja = "最大体力の何%か")] public int Pct;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets)
            {
                if (!t.IsUnit || !ctx.World.IsAlive(t)) continue;
                ctx.World.Heal(t, Amounts.Of(ctx, t, Power, Pct, "heal"));
                n++;
            }
            if (Power <= 0 && Pct <= 0) Amounts.Of(ctx, ctx.Caster, 0, 0, "heal");
            return n;
        }
    }

    [LuaEffect("hot", Ja = "継続回復", Side = Side.Ally, Help = "{sec}秒のあいだ、毎秒 攻撃力の{power}%（または最大体力の{pct}%）回復する", Example = "me:hot(me, { pct = P.pct, sec = P.sec })")]
    public sealed class Hot : IEffect
    {
        [Param("power", ParamKind.Power, Min = 1, Max = 300, Optional = true, Ja = "毎秒、攻撃力の何%か")] public int Power;
        [Param("pct", ParamKind.Percent, Min = 1, Max = 20, Optional = true, Ja = "毎秒、最大体力の何%か")] public int Pct;
        [Param("sec", ParamKind.Seconds, Min = 0.5, Max = 10, Ja = "続く秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            if (Power <= 0 && Pct <= 0) Amounts.Of(ctx, ctx.Caster, 0, 0, "hot");
            int n = 0;
            foreach (var t in targets)
            {
                if (!t.IsUnit || !ctx.World.IsAlive(t)) continue;
                int per = System.Math.Max(1, Amounts.Of(ctx, t, Power, Pct, "hot"));
                if (ctx.World.AddStatus(t, StatusKey.Hot, Ticks, per)) n++;
            }
            return n;
        }
    }

    [LuaEffect("shield", Ja = "シールド", Side = Side.Ally, Help = "{sec}秒のあいだ、攻撃力の{power}%（または最大体力の{pct}%）までダメージを防ぐ", Example = "me:shield(me, { pct = P.pct, sec = P.sec })")]
    public sealed class Shield : IEffect
    {
        [Param("power", ParamKind.Power, Min = 1, Max = 1000, Optional = true, Ja = "攻撃力の何%か")] public int Power;
        [Param("pct", ParamKind.Percent, Min = 1, Max = 100, Optional = true, Ja = "最大体力の何%か")] public int Pct;
        [Param("sec", ParamKind.Seconds, Min = 0.5, Max = 15, Ja = "続く秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            if (Power <= 0 && Pct <= 0) Amounts.Of(ctx, ctx.Caster, 0, 0, "shield");
            int n = 0;
            foreach (var t in targets)
            {
                if (!t.IsUnit || !ctx.World.IsAlive(t)) continue;
                if (ctx.World.AddShield(t, Amounts.Of(ctx, t, Power, Pct, "shield"), Ticks) > 0) n++;
            }
            return n;
        }
    }

    [LuaEffect("slow", Ja = "スロー", Side = Side.Enemy, CapsAs = "slow", Help = "{sec}秒のあいだ、移動の速さを{pct}%下げる（ボスは30%まで）", Example = "me:slow(foes, { pct = P.slow_pct, sec = P.slow_sec })")]
    public sealed class Slow : IEffect
    {
        [Param("pct", ParamKind.Percent, Min = 1, Max = 80, Ja = "何%遅くするか")] public int Pct;
        [Param("sec", ParamKind.Seconds, Min = 0.5, Max = 10, Ja = "続く秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsEnemy && ctx.World.AddStatus(t, StatusKey.Slow, Ticks, Pct)) n++;
            return n;
        }
    }

    [LuaEffect("stun", Ja = "スタン", Side = Side.Enemy, CapsAs = "stun", Help = "{sec}秒のあいだ、動きも攻撃も止める（ボスは半分の時間50%スロー）", Example = "me:stun(t, { sec = P.sec })")]
    public sealed class Stun : IEffect
    {
        [Param("sec", ParamKind.Seconds, Min = 0.25, Max = 5, Ja = "止める秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsEnemy && ctx.World.AddStatus(t, StatusKey.Stun, Ticks)) n++;
            return n;
        }
    }

    [LuaEffect("knockback", Ja = "ノックバック", Side = Side.Enemy, CapsAs = "knockback", Help = "道を{cells}マス押し戻す（ボスには効かない）", Example = "me:knockback(t, { cells = P.cells })")]
    public sealed class Knockback : IEffect
    {
        [Param("cells", ParamKind.Cells, Min = 0.25, Max = 3, Ja = "押し戻すマス数")] public int Lu;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsEnemy && ctx.World.Knockback(t, Lu)) n++;
            return n;
        }
    }

    [LuaEffect("buff", Ja = "強化", Side = Side.Ally, Help = "{sec}秒のあいだ、{stat}（atk=攻撃 / speed=速さ / range=射程）を{pct}%上げる（合計+100%まで）", Example = "me:buff(allies, { stat = \"atk\", pct = P.pct, sec = P.sec })")]
    public sealed class Buff : IEffect
    {
        [Param("stat", ParamKind.Choice, Choices = "atk,speed,range", Ja = "上げるステータス")] public string Stat;
        [Param("pct", ParamKind.Percent, Min = 1, Max = 100, Ja = "何%上げるか")] public int Pct;
        [Param("sec", ParamKind.Seconds, Min = 0.5, Max = 15, Ja = "続く秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            var s = Stat == "atk" ? BuffStat.Atk : Stat == "speed" ? BuffStat.Speed : BuffStat.Range;
            int n = 0;
            foreach (var t in targets) if (t.IsUnit && ctx.World.AddStatus(t, StatusKey.Buff, Ticks, Pct, s)) n++;
            return n;
        }
    }

    [LuaEffect("weaken", Ja = "弱体", Side = Side.Enemy, Help = "{sec}秒のあいだ、敵の攻撃を{pct}%弱くする", Example = "me:weaken(t, { pct = P.pct, sec = P.sec })")]
    public sealed class Weaken : IEffect
    {
        [Param("pct", ParamKind.Percent, Min = 1, Max = 80, Ja = "何%弱くするか")] public int Pct;
        [Param("sec", ParamKind.Seconds, Min = 0.5, Max = 10, Ja = "続く秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsEnemy && ctx.World.AddStatus(t, StatusKey.Weaken, Ticks, Pct)) n++;
            return n;
        }
    }

    [LuaEffect("mark", Ja = "弱点", Side = Side.Enemy, Help = "{sec}秒のあいだ、敵が受けるダメージを{pct}%増やす", Example = "me:mark(t, { pct = P.pct, sec = P.sec })")]
    public sealed class Mark : IEffect
    {
        [Param("pct", ParamKind.Percent, Min = 1, Max = 100, Ja = "何%増やすか")] public int Pct;
        [Param("sec", ParamKind.Seconds, Min = 0.5, Max = 10, Ja = "続く秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsEnemy && ctx.World.AddStatus(t, StatusKey.Mark, Ticks, Pct)) n++;
            return n;
        }
    }

    [LuaEffect("taunt", Ja = "挑発", Side = Side.Enemy, Help = "{sec}秒のあいだ、敵が自分をねらう（ボスには効かない）。※仕様書3.6「敵は射程内で最も近いユニットを狙う」からの変更（2026-11-23 ユーザー承認済み）。ルールの設定で切ると、挑発の状態はつくが狙いは変わらない", Example = "me:taunt(me:area(\"self_circle\", { radius = P.radius }), { sec = P.sec })")]
    public sealed class Taunt : IEffect
    {
        [Param("sec", ParamKind.Seconds, Min = 0.5, Max = 10, Ja = "続く秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsEnemy && ctx.World.AddStatus(t, StatusKey.Taunt, Ticks)) n++;
            return n;
        }
    }

    [LuaEffect("cleanse", Ja = "浄化", Side = Side.Ally, Help = "味方のスタンを解く", Example = "me:cleanse(me:find(\"all\", { side = \"ally\", count = 25 }))")]
    public sealed class Cleanse : IEffect
    {
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsUnit && ctx.World.Cleanse(t)) n++;
            return n;
        }
    }

    [LuaEffect("hasten_revive", Ja = "復活を早める", Side = Side.Ally, Help = "倒れている味方の復活を{sec}秒早める", Example = "me:hasten_revive(me:find(\"down\", { side = \"ally\", range = 3 }), { sec = P.sec })")]
    public sealed class HastenRevive : IEffect
    {
        [Param("sec", ParamKind.Seconds, Min = 1, Max = 12, Ja = "早める秒数")] public int Ticks;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsUnit && ctx.World.HastenRevive(t, Ticks)) n++;
            return n;
        }
    }

    [LuaEffect("cooldown_cut", Ja = "クールダウン短縮", Side = Side.Ally, Help = "味方の残りクールダウンを{pct}%短くする", Example = "me:cooldown_cut(me:find(\"nearest\", { side = \"ally\" }), { pct = P.pct })")]
    public sealed class CooldownCut : IEffect
    {
        [Param("pct", ParamKind.Percent, Min = 1, Max = 50, Ja = "残りの何%短くするか")] public int Pct;
        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets) if (t.IsUnit && ctx.World.CutCooldown(t, Pct)) n++;
            return n;
        }
    }
}
