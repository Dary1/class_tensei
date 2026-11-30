using System.Collections.Generic;
using Tensei.Core;

// Worked example of a student library extension (20-lua-api §9). A real extension lives in
// core/Tensei.Library/Extensions/<student_id>/ with its tests in core/tests~/Tensei.Library.Tests/Extensions/<student_id>/,
// touches nothing else, and may only use EffectContext.World (WorldApi).
namespace Tensei.Library.Extensions.Sample
{
    [LuaEffect("freeze", Ja = "凍結", Side = Side.Enemy, CapsAs = "stun",
               Help = "{sec}秒のあいだ動きも攻撃も止め、受けるダメージを10%増やす（ボスは半分の時間50%スロー）",
               Example = "me:freeze(me:first(\"most_advanced\"), { sec = P.sec })")]
    public sealed class Freeze : IEffect
    {
        [Param("sec", ParamKind.Seconds, Min = 0.25, Max = 3, Ja = "止める秒数")] public int SecTicks;   // filled by the library

        public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets)
        {
            int n = 0;
            foreach (var t in targets)
            {
                if (!t.IsEnemy || !ctx.World.IsAlive(t)) continue;
                ctx.World.AddStatus(t, StatusKey.Stun, SecTicks);
                ctx.World.AddStatus(t, StatusKey.Mark, SecTicks, 10);
                n++;
            }
            return n;
        }
    }
}
