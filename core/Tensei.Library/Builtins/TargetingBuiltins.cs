using System.Collections.Generic;
using Tensei.Core;

namespace Tensei.Library.Builtins
{
    // ---------------------------------------------------------------- selectors (10-game-rules §7, 20-lua-api §3)

    /// <summary>Shared implementation: built-in selectors delegate to the core's total orders.</summary>
    public abstract class CoreSelector : ISelector
    {
        protected abstract string Name { get; }
        protected virtual bool EnemySide => true;
        protected virtual bool AllySide => false;

        public void Select(SelectContext ctx, List<EntityRef> output)
        {
            var w = ctx.World.Sim;
            if (ctx.Side == Side.Ally)
            {
                if (!AllySide) return;
                var units = new List<UnitState>();
                w.SelectUnits(Name, ctx.Caster.Id, ctx.RangeLu, units);
                foreach (var u in units) output.Add(EntityRef.Unit(u.Slot));
            }
            else
            {
                if (!EnemySide) return;
                ctx.World.Position(ctx.Caster, out int x, out int y);
                var es = new List<EnemyState>();
                w.SelectEnemies(Name, x, y, ctx.RangeLu, es);
                foreach (var e in es) output.Add(EntityRef.Enemy(e.SpawnId));
            }
        }
    }

    [LuaSelector("most_advanced", Ja = "いちばん進んだ敵", Side = Side.Enemy, Help = "神殿にいちばん近づいている敵から順に選ぶ", Example = "me:first(\"most_advanced\")")]
    public sealed class MostAdvanced : CoreSelector { protected override string Name => SelectorNames.MostAdvanced; }

    [LuaSelector("least_advanced", Ja = "いちばん後ろの敵", Side = Side.Enemy, Help = "神殿からいちばん遠い敵から順に選ぶ", Example = "me:first(\"least_advanced\")")]
    public sealed class LeastAdvanced : CoreSelector { protected override string Name => SelectorNames.LeastAdvanced; }

    [LuaSelector("nearest", Ja = "いちばん近い", Side = Side.Either, Help = "自分にいちばん近いものから順に選ぶ（味方のときは自分を除く）", Example = "me:first(\"nearest\")")]
    public sealed class Nearest : CoreSelector { protected override string Name => SelectorNames.Nearest; protected override bool AllySide => true; }

    [LuaSelector("farthest", Ja = "いちばん遠い", Side = Side.Either, Help = "射程の中で自分からいちばん遠いものから順に選ぶ", Example = "me:first(\"farthest\")")]
    public sealed class Farthest : CoreSelector { protected override string Name => SelectorNames.Farthest; protected override bool AllySide => true; }

    [LuaSelector("strongest", Ja = "最大体力がいちばん多い敵", Side = Side.Enemy, Help = "最大体力の多い敵から順に選ぶ", Example = "me:first(\"strongest\")")]
    public sealed class Strongest : CoreSelector { protected override string Name => SelectorNames.Strongest; }

    [LuaSelector("weakest", Ja = "体力がいちばん少ない敵", Side = Side.Enemy, Help = "いまの体力が少ない敵から順に選ぶ", Example = "me:first(\"weakest\")")]
    public sealed class Weakest : CoreSelector { protected override string Name => SelectorNames.Weakest; }

    [LuaSelector("boss", Ja = "ボス", Side = Side.Enemy, Help = "ボスだけを、進んでいる順に選ぶ", Example = "me:first(\"boss\", { range = 4 })")]
    public sealed class Boss : CoreSelector { protected override string Name => SelectorNames.Boss; }

    [LuaSelector("ranged", Ja = "遠距離の敵", Side = Side.Enemy, Help = "射程2マス以上の敵だけを、進んでいる順に選ぶ", Example = "me:find(\"ranged\", { count = 3 })")]
    public sealed class Ranged : CoreSelector { protected override string Name => SelectorNames.Ranged; }

    [LuaSelector("lowest_hp_pct", Ja = "体力の割合がいちばん低い味方", Side = Side.Ally, Help = "体力の残りの割合が低い味方（自分も含む）から順に選ぶ", Example = "me:first(\"lowest_hp_pct\", { side = \"ally\" })")]
    public sealed class LowestHpPct : CoreSelector { protected override string Name => SelectorNames.LowestHpPct; protected override bool EnemySide => false; protected override bool AllySide => true; }

    [LuaSelector("self", Ja = "自分", Side = Side.Ally, Help = "自分だけを選ぶ", Example = "me:first(\"self\", { side = \"ally\" })")]
    public sealed class Self : CoreSelector { protected override string Name => SelectorNames.Self; protected override bool EnemySide => false; protected override bool AllySide => true; }

    [LuaSelector("all", Ja = "全部", Side = Side.Either, Help = "射程の中の全部（敵は進んでいる順、味方は番号順）", Example = "me:find(\"all\", { count = 25 })")]
    public sealed class All : CoreSelector { protected override string Name => SelectorNames.All; protected override bool AllySide => true; }

    [LuaSelector("down", Ja = "倒れている味方", Side = Side.Ally, Help = "射程の中で倒れている味方（復活を早めるとき用）", Example = "me:find(\"down\", { side = \"ally\", range = 3 })")]
    public sealed class Down : CoreSelector { protected override string Name => SelectorNames.Down; protected override bool EnemySide => false; protected override bool AllySide => true; }

    // ---------------------------------------------------------------- shapes (10-game-rules §9)

    internal static class ShapeFill
    {
        /// <summary>Entities of the side in the shape: enemies most_advanced order, allies slot order.</summary>
        public static void Collect(ShapeContext ctx, IShape shape, ShapeInfo info, List<EntityRef> output)
        {
            var w = ctx.World.Sim;
            if (ctx.Side == Side.Ally)
            {
                foreach (var u in w.Units) { var r = EntityRef.Unit(u.Slot); if (u.Alive && shape.Contains(ctx, info, r)) output.Add(r); }
            }
            else
            {
                var es = new List<EnemyState>();
                w.SelectEnemies(SelectorNames.MostAdvanced, 0, 0, -1, es);
                foreach (var e in es) { var r = EntityRef.Enemy(e.SpawnId); if (shape.Contains(ctx, info, r)) output.Add(r); }
            }
        }
    }

    [LuaShape("circle", Ja = "円", Side = Side.Either, Help = "{at}を中心に半径{radius}マスの円", Example = "me:area(\"circle\", { at = t, radius = P.radius })")]
    public sealed class Circle : IShape
    {
        [Param("at", ParamKind.Point, Ja = "中心（標的か {x=, y=}）")] public LuPoint At;
        [Param("radius", ParamKind.Cells, Min = 0.5, Max = 5, Ja = "半径（マス）")] public int Radius;
        public ShapeInfo Resolve(ShapeContext ctx) => new ShapeInfo { Kind = "circle", X = At.X, Y = At.Y, R = Radius };
        public bool Contains(ShapeContext ctx, ShapeInfo s, EntityRef e) => ctx.World.InCircle(s.X, s.Y, s.R ?? 0, e);
    }

    [LuaShape("self_circle", Ja = "自分中心の円", Side = Side.Either, Help = "自分を中心に半径{radius}マスの円", Example = "me:area(\"self_circle\", { radius = P.radius })")]
    public sealed class SelfCircle : IShape
    {
        [Param("radius", ParamKind.Cells, Min = 0.5, Max = 5, Ja = "半径（マス）")] public int Radius;
        public ShapeInfo Resolve(ShapeContext ctx)
        {
            ctx.World.Position(ctx.Caster, out int x, out int y);
            return new ShapeInfo { Kind = "circle", X = x, Y = y, R = Radius };
        }
        public bool Contains(ShapeContext ctx, ShapeInfo s, EntityRef e) => ctx.World.InCircle(s.X, s.Y, s.R ?? 0, e);
    }

    [LuaShape("line", Ja = "直線", Side = Side.Either, Help = "自分から{dir}の向きへ長さ{length}マス・幅{width}マスの長方形", Example = "me:area(\"line\", { length = P.length })")]
    public sealed class Line : IShape
    {
        [Param("dir", ParamKind.Direction, Optional = true, Ja = "向き（\"facing\"=駒の向き / 標的 / 角度）")] public int Dir = -1;
        [Param("length", ParamKind.Cells, Min = 1, Max = 12, Ja = "長さ（マス）")] public int Length;
        [Param("width", ParamKind.Cells, Min = 0.5, Max = 3, Optional = true, Ja = "幅（マス、ふつう1）")] public int Width = 1000;
        public ShapeInfo Resolve(ShapeContext ctx)
        {
            ctx.World.Position(ctx.Caster, out int x, out int y);
            int dir = Dir < 0 ? ctx.World.Facing(ctx.Caster) : Dir;
            return new ShapeInfo { Kind = "line", X = x, Y = y, Dir = dir, Len = Length, W = Width };
        }
        public bool Contains(ShapeContext ctx, ShapeInfo s, EntityRef e) => ctx.World.InLine(s.X, s.Y, s.Dir ?? 0, s.Len ?? 0, s.W ?? 0, e);
    }

    [LuaShape("cone", Ja = "扇形", Side = Side.Either, Help = "自分から{dir}の向きへ半径{radius}マス・角度{angle}度の扇", Example = "me:area(\"cone\", { radius = P.radius, angle = P.angle })")]
    public sealed class Cone : IShape
    {
        [Param("dir", ParamKind.Direction, Optional = true, Ja = "向き（\"facing\"=駒の向き / 標的 / 角度）")] public int Dir = -1;
        [Param("radius", ParamKind.Cells, Min = 1, Max = 6, Ja = "半径（マス）")] public int Radius;
        [Param("angle", ParamKind.Degrees, Min = 10, Max = 180, Ja = "開き（度）")] public int Angle;
        public ShapeInfo Resolve(ShapeContext ctx)
        {
            ctx.World.Position(ctx.Caster, out int x, out int y);
            int dir = Dir < 0 ? ctx.World.Facing(ctx.Caster) : Dir;
            return new ShapeInfo { Kind = "cone", X = x, Y = y, Dir = dir, R = Radius, Angle = Angle };
        }
        public bool Contains(ShapeContext ctx, ShapeInfo s, EntityRef e) => ctx.World.InCone(s.X, s.Y, s.Dir ?? 0, s.R ?? 0, s.Angle ?? 0, e);
    }

    [LuaShape("all", Ja = "盤全体", Side = Side.Either, Help = "盤の上の全部", Example = "me:area(\"all\", { side = \"ally\" })")]
    public sealed class Everywhere : IShape
    {
        public ShapeInfo Resolve(ShapeContext ctx) => new ShapeInfo { Kind = "all" };
        public bool Contains(ShapeContext ctx, ShapeInfo s, EntityRef e) => ctx.World.IsAlive(e);
    }

    // ---------------------------------------------------------------- triggers (10-game-rules §6; evaluated by the core)

    /// <summary>Built-in triggers are evaluated by the core every tick; these classes document them for the catalogue.</summary>
    public abstract class CoreTrigger : ITrigger
    {
        public bool IsSatisfied(TriggerContext ctx) => false;
    }

    [LuaTrigger("enemy_in_range", Ja = "敵が射程に入ったら", Side = Side.Enemy, Help = "{range}マス以内に敵が1体でもいるとき（ふつう）", Example = "trigger: { kind: enemy_in_range }")]
    public sealed class EnemyInRange : CoreTrigger { [Param("range", ParamKind.Cells, Min = 0.25, Max = 12, Optional = true, Ja = "範囲（マス、ふつうは自分の射程）")] public int Range; }

    [LuaTrigger("enemies_at_least", Ja = "敵が集まったら", Side = Side.Enemy, Help = "{range}マス以内に敵が{count}体以上いるとき", Example = "trigger: { kind: enemies_at_least, count: 3, range: 2 }")]
    public sealed class EnemiesAtLeast : CoreTrigger
    {
        [Param("count", ParamKind.Count, Min = 2, Max = 10, Ja = "何体以上か")] public int Count;
        [Param("range", ParamKind.Cells, Min = 0.25, Max = 12, Optional = true, Ja = "範囲（マス）")] public int Range;
    }

    [LuaTrigger("boss_in_range", Ja = "ボスが来たら", Side = Side.Enemy, Help = "{range}マス以内にボスがいるとき", Example = "trigger: { kind: boss_in_range, range: 3 }")]
    public sealed class BossInRange : CoreTrigger { [Param("range", ParamKind.Cells, Min = 0.25, Max = 12, Optional = true, Ja = "範囲（マス）")] public int Range; }

    [LuaTrigger("ally_hurt", Ja = "味方がけがをしたら", Side = Side.Ally, Help = "{range}マス以内に体力が{pct}%より少ない味方（自分も）がいるとき", Example = "trigger: { kind: ally_hurt, pct: 60, range: 3 }")]
    public sealed class AllyHurt : CoreTrigger
    {
        [Param("pct", ParamKind.Percent, Min = 10, Max = 99, Ja = "体力の割合（%）")] public int Pct;
        [Param("range", ParamKind.Cells, Min = 0.25, Max = 12, Optional = true, Ja = "範囲（マス）")] public int Range;
    }

    [LuaTrigger("always", Ja = "いつでも", Side = Side.Either, Help = "クールダウンが終わったらすぐ（強化や継続回復向き）", Example = "trigger: { kind: always }")]
    public sealed class Always : CoreTrigger { }
}
