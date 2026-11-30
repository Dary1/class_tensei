using System.Linq;
using Tensei.Core;
using Xunit;

// moka's own tests for the spark_chain extension (gate 4 runs them by the filter Extensions.Moka).
namespace Tensei.Library.Tests.Extensions.Moka
{
    public class SparkChainTests
    {
        const string Skill = "function cast(me) me:log(me:spark_chain(me:first('nearest', { range = 5 }), { power = 100, reach = 2 })) end";

        [Fact]
        public void SparkHitsTheTargetAndJumpsToTheNearestOtherEnemyForHalf()
        {
            var (s, w) = LK.Solo(Skill);
            var a = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);      // nearest: the target
            var b = w.SpawnEnemy("grunt", 1, 8000, 6500, null, null);      // 1.5 cells from a: gets the jump
            var c = w.SpawnEnemy("grunt", 1, 8800, 6500, null, null);      // farther from a than b: untouched
            w.ForceCast(0);
            var ev = LK.Drain(s);
            Assert.Equal("1", ev.Single(e => e.Kind == SimEventKind.LuaLog).Text);
            int da = a.MaxHp - a.Hp, db = b.MaxHp - b.Hp;
            Assert.True(da > 0);
            Assert.True(db > 0 && db < da);
            Assert.Equal(c.MaxHp, c.Hp);
        }

        [Fact]
        public void NoJumpWhenNobodyIsInReach()
        {
            var (s, w) = LK.Solo(Skill);
            var a = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
            var far = w.SpawnEnemy("grunt", 1, 6500, 10500, null, null);   // 4 cells away (reach 2)
            w.ForceCast(0);
            LK.Drain(s);
            Assert.True(a.Hp < a.MaxHp);
            Assert.Equal(far.MaxHp, far.Hp);
        }

        [Fact]
        public void SameBundleSameResult()
        {
            int Run()
            {
                var (s, w) = LK.Solo(Skill);
                var a = w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
                var b = w.SpawnEnemy("grunt", 1, 7500, 6500, null, null);
                var c = w.SpawnEnemy("grunt", 1, 6500, 7500, null, null);  // b and c tie at 1 cell: the first in world order wins
                w.ForceCast(0);
                LK.Drain(s);
                return a.Hp * 1000000 + b.Hp * 1000 + c.Hp;
            }
            Assert.Equal(Run(), Run());
        }
    }
}
