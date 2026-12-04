using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Tensei.Core;
using Xunit;

namespace Tensei.Library.Tests
{
    /// <summary>
    /// REQ-0030: every Lua number that enters the library has a defined outcome. A systematic matrix — every exposed
    /// function (effects, selectors, shapes from the registry; find/first/after/log; the standard functions that take an
    /// integer) × every numeric argument × {inf, -inf, nan, huge, -huge, fractional, negative, numeric string, nil} —
    /// asserts the outcome, the Japanese message verbatim, and that 「ライブラリの内部エラー」 is never reached; a seeded
    /// property test does the same for random scripts. This file uses only public, pre-REQ-0030 API, so it also runs
    /// against the old library (negative control).
    /// </summary>
    public class NonFiniteNumbersTests
    {
        public const string Internal = "ライブラリの内部エラー";
        public const string Hint = "割る数が 0 になっていないか確かめてください";

        /// <summary>The student message for a non-finite value (20-lua-api §7), verbatim.</summary>
        public static string NonFinite(string what, string value)
        {
            string w = what + (what[what.Length - 1] < 128 ? " " : "");
            switch (value)
            {
                case "inf": return w + "が無限大（inf）です。0 で割ると無限大になります。" + Hint;
                case "-inf": return w + "がマイナスの無限大（-inf）です。0 で割ると無限大になります。" + Hint;
                default: return w + "が nan（数ではない値）です。0 を 0 で割ると nan になります。" + Hint;
            }
        }

        public static readonly (string name, string lua)[] Values =
        {
            ("inf", "1/0"), ("-inf", "-1/0"), ("nan", "0/0"), ("huge", "1e300"), ("-huge", "-1e300"),
            ("frac", "2.5"), ("neg", "-1"), ("str", "\"3\""), ("nil", "nil"),
        };

        /// <summary>One cast of <paramref name="body"/> by a unit with an enemy in range; the lua_error / lua_warn / lua_log texts.</summary>
        public static (List<string> errors, List<string> warns, List<string> logs) Cast(string body)
        {
            var (s, w) = LK.Solo("function cast(me)\n" + body + "\nend");
            w.SpawnEnemy("grunt", 1, 6500, 6500, null, null);
            w.ForceCast(0);
            var ev = LK.Drain(s);
            return (ev.Where(e => e.Kind == SimEventKind.LuaError).Select(e => e.Text).ToList(),
                    ev.Where(e => e.Kind == SimEventKind.LuaWarn).Select(e => e.Text).ToList(),
                    ev.Where(e => e.Kind == SimEventKind.LuaLog).Select(e => e.Text).ToList());
        }

        // ------------------------------------------------------------------ library calls

        public sealed class Case
        {
            public string Id = "", Lua = "", What = "", Label = "", Value = "", Kind = "";
            public bool Required, Ranged;
            public override string ToString() => Id;
        }

        private static string Num(double d) => d.ToString("R", CultureInfo.InvariantCulture);

        private static string Valid(ParamAttribute p)
        {
            switch (p.Kind)
            {
                case ParamKind.Choice: return "\"" + p.Choices.Split(',')[0] + "\"";
                case ParamKind.Point: return "me";
                case ParamKind.Direction: return "\"facing\"";
                default: return double.IsInfinity(p.Min) || double.IsInfinity(p.Max) ? "1" : Num((p.Min + p.Max) / 2);
            }
        }

        private static IEnumerable<Case> EntryCases(RegistryEntry e, Func<string, string> call, string callName)
        {
            foreach (var p in e.Params)
            {
                if (p.Kind == ParamKind.Choice) continue;
                var subs = p.Kind == ParamKind.Point ? new[] { ".x", ".y" } : new[] { "" };
                foreach (var sub in subs)
                    foreach (var (vn, vl) in Values)
                    {
                        var opts = new List<string>();
                        foreach (var q in e.Params)
                        {
                            if (q != p) { opts.Add(q.Name + " = " + Valid(q)); continue; }
                            if (sub == ".x") opts.Add(q.Name + " = { x = " + vl + ", y = 3 }");
                            else if (sub == ".y") opts.Add(q.Name + " = { x = 3, y = " + vl + " }");
                            else opts.Add(q.Name + " = " + vl);
                        }
                        yield return new Case
                        {
                            Id = callName + "." + p.Name + sub + "=" + vn, Lua = call("{ " + string.Join(", ", opts) + " }"),
                            What = callName + " の " + p.Name + sub, Label = e.Name + "." + p.Name + sub, Value = vn, Kind = p.Kind.ToString(),
                            Required = !p.Optional || sub != "", Ranged = !double.IsInfinity(p.Min) && !double.IsInfinity(p.Max) || p.Kind == ParamKind.Point,
                        };
                    }
            }
        }

        public static IEnumerable<Case> LibraryCases()
        {
            var reg = LibraryRegistry.Default;
            foreach (var e in reg.Effects)
            {
                string target = e.Side == Side.Ally ? "me" : "me:first(\"nearest\", { range = 6 })";
                foreach (var c in EntryCases(e, o => "me:" + e.Name + "(" + target + ", " + o + ")", "me:" + e.Name)) yield return c;
            }
            foreach (var e in reg.Shapes)
                foreach (var c in EntryCases(e, o => "me:area(\"" + e.Name + "\", " + o + ")", "me:area(\"" + e.Name + "\")")) yield return c;
            foreach (var e in reg.Selectors)
                foreach (var c in EntryCases(e, o => "me:find(\"" + e.Name + "\", " + o + ")", "me:find(\"" + e.Name + "\")")) yield return c;
            foreach (var (vn, vl) in Values)
            {
                yield return new Case { Id = "me:find.count=" + vn, Lua = "me:find(\"nearest\", { count = " + vl + ", range = 6 })", What = "me:find の count", Label = "count", Value = vn, Ranged = true };
                yield return new Case { Id = "me:find.range=" + vn, Lua = "me:find(\"nearest\", { range = " + vl + " })", What = "me:find の range", Label = "range", Value = vn, Ranged = true };
                yield return new Case { Id = "me:first.range=" + vn, Lua = "me:first(\"nearest\", { range = " + vl + " })", What = "me:first の range", Label = "range", Value = vn, Ranged = true };
                yield return new Case { Id = "me:after=" + vn, Lua = "me:after(" + vl + ", function() end)", What = "me:after の秒数", Label = "after の秒数", Value = vn, Ranged = true, Required = true };
            }
        }

        public static IEnumerable<object[]> LibraryMatrix() => LibraryCases().Select(c => new object[] { c.Id });

        private static readonly Dictionary<string, Case> ById = LibraryCases().ToDictionary(c => c.Id);

        [Theory]
        [MemberData(nameof(LibraryMatrix))]
        public void LibraryArgumentHasTheDefinedOutcome(string id)
        {
            var c = ById[id];
            var (errors, warns, _) = Cast(c.Lua);
            Assert.DoesNotContain(errors, m => m.Contains(Internal));
            switch (c.Value)
            {
                case "inf": case "-inf": case "nan":
                    // a student error: the call, the argument, what was wrong, and the hint (exactly one error)
                    Assert.EndsWith(": " + NonFinite(c.What, c.Value), Assert.Single(errors));
                    break;
                case "str":
                    Assert.EndsWith(": " + c.What + (c.What.EndsWith("秒数") ? "" : " ") + "には数が必要です（\"3\" は文字列です。数は \" で囲まずに書きます）", Assert.Single(errors));
                    break;
                case "huge": case "-huge":
                    // finite: documented ranges clamp with a lua_warn (unchanged behaviour); angles are taken modulo 360
                    Assert.Empty(errors);
                    if (c.Kind == "Direction") Assert.Empty(warns);
                    else Assert.Contains(warns, w => w.StartsWith(c.Label + " は ", StringComparison.Ordinal) && w.Contains("（" + (c.Value == "huge" ? "" : "-") + "1E+300 → "));
                    break;
                case "frac": case "neg":
                    Assert.Empty(errors);
                    break;
                case "nil":
                    if (c.Id.StartsWith("me:after", StringComparison.Ordinal)) Assert.EndsWith(": me:after の秒数には数が必要です", Assert.Single(errors));
                    else if (c.Id.Contains(".x=") || c.Id.Contains(".y=")) Assert.EndsWith(": " + c.What + " には数が必要です", Assert.Single(errors));
                    else if (c.Required) Assert.EndsWith(" がありません", Assert.Single(errors));
                    else Assert.Empty(errors);
                    break;
            }
        }

        /// <summary>REQ-0029's fuzz case, verbatim: radius = math.huge is clamped (math.huge is the largest finite number in
        /// MoonSharp), pct = math.huge is clamped, sec = -1/0 is the student error.</summary>
        [Fact]
        public void InfValuesCaseIsAStudentErrorWithTheHint()
        {
            var (errors, warns, _) = Cast("me:slow(me:area('self_circle', { radius = math.huge }), { pct = math.huge, sec = -1/0 })");
            Assert.Equal(new[] { "self_circle.radius は 0.5〜5 です（1.8E+308 → 5）", "slow.pct は 1〜80 です（1.8E+308 → 80）" }, warns);
            AssertError("skill:me:(2,", ": me:slow の sec がマイナスの無限大（-inf）です。0 で割ると無限大になります。割る数が 0 になっていないか確かめてください", errors);
        }

        [Fact]
        public void DividingByACountOfZeroNamesTheCallAndGivesTheHint()
        {
            var (errors, _, _) = Cast("local count = 0\nme:damage(me:first('nearest', { range = 6 }), { power = 100 / count })");
            AssertError("skill:me:(3,", ": me:damage の power が無限大（inf）です。0 で割ると無限大になります。割る数が 0 になっていないか確かめてください", errors);
            (errors, _, _) = Cast("me:after(0 / 0, function() end)");
            AssertError("skill:me:(2,", ": me:after の秒数が nan（数ではない値）です。0 を 0 で割ると nan になります。割る数が 0 になっていないか確かめてください", errors);
        }

        private static void AssertError(string start, string end, List<string> errors)
        {
            var e = Assert.Single(errors);
            Assert.StartsWith(start, e);
            Assert.EndsWith(end, e);
        }

        [Fact]
        public void LogShowsEveryNumberAsText()
        {
            var texts = new List<string>();
            foreach (var (_, vl) in Values)
            {
                var (errors, _, logs) = Cast("me:log(" + vl + ")");
                Assert.Empty(errors);
                texts.Add(Assert.Single(logs));
            }
            Assert.Equal(new[] { "Infinity", "-Infinity", "NaN", "1E+300", "-1E+300", "2.5", "-1", "3", "nil" }, texts);
            Assert.Equal("1.8E+308", Assert.Single(Cast("me:log(math.huge)").logs));
            Assert.Equal("0.67", Assert.Single(Cast("me:log(2 / 3)").logs));
            Assert.Equal("1E+17", Assert.Single(Cast("me:log(1e17)").logs));
        }

        // ------------------------------------------------------------------ standard functions that take an integer

        public static readonly (string fn, int arg, string lua)[] StdCalls =
        {
            ("string.sub", 2, "me:log(string.sub('abcdef', V))"), ("string.sub", 3, "me:log(string.sub('abcdef', 1, V))"),
            ("string.byte", 2, "me:log(string.byte('abc', V))"), ("string.char", 1, "me:log(string.char(V))"),
            ("string.rep", 2, "me:log(#string.rep('x', V))"), ("string.find", 3, "me:log(string.find('abc', 'b', V))"),
            ("string.match", 3, "me:log(string.match('abc', 'b', V))"), ("string.gsub", 4, "me:log(string.gsub('aaa', 'a', 'b', V))"),
            ("table.insert", 2, "local t = { 1 } table.insert(t, V, 5) me:log(#t)"), ("table.remove", 2, "local t = { 1, 2 } table.remove(t, V) me:log(#t)"),
            ("table.concat", 3, "me:log(table.concat({ 1, 2 }, ',', V))"), ("table.concat", 4, "me:log(table.concat({ 1, 2 }, ',', 1, V))"),
            ("unpack", 2, "me:log(select('#', unpack({ 1, 2 }, V, 2)))"), ("unpack", 3, "me:log(select('#', unpack({ 1, 2 }, 1, V)))"),
            ("select", 1, "me:log(select(V, 'a', 'b'))"), ("tonumber", 2, "me:log(tonumber('10', V))"),
            ("bit32.band", 1, "me:log(bit32.band(V, 255))"), ("bit32.lshift", 2, "me:log(bit32.lshift(1, V))"),
            ("string.format %d", 2, "me:log(string.format('%d', V))"), ("string.format %x", 2, "me:log(string.format('%x', V))"),
            ("string.format %c", 2, "me:log(string.format('%c', V))"),
        };

        public static IEnumerable<object[]> StdMatrix()
        {
            for (int i = 0; i < StdCalls.Length; i++)
                foreach (var (vn, _) in Values) yield return new object[] { StdCalls[i].fn + "#" + StdCalls[i].arg, i, vn };
        }

        [Theory]
        [MemberData(nameof(StdMatrix))]
        public void StandardFunctionArgumentHasTheDefinedOutcome(string id, int index, string value)
        {
            var (fn, arg, lua) = StdCalls[index];
            var (errors, _, _) = Cast(lua.Replace("V", Values.Single(v => v.name == value).lua));
            Assert.DoesNotContain(errors, m => m.Contains(Internal));
            if (value == "inf" || value == "-inf" || value == "nan")
            {
                string what = fn.StartsWith("string.format", StringComparison.Ordinal)
                    ? "string.format の " + fn.Substring(14) + "（" + arg + "つめ）" : fn + " の" + arg + "つめ";
                Assert.True(errors.Count == 1, id + ": " + string.Join(" / ", errors));
                Assert.EndsWith(": " + NonFinite(what, value), errors[0]);
            }
        }

        [Fact]
        public void StandardFunctionsTreatHugeIntegersLikeLua()
        {
            Assert.Equal("", Assert.Single(Cast("me:log(string.sub('abcdef', 1e300))").logs));            // past the end
            Assert.Equal("abcdef", Assert.Single(Cast("me:log(string.sub('abcdef', -1e300))").logs));     // before the start
            Assert.Equal("0", Assert.Single(Cast("me:log(select('#', unpack({ 1, 2, 3 }, 3, 1)))").logs)); // j < i: nothing
            Assert.Equal("0", Assert.Single(Cast("me:log(select('#', unpack({ 1, 2 }, 1, -1)))").logs));
            Assert.EndsWith(": string.format の %d（2つめ）の数が大きすぎます（1E+300）", Assert.Single(Cast("me:log(string.format('%d', 1e300))").errors));
            Assert.EndsWith(": string.format の %c（2つめ）は 0〜65535 の文字の番号です（-1）", Assert.Single(Cast("me:log(string.format('%c', -1))").errors));
            Assert.Equal("Infinity NaN", Assert.Single(Cast("me:log(string.format('%g %g', 1/0, 0/0))").logs)); // text conversions stay allowed
        }

        /// <summary>A literal too large for a double: CoreCLR read it as infinity, Unity's Mono refuses it — a load error everywhere.</summary>
        [Fact]
        public void OverflowingNumberLiteralIsALoadErrorEverywhere()
        {
            var (s, w) = LK.Solo("local INF = 1e999\nfunction cast(me) me:log(INF) end");
            var e = Assert.Single(LK.Drain(s), x => x.Kind == SimEventKind.LuaError);
            Assert.Equal("load", e.Hook);
            Assert.Equal("skill:me:(1,12-16): 数が大きすぎます: 1e999（無限大になる数は書けません。とても大きい数には math.huge を使います）", e.Text);
            // in strings and comments, and numbers a double can hold, nothing changes
            var (s2, w2) = LK.Solo("-- 1e999\nlocal a = '1e999' --[[ 2e999 ]]\nlocal b = 1e308 local c = 0x1p4 local d = 1e-999\nfunction cast(me) me:log(tostring(tonumber(a))) me:log(b > 1 and c == 16 and d == 0) end");
            w2.ForceCast(0);
            var ev = LK.Drain(s2);
            Assert.DoesNotContain(ev, x => x.Kind == SimEventKind.LuaError);
            Assert.Equal(new[] { "nil", "true" }, ev.Where(x => x.Kind == SimEventKind.LuaLog).Select(x => x.Text).ToArray());
        }

        // ------------------------------------------------------------------ property: random scripts

        private static readonly string[] PoolValues =
        {
            "1/0", "-1/0", "0/0", "1e300", "-1e300", "2^63", "-2^63", "2^31", "2.5", "-7", "0", "1", "3", "\"3\"", "\"1e999\"", "\"x\"", "nil", "{}", "me",
            "true", "math.huge", "-math.huge", "1e17", "-0.0", "65536",
        };

        private static IEnumerable<string> CallTemplates()
        {
            foreach (var c in LibraryCases().Where(c => c.Value == "frac")) yield return c.Lua.Replace("2.5", "V");
            foreach (var c in StdCalls) yield return c.lua;
            yield return "me:log(V)";
            yield return "me:log(string.format('%5.1f %s %g', V, V, V))";
            yield return "me:log(tostring(V) .. '')";
            yield return "local t = {} t[V] = 1";
            yield return "for i = 1, V do end";
        }

        [Fact]
        public void RandomScriptsNeverReachTheInternalError()
        {
            var templates = CallTemplates().ToArray();
            var rng = new Random(20261204);   // seeded: the same 400 scripts every run
            int errorsSeen = 0;
            for (int n = 0; n < 400; n++)
            {
                var lines = new List<string>();
                int count = 1 + rng.Next(4);
                for (int k = 0; k < count; k++)
                {
                    var t = templates[rng.Next(templates.Length)];
                    while (t.Contains("V")) { int at = t.IndexOf('V'); t = t.Substring(0, at) + PoolValues[rng.Next(PoolValues.Length)] + t.Substring(at + 1); }
                    lines.Add(t);
                }
                string body = string.Join("\n", lines);
                List<string> errors;
                try { errors = Cast(body).errors; }
                catch (Exception ex) { throw new Exception("CLR exception escaped the sandbox for:\n" + body, ex); }
                Assert.False(errors.Any(m => m.Contains(Internal)), "internal error for:\n" + body + "\n→ " + string.Join(" / ", errors));
                errorsSeen += errors.Count;
            }
            Assert.True(errorsSeen > 50, "the generator should produce student errors too: " + errorsSeen);
        }
    }
}
