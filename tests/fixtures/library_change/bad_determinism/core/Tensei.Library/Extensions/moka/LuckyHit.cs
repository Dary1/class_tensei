using System;
using System.Collections.Generic;
using Tensei.Core;

// NEGATIVE fixture (library-change-e2e): breaks every determinism rule of 10-game-rules §17.
// Gate 1 must reject it with TENSEI001 (float), TENSEI002 (Random, DateTime) and TENSEI003 (static mutable state).
namespace Tensei.Library.Extensions.Moka
{
    [LuaEffect("lucky_hit", Ja = "ラッキーヒット", Side = Side.Enemy, Help = "ときどき攻撃力の{power}%のダメージ")]
    public sealed class LuckyHit : IEffect
    {
        static int calls;
        [Param("power", ParamKind.Power, Min = 1, Max = 300, Ja = "攻撃力の何%か")] public int Power;

        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            calls++;
            var rng = new Random(DateTime.Now.Millisecond);
            double scale = rng.NextDouble() * 1.5;
            int n = 0;
            foreach (var t in targets) { ctx.World.ApplyDamage(t, (int)(Power * scale) + calls % 2); n++; }
            return n;
        }
    }
}
