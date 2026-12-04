using System;
using System.IO;
using System.Linq;
using Tensei.Library.Lua;
using Xunit;

namespace Tensei.Library.Tests
{
    /// <summary>
    /// REQ-0031: the Lua number/text probe (tests/lua_probe) gives exactly the checked-in expected results on CoreCLR.
    /// The same probe runs in Unity EditMode (Mono) and in the Linux player (--tensei-luaprobe) against the same file.
    /// TENSEI_PROBE_OUT=&lt;file&gt; writes this runtime's results (for the cross-runtime report).
    /// </summary>
    public class LuaProbeTests
    {
        internal static string ProbeDir()
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !Directory.Exists(Path.Combine(d.FullName, "tests", "lua_probe"))) d = d.Parent;
            Assert.NotNull(d);
            return Path.Combine(d.FullName, "tests", "lua_probe");
        }

        [Fact]
        public void Probe_matches_the_expected_file()
        {
            string dir = ProbeDir();
            string actual = LuaProbe.Run(File.ReadAllText(Path.Combine(dir, "probe.lua")), File.ReadAllText(Path.Combine(dir, "cases.tsv")));
            string outPath = Environment.GetEnvironmentVariable("TENSEI_PROBE_OUT");
            if (!string.IsNullOrEmpty(outPath)) File.WriteAllText(outPath, actual);
            var diffs = LuaProbe.Compare(actual, File.ReadAllText(Path.Combine(dir, "expected.tsv")));
            Assert.True(diffs.Count == 0, diffs.Count + " probe cases differ from tests/lua_probe/expected.tsv:\n" + string.Join("\n", diffs.Take(60)));
        }
    }
}
