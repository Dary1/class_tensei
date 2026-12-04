using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.Tensei;
using Xunit;

namespace Tensei.Library.Tests
{
    /// <summary>
    /// REQ-0031: the Lua runtime behaves the same on CoreCLR (server) and Mono (cabinet) by construction — the patched,
    /// vendored MoonSharp (core/MoonSharp~) converts numbers and text with exact integer arithmetic, sorts with one fixed
    /// algorithm and classifies characters with fixed tables. These tests pin the pieces that the probe
    /// (LuaProbeTests, tests/lua_probe) does not reach directly. No clock is read; random inputs come from fixed seeds.
    /// </summary>
    public class RuntimeIndependenceTests
    {
        private static string RepoFile(string rel)
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, rel))) d = d.Parent;
            Assert.NotNull(d);
            return Path.Combine(d.FullName, rel);
        }

        /// <summary>core/Plugins/MoonSharp.Interpreter.dll carries the digest of the sources it was built from
        /// (tools/moonsharp/build.sh); a source change without a rebuilt DLL fails here.</summary>
        [Fact]
        public void MoonSharpDllWasBuiltFromTheVendoredSources()
        {
            string ms = Path.GetDirectoryName(RepoFile("core/MoonSharp~/MoonSharp.Interpreter.csproj"));
            var files = Directory.EnumerateFiles(Path.Combine(ms, "src"), "*.cs", SearchOption.AllDirectories)
                .Select(f => "src/" + Path.GetRelativePath(Path.Combine(ms, "src"), f).Replace('\\', '/'))
                .OrderBy(f => f, StringComparer.Ordinal).ToList();
            var sb = new StringBuilder();
            foreach (var f in files) sb.Append(f).Append('\n').Append(Sha(File.ReadAllBytes(Path.Combine(ms, f)))).Append('\n');
            sb.Append("MoonSharp.Interpreter.csproj\n").Append(Sha(File.ReadAllBytes(Path.Combine(ms, "MoonSharp.Interpreter.csproj")))).Append('\n');
            string digest = Sha(Encoding.UTF8.GetBytes(sb.ToString()));
            string inDll = typeof(Script).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "TenseiSourceDigest").Value;
            Assert.True(digest == inDll, "core/Plugins/MoonSharp.Interpreter.dll was built from other sources (dll " + inDll + ", sources " + digest + "): run tools/moonsharp/build.sh");
        }

        private static string Sha(byte[] b)
        {
            using (var s = SHA256.Create()) return string.Concat(s.ComputeHash(b).Select(x => x.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
        }

        /// <summary>table.sort's algorithm is the one CoreCLR (.NET 8) runs: the same comparator calls in the same order and
        /// the same result as List&lt;T&gt;.Sort, for random sizes, heavy ties and non-transitive order functions (where .NET
        /// runs off the partition, the port raises Lua's "invalid order function for sorting" at the same point).</summary>
        [Fact]
        public void TableSortIsTheIntrosortThatCoreClrRuns()
        {
            ulong st = 0x9E3779B97F4A7C15UL;
            int R(int n) { st ^= st << 13; st ^= st >> 7; st ^= st << 17; return (int)(st % (ulong)n); }
            int overruns = 0;
            for (int round = 0; round < 600; round++)
            {
                int n = round < 40 ? round : R(round % 5 == 0 ? 600 : 120);
                int keys = 1 + R(round % 3 == 0 ? 3 : 40);
                var data = Enumerable.Range(0, n).Select(i => (k: R(keys), id: i)).ToList();
                // every 7th round a stateful order function (a Lua comparator with a counter can be one): a fresh random
                // answer per call, neither transitive nor antisymmetric — the only kind that can run off a partition
                bool broken = round % 7 == 6;
                var table = new Dictionary<(int, int), int>();
                int Cmp((int k, int id) a, (int k, int id) b)
                {
                    if (!broken) return a.k.CompareTo(b.k);
                    return R(10) < 9 ? -1 : R(3) - 1;       // mostly "less": scans run to the ends
                }
                var callsNet = new List<(int, int)>();
                var callsPort = new List<(int, int)>();
                var lNet = data.ToList();
                var lPort = data.ToList();
                bool netThrew = false, portThrew = false;
                ulong saved = st;
                try { lNet.Sort((a, b) => { callsNet.Add((a.id, b.id)); return Cmp(a, b); }); }
                catch (Exception e) when (e is InvalidOperationException || e is ArgumentException) { netThrew = true; }
                st = saved;
                table.Clear();
                try { TenseiSort.Sort(lPort, (a, b) => { callsPort.Add((a.id, b.id)); return Cmp(a, b); }); }
                catch (ScriptRuntimeException e) { portThrew = true; Assert.Equal("invalid order function for sorting", e.Message); }
                Assert.Equal(netThrew, portThrew);
                Assert.Equal(callsNet, callsPort);
                if (!netThrew) Assert.Equal(lNet.Select(x => x.id), lPort.Select(x => x.id));
                else overruns++;
            }
            Assert.True(overruns > 0, "the broken order functions never ran off a partition — the overrun path is untested");
        }

        /// <summary>The lexer's fixed character tables (Unicode 15.0) answer exactly what .NET 8 answers, so the server
        /// compiles every script as before; Unity's Mono now uses the same tables instead of its own.</summary>
        [Fact]
        public void LexerCharacterTablesEqualDotNet8()
        {
            Assert.StartsWith("8.", Environment.Version.ToString());
            var bad = new List<string>();
            for (int c = 0; c < 0x10000; c++)
            {
                char ch = (char)c;
                if (LuaChars.IsLetter(ch) != char.IsLetter(ch)) bad.Add("letter " + c.ToString("X4"));
                if (LuaChars.IsLetterOrDigit(ch) != char.IsLetterOrDigit(ch)) bad.Add("letter/digit " + c.ToString("X4"));
                if (LuaChars.IsWhiteSpace(ch) != char.IsWhiteSpace(ch)) bad.Add("white " + c.ToString("X4"));
            }
            Assert.Empty(bad);
        }

        /// <summary>Property (seeded): every finite double survives text → number exactly through "%.17g"; tostring is
        /// idempotent through tonumber; "%.Ne" text parses back to the double nearest to the printed decimal (checked
        /// against BigInteger arithmetic); parsing is correctly rounded at random halfway points.</summary>
        [Fact]
        public void FormatParseRoundTrips()
        {
            ulong st = 20261204;
            ulong Next() { st ^= st << 13; st ^= st >> 7; st ^= st << 17; return st; }
            for (int i = 0; i < 20000; i++)
            {
                double x;
                switch (i % 4)
                {
                    case 0: x = BitConverter.Int64BitsToDouble((long)Next()); break;                       // any bit pattern
                    case 1: x = ((long)(Next() % 2000001) - 1000000) / (double)(1 + (long)(Next() % 3600)); break;   // a student's fraction
                    case 2: x = BitConverter.Int64BitsToDouble((long)(Next() % 0x0010000000000000UL)); break;  // subnormal
                    default: x = (double)(long)(Next() >> 8) * (Next() % 2 == 0 ? 1 : -1); break;           // large integers
                }
                if (double.IsNaN(x) || double.IsInfinity(x)) continue;
                string g17 = LuaNumberText.Format("%.17g", x);
                Assert.True(LuaNumberText.TryParse(g17, out double back) && Bits(back) == Bits(x), g17);
                string t = LuaNumberText.ToLuaString(x);
                Assert.True(LuaNumberText.TryParse(t, out double t1), t);
                Assert.Equal(t, LuaNumberText.ToLuaString(t1));
                string e = LuaNumberText.Format("%.20e", x);
                Assert.True(LuaNumberText.TryParse(e, out double e1));
                Assert.Equal(Bits(x), Bits(e1));          // 21 significant digits always identify the double
            }
            // halfway points between neighbouring doubles parse to the even one; one digit more or less decides
            for (int i = 0; i < 3000; i++)
            {
                double x = Math.Abs(BitConverter.Int64BitsToDouble((long)(Next() >> 2)));
                if (double.IsNaN(x) || double.IsInfinity(x) || x == double.MaxValue) continue;
                double up = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(x) + 1);
                string half = ExactMidpoint(x, up);
                Assert.True(LuaNumberText.TryParse(half, out double h));
                bool xEven = (BitConverter.DoubleToInt64Bits(x) & 1) == 0;
                Assert.Equal(Bits(xEven ? x : up), Bits(h));
                Assert.True(LuaNumberText.TryParse(half + "1", out double h2));
                Assert.Equal(Bits(up), Bits(h2));
            }
        }

        private static long Bits(double d) => BitConverter.DoubleToInt64Bits(d);

        /// <summary>The exact decimal text of (a + b) / 2 for adjacent positive doubles a &lt; b.</summary>
        private static string ExactMidpoint(double a, double b)
        {
            System.Numerics.BigInteger num, den;
            Exact(a, out var na, out int ea);
            Exact(b, out var nb, out int eb);
            int e = Math.Min(ea, eb) - 1;
            num = (na << (ea - e)) + (nb << (eb - e));      // (a + b) * 2^-e, then /2 by e - 1 … value = num * 2^(e-1)
            int exp2 = e - 1;
            // value = num * 2^exp2 = num * 5^-exp2 / 10^-exp2 (exp2 < 0) — an exact finite decimal
            if (exp2 >= 0) return (num << exp2).ToString() + ".0";
            den = System.Numerics.BigInteger.Pow(5, -exp2);
            string digits = (num * den).ToString();
            int scale = -exp2;
            if (digits.Length <= scale) digits = new string('0', scale - digits.Length + 1) + digits;
            return digits.Substring(0, digits.Length - scale) + "." + digits.Substring(digits.Length - scale);
        }

        private static void Exact(double d, out System.Numerics.BigInteger m, out int e)
        {
            long bits = BitConverter.DoubleToInt64Bits(d);
            int be = (int)((bits >> 52) & 0x7FF);
            long f = bits & 0xFFFFFFFFFFFFFL;
            if (be == 0) { m = f; e = -1074; } else { m = f | (1L << 52); e = be - 1075; }
        }
    }
}
