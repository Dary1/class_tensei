using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Tensei.Analyzers;
using Xunit;

namespace Tensei.Library.Tests
{
    /// <summary>core/Tensei.Analyzers~ on extension-shaped code (gate 1 for library PRs).</summary>
    public class AnalyzerTests
    {
        private static string[] Ids(string code, string path = "core/Tensei.Library/Extensions/s01/X.cs")
        {
            var tree = CSharpSyntaxTree.ParseText(code, path: path);
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p)).Cast<MetadataReference>().ToList();
            refs.Add(MetadataReference.CreateFromFile(typeof(Tensei.Core.SimWorld).Assembly.Location));
            refs.Add(MetadataReference.CreateFromFile(typeof(LibraryRegistry).Assembly.Location));
            var comp = CSharpCompilation.Create("t", new[] { tree }, refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var diags = comp.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new DeterminismAnalyzer())).GetAnalyzerDiagnosticsAsync().Result;
            return diags.Select(d => d.Id).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        private const string Head = "using System; using System.Collections.Generic; using Tensei.Core; using Tensei.Library;\nnamespace Tensei.Library.Extensions.S01 {\n";

        [Fact]
        public void SampleStyleExtensionIsClean()
        {
            var code = Head + "[LuaEffect(\"zap\", Ja = \"ビリビリ\", Help = \"x\")] public sealed class Zap : IEffect {\n [Param(\"sec\", ParamKind.Seconds, Min = 0.25, Max = 3)] public int T;\n public int Apply(EffectContext c, IReadOnlyList<EntityRef> ts) { int n = 0; foreach (var t in ts) { c.World.AddStatus(t, StatusKey.Stun, T); n++; } return n; } } }";
            Assert.Empty(Ids(code));
            Assert.Empty(Ids(File.ReadAllText(FindRepoFile("core/Tensei.Library/Extensions/_sample/Freeze.cs")), "core/Tensei.Library/Extensions/_sample/Freeze.cs"));
        }

        [Theory]
        [InlineData("double x = 1.5; return (int)x;", "TENSEI001")]
        [InlineData("var r = new Random(1); return r.Next();", "TENSEI002")]
        [InlineData("return DateTime.Now.Second;", "TENSEI002")]
        [InlineData("return Guid.NewGuid().GetHashCode();", "TENSEI002")]
        [InlineData("var d = new Dictionary<int, int>(); int s = 0; foreach (var kv in d) s += kv.Key; return s;", "TENSEI002")]
        [InlineData("return System.IO.File.ReadAllText(\"/etc/passwd\").Length;", "TENSEI002")]
        [InlineData("return \"x\".GetHashCode();", "TENSEI002")]
        [InlineData("return (int)Math.Sqrt(2);", "TENSEI001")]
        public void BannedThingsAreReported(string body, string id)
        {
            var code = Head + "public static class Bad { public static int F() { " + body + " } } }";
            Assert.Contains(id, Ids(code));
        }

        [Fact]
        public void StaticMutableFieldIsReportedAndScopeIsExtensionsOnly()
        {
            var code = Head + "public static class Bad { public static int Counter; public const int K = 1; static readonly int[] T = { 1 }; } }";
            Assert.Equal(new[] { "TENSEI003" }, Ids(code));
            Assert.Empty(Ids(code, "core/Tensei.Library/Builtins/X.cs"));
        }

        private static string FindRepoFile(string rel)
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "Tensei.sln"))) d = d.Parent;
            return Path.Combine(d.FullName, rel);
        }
    }
}
