using System.Collections.Generic;
using Tensei.Core;

// Library extension by the fixture student moka (library-change-e2e, REQ-0015; spec 4.5).
// A spark that hits the targets and then jumps once from each target to the nearest OTHER enemy within reach.
namespace Tensei.Library.Extensions.Moka
{
    [LuaEffect("spark_chain", Ja = "連鎖スパーク", Side = Side.Enemy,
               Help = "攻撃力の{power}%のダメージを与え、それぞれ{reach}マス以内のいちばん近い別の敵にも半分のダメージが飛び移る",
               Example = "me:spark_chain(me:first(\"most_advanced\"), { power = P.power, reach = P.reach })")]
    public sealed class SparkChain : IEffect
    {
        [Param("power", ParamKind.Power, Min = 1, Max = 400, Ja = "攻撃力の何%か")] public int Power;
        [Param("reach", ParamKind.Cells, Min = 0.5, Max = 3, Ja = "飛び移るきょり（マス）")] public int ReachLu;

        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            var enemies = new List<EntityRef>();
            ctx.World.Enemies(enemies);
            long reach2 = (long)ReachLu * ReachLu;
            int half = Power / 2 < 1 ? 1 : Power / 2;
            int n = 0;
            foreach (var t in targets)
            {
                if (!t.IsEnemy || !ctx.World.IsAlive(t)) continue;
                ctx.World.ApplyDamage(t, Power);
                n++;
                EntityRef next = EntityRef.None;
                long best = long.MaxValue;
                foreach (var e in enemies)   // world order; strict < keeps the first of equals (deterministic)
                {
                    if (e.Equals(t) || !ctx.World.IsAlive(e)) continue;
                    long d = ctx.World.Distance2(t, e);
                    if (d <= reach2 && d < best) { best = d; next = e; }
                }
                if (best != long.MaxValue) ctx.World.ApplyDamage(next, half);
            }
            return n;
        }
    }
}
