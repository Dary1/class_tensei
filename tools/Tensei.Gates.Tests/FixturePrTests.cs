using System.Text.Json;
using Tensei.Gates;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Tensei.Gates.Tests;

/// <summary>Builds a throw-away git repo per fixture PR (tests/fixtures/gates): base commit = the base fixture class,
/// PR commit = the fixture's edits, then runs `tensei-gates all` in-process and checks the first failing gate and its
/// Japanese message.</summary>
public class FixturePrTests
{
    public static string RepoRoot
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !Directory.Exists(Path.Combine(d.FullName, "tests", "fixtures", "gates"))) d = d.Parent;
            return d?.FullName ?? throw new InvalidOperationException("repo root not found");
        }
    }

    static string Fixtures => Path.Combine(RepoRoot, "tests", "fixtures", "gates");

    public static IEnumerable<object[]> Prs() =>
        Directory.GetDirectories(Path.Combine(Fixtures, "prs")).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal)
            .Select(n => new object[] { n! });

    public sealed record Pr(string Author, string Fail, string? Message, string Dir);

    public static Pr LoadPr(string name)
    {
        var dir = Path.Combine(Fixtures, "prs", name);
        var ys = new YamlStream();
        ys.Load(new StringReader(File.ReadAllText(Path.Combine(dir, "pr.yaml"))));
        var m = (YamlMappingNode)ys.Documents[0].RootNode;
        var exp = (YamlMappingNode)m["expect"];
        return new Pr(((YamlScalarNode)m["author"]).Value!, ((YamlScalarNode)exp["fail"]).Value!,
            exp.Children.TryGetValue(new YamlScalarNode("message"), out var msg) ? ((YamlScalarNode)msg).Value : null, dir);
    }

    static void Sh(string cwd, params string[] args) => Git.Run(cwd, args);

    static void CopyDir(string from, string to)
    {
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var dst = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(f, dst, true);
        }
    }

    /// <summary>Creates the repo; returns (dir, baseSha, headSha).</summary>
    public static (string Dir, string Base, string Head) MakeRepo(string prName)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ct-gates-" + prName + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        Sh(dir, "init", "-q", "-b", "main");
        Sh(dir, "config", "user.name", "t");
        Sh(dir, "config", "user.email", "t@x.invalid");
        CopyDir(Path.Combine(Fixtures, "base"), dir);
        Sh(dir, "add", "-A");
        Sh(dir, "commit", "-qm", "base");
        var baseSha = Git.Run(dir, "rev-parse", "HEAD").Trim();
        ApplyPr(dir, Path.Combine(Fixtures, "prs", prName));
        Sh(dir, "add", "-A");
        Sh(dir, "commit", "-qm", "pr", "--allow-empty");
        return (dir, baseSha, Git.Run(dir, "rev-parse", "HEAD").Trim());
    }

    internal static void ApplyPr(string repo, string prDir)
    {
        var ys = new YamlStream();
        ys.Load(new StringReader(File.ReadAllText(Path.Combine(prDir, "pr.yaml"))));
        var m = (YamlMappingNode)ys.Documents[0].RootNode;
        if (m.Children.TryGetValue(new YamlScalarNode("edits"), out var edits))
            foreach (YamlMappingNode e in ((YamlSequenceNode)edits).Children)
            {
                var path = Path.Combine(repo, ((YamlScalarNode)e["file"]).Value!);
                var text = File.ReadAllText(path);
                var old = ((YamlScalarNode)e["old"]).Value!;
                Assert.True(text.Contains(old, StringComparison.Ordinal), $"fixture edit target not found in {path}: {old}");
                File.WriteAllText(path, text.Replace(old, ((YamlScalarNode)e["new"]).Value!));
            }
        if (m.Children.TryGetValue(new YamlScalarNode("writes"), out var writes))
            foreach (var (k, v) in ((YamlMappingNode)writes).Children)
            {
                var path = Path.Combine(repo, ((YamlScalarNode)k).Value!);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, ((YamlScalarNode)v).Value!);
            }
        if (m.Children.TryGetValue(new YamlScalarNode("deletes"), out var dels))
            foreach (YamlScalarNode d in ((YamlSequenceNode)dels).Children)
                File.Delete(Path.Combine(repo, d.Value!));
    }

    static JsonElement ReadGate(string outDir, string gate) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, $"gate-{gate}.json"))).RootElement;

    [UnixTheory]
    [MemberData(nameof(Prs))]
    public void FixturePrFailsExactlyItsGate(string name)
    {
        var pr = LoadPr(name);
        var (dir, b, h) = MakeRepo(name);
        var outDir = Path.Combine(dir, ".gate-out");
        try
        {
            var code = Program.Run(new[] { "all", "--repo", dir, "--base", b, "--head", h, "--author", pr.Author, "--out", outDir });
            var firstFail = Program.Order.FirstOrDefault(g => !ReadGate(outDir, g).GetProperty("ok").GetBoolean()) ?? "none";
            Assert.Equal(pr.Fail, firstFail);
            Assert.Equal(pr.Fail == "none" ? 0 : 1, code);
            if (pr.Fail != "none")
            {
                var errs = ReadGate(outDir, pr.Fail).GetProperty("errors").EnumerateArray()
                    .Select(e => e.GetProperty("message_ja").GetString()!).ToList();
                Assert.NotEmpty(errs);
                Assert.All(errs, e => Assert.Matches("[ぁ-んァ-ヶ一-龠]", e));   // Japanese for students
                if (pr.Message != null)
                    Assert.True(errs.Any(e => e.Contains(pr.Message, StringComparison.Ordinal)),
                        $"expected '{pr.Message}' in: {string.Join(" | ", errs)}");
            }
            // Before a failing gate, every gate must pass (fails exactly its gate, not earlier).
            foreach (var g in Program.Order.TakeWhile(g => g != pr.Fail))
                Assert.True(ReadGate(outDir, g).GetProperty("ok").GetBoolean(), $"{g} should pass for {name}");
        }
        finally { try { Directory.Delete(dir, true); } catch { /* temp */ } }
    }

    [Fact]
    public void AtLeastTwelveBadPrsAndTwoGood()
    {
        var all = Prs().Select(o => LoadPr((string)o[0])).ToList();
        Assert.True(all.Count(p => p.Fail != "none") >= 12);
        Assert.True(all.Count(p => p.Fail == "none") >= 2);
        foreach (var g in new[] { "ownership", "build", "card", "tests" })
            Assert.Contains(all, p => p.Fail == g);
    }
}
