using System.Text.RegularExpressions;

namespace Tensei.Gates;

/// <summary>Gate 4 「生徒自身が書く、効果のテスト」 (60-pr-gates §3, 20-lua-api §8).
/// Content: structural requirements (≥ 1 test calls W:cast on my unit; every hook in item.lua is exercised) and the
/// tests themselves via <c>tensei-cli test</c> built from the BASE checkout (student Lua runs only in the sandbox).
/// Library: <c>dotnet test</c> of the author's extension tests + the whole library/core suites — only after the teacher
/// put the label <c>library-run</c> on the PR (library PRs execute student C#).</summary>
public static class TestsGate
{
    public static GateResult RunContent(string headRoot, string toolsRoot, string author, GateRules rules, Catalogue cat)
    {
        var r = new GateResult("tests") { Kind = "content" };
        var load = new GateResult("load");
        var f = StudentFolder.Load(headRoot, author, load, rules, cat);
        string Rel(string s) => $"content/students/{author}/{s}";
        if (f.Tests.Count == 0) { r.Error(Rel("tests/"), 0, "テスト（tests/test_〜.lua）がありません。"); return r; }

        int testFns = 0;
        bool castTested = false;
        var hookStrings = new HashSet<string>();
        foreach (var (rel, src) in f.Tests)
        {
            var lex = new LuaLexer(src);
            if (lex.Error != null) { r.Error(Rel(rel), lex.ErrorLine, $"Luaの文法エラー: {lex.Error}"); continue; }
            var fns = lex.GlobalFunctions().Where(n => n.StartsWith("test_", StringComparison.Ordinal)).ToList();
            testFns += fns.Count;
            var toks = lex.Tokens;
            for (int i = 0; i + 1 < toks.Count; i++)
                if (toks[i].Text == ":" && toks[i + 1].Text == "cast") castTested = true;
            foreach (var t in toks.Where(t => t.Kind == TokKind.String && t.StringValue != null)) hookStrings.Add(t.StringValue!);
        }
        if (testFns == 0) r.Error(Rel("tests/"), 0, "test_ で始まる関数がありません（function test_〜() … end）。");
        if (!castTested) r.Error(Rel("tests/"), 0, "自分のスキルを発動させるテスト（W:cast(me) を使うもの）を1つ以上書いてください。");
        if (f.ItemLua != null && new LuaLexer(f.ItemLua) is { Error: null } il)
            foreach (var h in il.GlobalFunctions().Where(h => Catalogue.Hooks.Contains(h)))
                if (!hookStrings.Contains(h))
                    r.Error(Rel("tests/"), 0, $"アイテムの {h} を確かめるテストがありません（W:fire(me, \"{h}\", …) を使ってください）。");

        var cli = Path.Combine(toolsRoot, "tools", "Tensei.Cli", "Tensei.Cli.csproj");
        if (!File.Exists(cli))
        {
            r.Warn("", 0, "テストを実行する tensei-cli がまだ用意されていないため、テストの形だけを確認しました（講師側の準備待ち）。");
            r.Notes.Add($"テスト関数 {testFns} 個（形の確認のみ）。");
            return r;
        }
        var dir = Path.Combine(headRoot, "content", "students", author);
        var started = DateTime.UtcNow;
        // Build the trusted CLI from the base checkout first, then run the student's Lua out of process with a hard GC
        // heap limit and a wall-clock kill (the in-process allocation guard is not deterministic; handover from Track A).
        var cliOut = Path.Combine(Path.GetTempPath(), "tensei-cli-" + Environment.ProcessId);
        var (bcode, boutput) = Proc.Run("dotnet", new[] { "build", cli, "-c", "Release", "-nologo", "-v", "q", "-o", cliOut },
            toolsRoot, TimeSpan.FromMinutes(8));
        if (bcode != 0)
        {
            r.Error("", 0, "テスト実行ツール（tensei-cli）のビルドに失敗しました（講師側の問題です）。");
            r.DetailMarkdown = $"```\n{string.Join('\n', boutput.Split('\n').TakeLast(20))}\n```";
            return r;
        }
        var (code, output) = Proc.Run("dotnet", new[] { Path.Combine(cliOut, "tensei-cli.dll"), "test", dir },
            headRoot, TimeSpan.FromSeconds(90), new Dictionary<string, string?>
            {
                ["GITHUB_TOKEN"] = null, ["FORGEJO_TOKEN"] = null, ["GATES_TOKEN"] = null,
                ["DOTNET_GCHeapHardLimit"] = "0x20000000",      // 512 MB for the whole test process
            });
        try { Directory.Delete(cliOut, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        var secs = (DateTime.UtcNow - started).TotalSeconds;
        var shown = string.Join('\n', output.Split('\n').Where(l => !l.StartsWith("  Determining", StringComparison.Ordinal)).TakeLast(60));
        r.DetailMarkdown = $"<details><summary>テストの出力</summary>\n\n```\n{shown.Trim()}\n```\n\n</details>";
        if (code != 0 && output.Contains("NotImplementedException", StringComparison.Ordinal))
        {
            // tensei-cli exists but its test runner is still the REQ-0004 skeleton: structural checks only.
            r.Warn("", 0, "テストを実行する tensei-cli がまだ準備中のため、テストの形だけを確認しました（講師側の準備待ち）。");
            r.Notes.Add($"テスト関数 {testFns} 個（形の確認のみ）。");
            r.DetailMarkdown = null;
        }
        else if (code == 124) r.Error(Rel("tests/"), 0, "テストが時間内に終わりませんでした（合計10秒まで）。無限ループになっていませんか？");
        else if (code != 0)
        {
            foreach (var line in output.Split('\n').Where(l => Regex.IsMatch(l, "(失敗|FAIL|エラー)")).Take(15))
                r.Error(Rel("tests/"), 0, line.Trim());
            if (r.Errors.Count == 0) r.Error(Rel("tests/"), 0, "テストが失敗しました（出力を見てください）。");
        }
        else r.Notes.Add($"テスト関数 {testFns} 個がすべて通りました（{secs:0.0}秒、ビルド込み）。");
        return r;
    }

    public static GateResult RunLibrary(string headRoot, string author, bool teacherApproved)
    {
        var r = new GateResult("tests") { Kind = "library" };
        if (!teacherApproved)
        {
            r.Skipped = true;
            r.Notes.Add("ライブラリのPRはC#のコードを実行するため、講師がラベル `library-run` を付けてからテストを実行します。");
            return r;
        }
        var testProj = Path.Combine(headRoot, "core", "tests~", "Tensei.Library.Tests");
        if (!Directory.Exists(testProj)) { r.Error("core/tests~/Tensei.Library.Tests/", 0, "ライブラリのテストプロジェクトがまだありません。"); return r; }
        var env = LibraryTestEnv();
        var (code, output) = Proc.Run("dotnet", new[] { "test", testProj, "-c", "Release", "--nologo",
            "--filter", $"FullyQualifiedName~Extensions.{BuildGate.Pascal(author)}&{NoPerf}" }, headRoot, TimeSpan.FromMinutes(10), env);
        if (code != 0) r.Error("", 0, "自分の拡張のテストが失敗しました。");
        var sln = Directory.GetFiles(headRoot, "*.sln").FirstOrDefault();
        var (code2, output2) = Proc.Run("dotnet", sln != null ? new[] { "test", sln, "-c", "Release", "--nologo", "--filter", NoPerf }
            : new[] { "test", testProj, "-c", "Release", "--nologo", "--filter", NoPerf }, headRoot, TimeSpan.FromMinutes(20), env);
        if (code2 != 0) r.Error("", 0, "ライブラリ・コア・ほかの生徒のテストのどれかが失敗しました（ほかの人を壊していないか確認してください）。");
        r.DetailMarkdown = $"<details><summary>テストの出力</summary>\n\n```\n{string.Join('\n', (output + output2).Split('\n').TakeLast(60)).Trim()}\n```\n\n</details>";
        if (r.Ok) r.Notes.Add("自分の拡張のテストと、全体のテストが通りました。効果の一覧（docs/guides/effects-ja.md）はマージのあとで講師が作り直します。");
        return r;
    }

    /// <summary>Test filter of every gate run (REQ-0029): performance checks (Category=Perf) measure the machine, not the
    /// student's change; they run only in the perf step of test_all (tools/perf/core_perf.sh), never in a gate.</summary>
    public const string NoPerf = "Category!=Perf";

    /// <summary>Environment of the library test runs: no tokens; the committed handout (docs/guides/effects-ja.md, teacher-owned,
    /// outside the student's paths) may be stale — otherwise every library PR that adds an effect fails gate 4 (found by
    /// library-change-e2e, REQ-0015). The catalogue is still generated and checked to contain the new effect.</summary>
    public static Dictionary<string, string?> LibraryTestEnv() =>
        new() { ["GITHUB_TOKEN"] = null, ["FORGEJO_TOKEN"] = null, ["TENSEI_CATALOGUE_STALE_OK"] = "1" };
}
