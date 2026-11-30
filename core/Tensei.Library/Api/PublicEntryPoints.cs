using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Tensei.Core;

namespace Tensei.Library
{
    /// <summary>Library identity (bundle fields <c>library_api</c>, <c>library_hash</c>; 30-content-format §7.1).</summary>
    public static class LibraryInfo
    {
        /// <summary>Version of the student Lua API (I2). Bumped only on breaking changes.</summary>
        public const int ApiVersion = 1;

        /// <summary>First 16 hex of SHA-256 over the sorted registry signature (names + param specs).</summary>
        public static string Hash => LibraryRegistry.Default.Hash;
    }

    /// <summary>Result of compiling a script in the sandbox (gate 1, server ingest).</summary>
    public sealed class LuaCheckResult
    {
        [JsonProperty("ok")] public bool Ok { get; set; }
        /// <summary>Japanese message when not ok.</summary>
        [JsonProperty("message")] public string Message { get; set; } = "";
        [JsonProperty("line")] public int Line { get; set; }
        /// <summary>Global functions the chunk defines when run once (sorted ordinal).</summary>
        [JsonProperty("functions")] public List<string> Functions { get; set; } = new List<string>();
    }

    /// <summary>Static checks of student Lua (no sim needed).</summary>
    public static class LuaCheck
    {
        /// <summary>Compile and run the chunk once in a fresh sandbox (no world); report syntax/runtime errors and the
        /// global functions it defines. <paramref name="kind"/> = "skill" | "item" | "test".</summary>
        public static LuaCheckResult Check(string source, string chunkName, string kind)
            => LuaSandbox.CheckSource(source, chunkName, kind);
    }

    /// <summary>Options of a student test run (20-lua-api §8).</summary>
    public sealed class TestRunOptions
    {
        /// <summary>Total wall-clock budget for all tests of a student (gate 4: ≤ 10 s).</summary>
        public int TotalTimeoutMs { get; set; } = 10000;
        /// <summary>Only run tests whose name contains this (optional).</summary>
        public string Filter { get; set; }
    }

    /// <summary>
    /// The public test environment (content/test, 30-content-format §3), already parsed. Built from files by
    /// <c>Tensei.Content.TestEnvironmentLoader</c> (net8); Unity/other hosts may build it directly.
    /// </summary>
    public sealed class TestEnvironment
    {
        /// <summary>Rules with the test enemies (dummy, dummy_boss, walking copies) merged into <c>enemies</c>.</summary>
        public RulesConfig Rules { get; set; } = RulesConfig.CreateDefault();
        /// <summary>Public test cooldown for every level, in ticks (6 s = 120).</summary>
        public int CooldownTicks { get; set; } = 120;
        /// <summary>Test maps by name (test_open, test_line, test_corner, test_fork).</summary>
        public Dictionary<string, StageSpec> Maps { get; set; } = new Dictionary<string, StageSpec>();
        /// <summary>Fixed test allies by template name (test_tank, ...).</summary>
        public Dictionary<string, UnitSpec> Allies { get; set; } = new Dictionary<string, UnitSpec>();
    }

    /// <summary>One student's material for a test run.</summary>
    public sealed class StudentTestInput
    {
        public string StudentId { get; set; } = "";
        /// <summary>My unit (skill lua + params); its cooldown is replaced by the test cooldown.</summary>
        public UnitSpec Unit { get; set; } = new UnitSpec();
        /// <summary>My item or null.</summary>
        public ItemSpec Item { get; set; }
        /// <summary>Test files: file name to Lua source, run in ordinal file-name order.</summary>
        public SortedList<string, string> TestFiles { get; set; } = new SortedList<string, string>(StringComparer.Ordinal);
        /// <summary>Other items referenced by id in W:me{items=...} (optional).</summary>
        public Dictionary<string, ItemSpec> OtherItems { get; set; } = new Dictionary<string, ItemSpec>();
    }

    public sealed class TestCaseResult
    {
        [JsonProperty("file")] public string File { get; set; } = "";
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("passed")] public bool Passed { get; set; }
        /// <summary>Japanese failure message incl. the line number.</summary>
        [JsonProperty("message")] public string Message { get; set; } = "";
        [JsonProperty("line")] public int Line { get; set; }
        [JsonProperty("duration_ms")] public int DurationMs { get; set; }
        /// <summary>print() output captured during the test.</summary>
        [JsonProperty("output")] public List<string> Output { get; set; } = new List<string>();
    }

    /// <summary>Outcome of <see cref="StudentTestRunner.Run"/>; gate 4 = <see cref="GateOk"/>.</summary>
    public sealed class TestReport
    {
        [JsonProperty("student")] public string Student { get; set; } = "";
        [JsonProperty("tests")] public List<TestCaseResult> Tests { get; set; } = new List<TestCaseResult>();
        [JsonProperty("passed")] public int Passed { get; set; }
        [JsonProperty("failed")] public int Failed { get; set; }
        /// <summary>≥ 1 test called W:cast on my unit.</summary>
        [JsonProperty("cast_covered")] public bool CastCovered { get; set; }
        /// <summary>Hooks of my item.lua no test touched.</summary>
        [JsonProperty("hooks_missing")] public List<string> HooksMissing { get; set; } = new List<string>();
        /// <summary>Load errors, timeouts and other problems (Japanese).</summary>
        [JsonProperty("problems")] public List<string> Problems { get; set; } = new List<string>();
        [JsonProperty("duration_ms")] public int DurationMs { get; set; }
        /// <summary>All gate-4 requirements met.</summary>
        [JsonProperty("gate_ok")] public bool GateOk { get; set; }

        public string ToJson() => CanonicalJson.Serialize(this, indented: true);
        public string ToJapaneseText() => TestReportFormatter.Japanese(this);
    }

    /// <summary>Runs a student's tests/*.lua (20-lua-api §8). Backs tensei-cli test, gate 4 and the web test page.
    /// File-based entry point: <c>Tensei.Content.StudentTests.Run(studentDir, contentRoot, options)</c>.</summary>
    public static class StudentTestRunner
    {
        public static TestReport Run(TestEnvironment env, StudentTestInput input, TestRunOptions options)
            => Testing.TestRunnerImpl.Run(env, input, options ?? new TestRunOptions());
    }

    /// <summary>「効果の一覧」 generator (20-lua-api §11).</summary>
    public static class Catalogue
    {
        /// <summary>Markdown listing every effect, selector, shape, trigger and hook. Only "ja" is supported.</summary>
        public static string Markdown(string lang = "ja") => CatalogueWriter.Write(LibraryRegistry.Default, lang);
    }
}
