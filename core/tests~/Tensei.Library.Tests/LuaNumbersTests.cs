using System;
using System.IO;
using System.Linq;
using Tensei.Content;
using Tensei.Library.Lua;
using Xunit;

namespace Tensei.Library.Tests
{
    /// <summary>Unit tests of the conversion helper (REQ-0030) and of the test API's numbers.</summary>
    public class LuaNumbersTests
    {
        [Theory]
        [InlineData(0.0, "0")]
        [InlineData(2.5, "2.5")]
        [InlineData(-1.0, "-1")]
        [InlineData(1.0 / 3, "0.33")]
        [InlineData(2.0 / 3, "0.67")]
        [InlineData(-0.004, "0")]
        [InlineData(-0.005, "-0.01")]
        [InlineData(9999999999999.99, "9999999999999.99")]
        [InlineData(1e13, "1E+13")]
        [InlineData(1e15, "1E+15")]
        [InlineData(1e17, "1E+17")]
        [InlineData(-1.234e20, "-1.23E+20")]
        [InlineData(9.996e20, "1E+21")]
        [InlineData(1e300, "1E+300")]
        [InlineData(double.MaxValue, "1.8E+308")]
        [InlineData(double.PositiveInfinity, "Infinity")]
        [InlineData(double.NegativeInfinity, "-Infinity")]
        [InlineData(double.NaN, "NaN")]
        public void TextIsFixedForEveryDouble(double d, string text) => Assert.Equal(text, LuaNumbers.Text(d));

        [Theory]
        [InlineData(2.5, 3)]
        [InlineData(-2.5, -3)]
        [InlineData(2147483646.6, 2147483647)]
        [InlineData(1e300, int.MaxValue)]
        [InlineData(-1e300, int.MinValue)]
        [InlineData(double.PositiveInfinity, int.MaxValue)]
        [InlineData(double.NegativeInfinity, int.MinValue)]
        [InlineData(double.NaN, 0)]
        public void RoundSatNeverCastsOutOfRange(double d, int expected) => Assert.Equal(expected, LuaNumbers.RoundSat(d));

        [Theory]
        [InlineData(2.9, 2)]
        [InlineData(-2.9, -2)]
        [InlineData(3e9, int.MaxValue)]
        [InlineData(-3e9, int.MinValue)]
        [InlineData(double.NaN, 0)]
        public void TruncSatNeverCastsOutOfRange(double d, int expected) => Assert.Equal(expected, LuaNumbers.TruncSat(d));

        [Theory]
        [InlineData("1e999", true)]
        [InlineData("-1e999", true)]
        [InlineData(" 2e308 ", true)]
        [InlineData("0.5e309", true)]
        [InlineData("1.7976931348623157e308", false)]   // double.MaxValue
        [InlineData("1.7976931348623158e308", false)]   // still rounds to MaxValue
        [InlineData("1.797693134862315808e308", true)]  // above MaxValue + half an ulp: infinity
        [InlineData("179769313486231580793728971405304e276", true)]
        [InlineData("1e308", false)]
        [InlineData("1e-999", false)]
        [InlineData("0e999", false)]
        [InlineData("123", false)]
        [InlineData("abc", false)]
        [InlineData("0x1p9999", false)]
        public void DecimalOverflowIsDecidedOnTheDigits(string s, bool overflows) => Assert.Equal(overflows, LuaNumbers.DecimalOverflows(s));

        [Theory]
        [InlineData("3", true)]
        [InlineData(" -2.5e3 ", true)]
        [InlineData(".5", true)]
        [InlineData("5.", true)]
        [InlineData("e5", false)]
        [InlineData("1e", false)]
        [InlineData("0x10", false)]
        [InlineData("", false)]
        public void LooksNumeric(string s, bool yes) => Assert.Equal(yes, LuaNumbers.LooksNumeric(s));

        [Fact]
        public void MessagesAreVerbatim()
        {
            Assert.Equal("me:slow の sec が無限大（inf）です。0 で割ると無限大になります。割る数が 0 になっていないか確かめてください",
                LuaNumbers.NonFiniteMessage("me:slow の sec", double.PositiveInfinity));
            Assert.Equal("me:slow の sec がマイナスの無限大（-inf）です。0 で割ると無限大になります。割る数が 0 になっていないか確かめてください",
                LuaNumbers.NonFiniteMessage("me:slow の sec", double.NegativeInfinity));
            Assert.Equal("me:after の秒数が nan（数ではない値）です。0 を 0 で割ると nan になります。割る数が 0 になっていないか確かめてください",
                LuaNumbers.NonFiniteMessage("me:after の秒数", double.NaN));
            Assert.Equal("0", LuaNumbers.Text(-0.0));
            Assert.True(LuaNumbers.IsFinite(1e308) && !LuaNumbers.IsFinite(double.NaN));
            Assert.True(LuaNumbers.FitsInt(2147483647.4) && !LuaNumbers.FitsInt(2147483647.5) && !LuaNumbers.FitsInt(double.NaN));
        }

        // ------------------------------------------------------------------ test API (tests/*.lua)

        [Fact]
        public void TestApiNumbersFollowTheSameRule()
        {
            var content = StudentRunnerTests.NewContent();
            var dir = StudentRunnerTests.NewStudent(content, @"function test_run_inf()
  local W = test.world{ map = ""test_open"" }
  W:run(1 / 0)
end

function test_near_nan()
  expect.near(0 / 0, 5)
end

function test_enemy_hp_inf()
  local W = test.world{ map = ""test_open"" }
  W:enemy{ type = ""dummy"", x = 6.5, y = 5.5, hp = 1 / 0 }
end

function test_me_x_nan()
  local W = test.world{ map = ""test_open"" }
  W:me{ x = 0 / 0, y = 5.5 }
end

function test_cast_ok()
  local W = test.world{ map = ""test_open"" }
  local me = W:me{ x = 5.5, y = 5.5, facing = 1e300 }
  W:enemy{ type = ""dummy"", x = 6.5, y = 5.5, level = 1e300, hp = 1e300 }
  W:cast(me)
  W:run(0.5)
  expect.no_error(W)
end
");
            var r = StudentTests.Run(dir, content);
            string Msg(string name) => r.Tests.Single(t => t.Name == name).Message;
            Assert.EndsWith("W:run の秒数が無限大（inf）です。0 で割ると無限大になります。割る数が 0 になっていないか確かめてください", Msg("test_run_inf"));
            Assert.EndsWith("expect.near の1つめが nan（数ではない値）です。0 を 0 で割ると nan になります。割る数が 0 になっていないか確かめてください", Msg("test_near_nan"));
            Assert.EndsWith("W:enemy の hp が無限大（inf）です。0 で割ると無限大になります。割る数が 0 になっていないか確かめてください", Msg("test_enemy_hp_inf"));
            Assert.EndsWith("W:me の x が nan（数ではない値）です。0 を 0 で割ると nan になります。割る数が 0 になっていないか確かめてください", Msg("test_me_x_nan"));
            Assert.True(r.Tests.Single(t => t.Name == "test_cast_ok").Passed, Msg("test_cast_ok"));
            Assert.DoesNotContain(r.Tests, t => (t.Message ?? "").Contains("ライブラリの内部エラー"));
            try { Directory.Delete(Path.GetDirectoryName(content), true); } catch (IOException) { }
        }
    }
}
