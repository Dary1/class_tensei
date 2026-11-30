using Tensei.Gates;
using Xunit;

namespace Tensei.Gates.Tests;

public class LexerTests
{
    [Fact]
    public void NumbersInsideStringsAndCommentsAreNotLiterals()
    {
        var lua = "-- 3秒ごとに 5 回\nlocal s = \"あと 12 秒\" .. [[ 99 ]]\n--[[ 7\n8 ]]\nlocal x = P.a + 1 - 0\n";
        var r = new GateResult("card");
        CardGate.CheckLua(r, "x.lua", lua, new List<Param> { new("a", "number", 2, 1) });
        Assert.True(r.Ok, string.Join("; ", r.Errors.Select(e => e.MessageJa)));
    }

    [Theory]
    [InlineData("local x = 2", "2")]
    [InlineData("local x = 0.5", "0.5")]
    [InlineData("local x = 1e3", "1e3")]
    [InlineData("local x = 0x10", "0x10")]
    [InlineData("local x = .25", ".25")]
    public void NumericLiteralsAreFlagged(string lua, string lit)
    {
        var r = new GateResult("card");
        CardGate.CheckLua(r, "x.lua", lua, new List<Param>());
        Assert.Contains(r.Errors, e => e.MessageJa.Contains($"「{lit}」"));
    }

    [Fact]
    public void NumberOkCommentAllowsLiteral()
    {
        var r = new GateResult("card");
        CardGate.CheckLua(r, "x.lua", "local half = 2 -- number-ok\n", new List<Param>());
        Assert.True(r.Ok);
    }

    [Fact]
    public void ParamUsesBothSyntaxesAndUndeclared()
    {
        var r = new GateResult("card");
        CardGate.CheckLua(r, "x.lua", "f(P.a, P[\"b\"], P.c)", new List<Param> { new("a", "number", 1, 1), new("b", "number", 1, 1) });
        Assert.Single(r.Errors);
        Assert.Contains("P.c", r.Errors[0].MessageJa);
    }

    [Fact]
    public void GlobalFunctionsIgnoreLocals()
    {
        var lex = new LuaLexer("function cast(me) end\nlocal function helper() end\non_kill = function(me, e) end\nlocal function on_attack() end");
        var g = lex.GlobalFunctions();
        Assert.Contains("cast", g);
        Assert.Contains("on_kill", g);
        Assert.DoesNotContain("helper", g);
        Assert.DoesNotContain("on_attack", g);
    }

    [Fact]
    public void UnclosedStringIsReportedWithLine()
    {
        var lex = new LuaLexer("local a = 1\nlocal b = \"oops\n");
        Assert.NotNull(lex.Error);
        Assert.Equal(2, lex.ErrorLine);
    }
}

public class RendererTests
{
    static readonly UnitData Mina = new()
    {
        Name = "氷の魔導士ミナ", SkillName = "氷の輪",
        Stats = new() { ["hp"] = 4, ["atk"] = 7, ["range"] = 5, ["speed"] = 4 },
        Params = new() { new("radius", "cells", 2, 1), new("slow_sec", "seconds", 2.5m, 1) },
    };

    [Theory]
    [InlineData("{{value.hp}}", "300")]
    [InlineData("{{value.atk}}", "26")]
    [InlineData("{{value.range}}", "2.25マス")]
    [InlineData("{{value.speed}}", "1.2秒")]
    [InlineData("{{stat.atk}}", "7")]
    [InlineData("{{P.slow_sec}}", "2.5")]
    [InlineData("{{P.radius}}", "2")]
    [InlineData("{{effect.slow}}", "スロー")]
    [InlineData("{{cooldown}}", "クールダウン 未投票")]
    public void RendersDesignExamples(string tpl, string expected)
    {
        var r = new GateResult("card");
        var rd = new CardRenderer(Mina, new ItemData(), new GateRules(), new Catalogue(), "mina").Render(tpl, false, r, "c.md");
        Assert.True(r.Ok);
        Assert.Equal(expected, rd.Text);
    }

    [Fact]
    public void SpeedClampsAtMinimumInterval()
    {
        var rd = new CardRenderer(null, null, new GateRules(), new Catalogue(), "x");
        Assert.Equal("0.4秒", rd.Value("speed", 15));   // max(8, 32-30) = 8 ticks
    }

    [Fact]
    public void ItemStatsAreSigned()
    {
        var item = new ItemData { Stats = new() { ["speed"] = 2, ["hp"] = -1 } };
        var r = new GateResult("card");
        var rd = new CardRenderer(Mina, item, new GateRules(), new Catalogue(), "ken").Render("{{stat.speed}}/{{stat.hp}}/{{stat.atk}}", true, r, "c.md");
        Assert.Equal("+2/-1/0", rd.Text);
    }

    [Fact]
    public void UnknownPlaceholderAndBracesAreErrors()
    {
        var r = new GateResult("card");
        new CardRenderer(Mina, null, new GateRules(), new Catalogue(), "x").Render("{{P.nope}} {{oops", false, r, "c.md");
        Assert.Equal(2, r.Errors.Count);
    }
}

/// <summary>Git-repo based ownership tests need POSIX git semantics (symlinks, temp paths); the gates run on Linux
/// (CI image, devserver). On Windows they are skipped with this reason instead of failing.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute() { if (OperatingSystem.IsWindows()) Skip = "ゲートはLinuxで動かす（Windowsではgitのsymlink・一時パスの扱いが違うため省略）"; }
}

public sealed class UnixTheoryAttribute : TheoryAttribute
{
    public UnixTheoryAttribute() { if (OperatingSystem.IsWindows()) Skip = "ゲートはLinuxで動かす（Windowsでは省略）"; }
}

public class OwnershipTests
{
    [Fact]
    public void PascalCaseOfIds()
    {
        Assert.Equal("Mina", BuildGate.Pascal("mina"));
        Assert.Equal("S07Kai", BuildGate.Pascal("s07_kai"));
    }

    [UnixTheory]
    [InlineData("teacher", true)]
    [InlineData("tensei-reviewer", false)]
    [InlineData("A", false)]
    [InlineData("1abc", false)]
    public void AuthorValidation(string author, bool ok)
    {
        var (dir, b, h) = FixturePrTests.MakeRepo("good-tune-shield");
        try
        {
            var r = OwnershipGate.Run(dir, b, h, author);
            // teacher PRs are unrestricted; invalid student ids are rejected before path checks
            Assert.Equal(ok, r.Ok);
        }
        finally { Directory.Delete(dir, true); }
    }

    [UnixFact]
    public void SymlinkInOwnFolderIsRejected()
    {
        var (dir, b, _) = FixturePrTests.MakeRepo("good-tune-shield");
        try
        {
            File.CreateSymbolicLink(Path.Combine(dir, "content", "students", "akane", "tests", "test_link.lua"), "/etc/passwd");
            Git.Run(dir, "add", "-A");
            Git.Run(dir, "commit", "-qm", "link");
            var h = Git.Run(dir, "rev-parse", "HEAD").Trim();
            var r = OwnershipGate.Run(dir, b, h, "akane");
            Assert.Contains(r.Errors, e => e.MessageJa.Contains("シンボリックリンク"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [UnixFact]
    public void BigFileIsRejected()
    {
        var (dir, b, _) = FixturePrTests.MakeRepo("good-tune-shield");
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "content", "students", "akane", "art_big.bin"), new byte[(1 << 20) + 10]);
            Git.Run(dir, "add", "-A");
            Git.Run(dir, "commit", "-qm", "big");
            var h = Git.Run(dir, "rev-parse", "HEAD").Trim();
            var r = OwnershipGate.Run(dir, b, h, "akane");
            Assert.Contains(r.Errors, e => e.MessageJa.Contains("大きすぎます"));
        }
        finally { Directory.Delete(dir, true); }
    }
}

/// <summary>Regression (REQ-0015, library-change-e2e): a student library PR adds an effect, so the teacher-owned handout is stale
/// until the teacher regenerates it after the merge; gate 4 must not fail the student for it, and must not pass tokens on.</summary>
public class LibraryTestEnvTests
{
    [Fact]
    public void LibraryTestsMayRunWithAStaleHandoutAndWithoutTokens()
    {
        var env = TestsGate.LibraryTestEnv();
        Assert.Equal("1", env["TENSEI_CATALOGUE_STALE_OK"]);
        Assert.Null(env["GITHUB_TOKEN"]);
        Assert.Null(env["FORGEJO_TOKEN"]);
    }
}
