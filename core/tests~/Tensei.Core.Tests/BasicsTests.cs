using System.Collections.Generic;
using Xunit;

namespace Tensei.Core.Tests
{
    /// <summary>10-game-rules §1, §3: units, conversions, integer math, trig table, JSON.</summary>
    public class BasicsTests
    {
        [Theory]
        [InlineData(0.0, 0)]
        [InlineData(120.0, 1000)]
        [InlineData(2159.0, 17992)]      // 2159 × 25/3 = 17991.67
        [InlineData(0.06, 1)]            // 0.5 → away from zero
        [InlineData(-0.06, -1)]
        [InlineData(627.6, 5230)]
        public void PxToLuRoundsHalfAwayFromZero(double px, int lu) => Assert.Equal(lu, Units.PxToLu(px));

        [Theory]
        [InlineData("0", 0)]
        [InlineData("0.01", 1)]   // positive durations are at least one tick
        [InlineData("0.025", 1)]  // 0.5 → 1
        [InlineData("0.075", 2)]  // 1.5 → 2
        [InlineData("1.5", 30)]
        [InlineData("12", 240)]
        public void SecondsToTicks(string sec, int ticks) => Assert.Equal(ticks, Units.SecondsToTicks(decimal.Parse(sec, System.Globalization.CultureInfo.InvariantCulture)));

        [Theory]
        [InlineData("2.25", 2250)]
        [InlineData("0.0005", 1)]
        [InlineData("2.5", 2500)]
        public void CellsToLu(string cells, int lu) => Assert.Equal(lu, Units.CellsToLu(decimal.Parse(cells, System.Globalization.CultureInfo.InvariantCulture)));

        [Fact]
        public void IsqrtIsExactFloor()
        {
            for (long v = 0; v < 200000; v++)
            {
                long r = IntMath.Isqrt(v);
                Assert.True(r * r <= v && (r + 1) * (r + 1) > v, "v=" + v);
            }
            foreach (long v in new[] { long.MaxValue / 4, 999999999999L, 1L << 52, (1L << 31) * (1L << 31) - 1 })
            {
                long r = IntMath.Isqrt(v);
                Assert.True(r * r <= v && (r + 1) * (r + 1) > v, "v=" + v);
            }
        }

        [Fact]
        public void TrigTableMatchesDefinitionAndSymmetry()
        {
            Assert.Equal(0, Trig.Sin65536(0));
            Assert.Equal(65536, Trig.Sin65536(90));
            Assert.Equal(-65536, Trig.Cos65536(180));
            Assert.Equal(46341, Trig.Sin65536(45));
            Assert.Equal(32768, Trig.Sin65536(30));
            for (int d = 0; d < 360; d++)
            {
                Assert.Equal(-Trig.Sin65536(d), Trig.Sin65536((360 - d) % 360));
                Assert.Equal(Trig.Sin65536(d), Trig.Sin65536(180 - d));
            }
            Assert.Equal(Trig.Sin65536(10), Trig.Sin65536(370));
            Assert.Equal(Trig.Sin65536(350), Trig.Sin65536(-10));
            // facing 0 points to the board top (−y), 90 to the right (+x)
            Trig.Direction(0, out int dx, out int dy); Assert.Equal((0, -65536), (dx, dy));
            Trig.Direction(90, out dx, out dy); Assert.Equal((65536, 0), (dx, dy));
        }

        [Fact]
        public void BundleJsonIsCanonicalAndRoundTrips()
        {
            var b = Kit.Bundle(Kit.Straight(), new[] { (Kit.Unit("mina"), Kit.At("mina", 5.5m, 7.5m, 90)) }, Kit.Group("grunt", 3));
            b.Units[0].Skill.Params["slow_pct"] = 40;
            b.Units[0].Skill.Params["radius"] = 2.5m;
            var json = BundleJson.Write(b);
            Assert.DoesNotContain("\r", json);
            var b2 = BundleJson.Parse(json);
            Assert.Equal(json, BundleJson.Write(b2));
            Assert.Equal(BundleJson.Sha256(b), BundleJson.Sha256(b2));
            Assert.True(json.IndexOf("\"radius\"", System.StringComparison.Ordinal) < json.IndexOf("\"slow_pct\"", System.StringComparison.Ordinal));
            Assert.Equal(2.5m, b2.Units[0].Skill.Params["radius"]);
            Assert.Equal(10, b2.Rules.Enemies.Count);
            Assert.Equal(4000, b2.Rules.Enemies["boss_gate"].Hp);
        }

        [Fact]
        public void BundleJsonReplacesDefaultsInsteadOfMerging()
        {
            var json = "{\"rules\":{\"enemies\":{\"grunt\":{\"hp\":5,\"speed\":1,\"range\":1,\"atk\":1}}},\"units\":[]}";
            var b = BundleJson.Parse(json);
            Assert.Single(b.Rules.Enemies);
            Assert.Equal(5, b.Rules.Enemies["grunt"].Hp);
            Assert.Equal(20, b.Rules.StatBudget); // absent members keep defaults
        }

        [Fact]
        public void EntityRefJson()
        {
            Assert.Equal("u3", EntityRef.Unit(3).ToString());
            Assert.Equal(EntityRef.Enemy(17), EntityRefJsonConverter.Parse("e17"));
            Assert.Equal(EntityRef.Temple, EntityRefJsonConverter.Parse("temple"));
            var ev = new SimEvent { Tick = 5, Kind = SimEventKind.Damage, Source = EntityRef.Unit(1), Target = EntityRef.Enemy(2), Amount = 7 };
            var s = CanonicalJson.Serialize(ev, false);
            Assert.Equal("{\"tick\":5,\"kind\":\"damage\",\"src\":\"u1\",\"dst\":\"e2\",\"amount\":7}", s);
        }

        [Fact]
        public void HostileNumbersSaturateInsteadOfThrowing()
        {
            Assert.Equal(int.MaxValue, Units.SecondsToTicks(79228162514264337593543950335m));
            Assert.Equal(int.MaxValue, Units.CellsToLu(79228162514264337593543950335m));
            Assert.Equal(int.MinValue, Units.CellsToLu(-79228162514264337593543950335m));
            var st = Kit.Straight();
            st.TimeLimitS = 79228162514264337593543950335m;
            var b = Kit.Bundle(st, new (UnitSpec, Placement)[0], new SpawnGroup { Enemy = "grunt", Count = int.MaxValue, AtS = 79228162514264337593543950335m, IntervalS = 79228162514264337593543950335m, Lane = "A" });
            var r = Simulation.RunToEnd(b);
            Assert.Equal(Units.MaxWaveTicks - 1, r.EndTick);
        }

        [Fact]
        public void TruncateCharsKeepsSurrogatePairs()
        {
            Assert.Equal("氷の輪", SimWorld.TruncateChars("氷の輪！", 3));
            Assert.Equal("a😀", SimWorld.TruncateChars("a😀b", 2));
            Assert.Equal("ab", SimWorld.TruncateChars("ab", 40));
        }
    }
}
