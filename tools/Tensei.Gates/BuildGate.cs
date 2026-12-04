using System.Diagnostics;
using System.Text.RegularExpressions;
using MoonSharp.Interpreter;

namespace Tensei.Gates;

/// <summary>Gate 1 「ビルドチェック」 (60-pr-gates §3): content → schemas, budget, ranges, hooks == functions, Lua compiles
/// in the sandbox, sizes. Library → naming/metadata rules + <c>dotnet build -warnaserror</c> of Tensei.Library.</summary>
public static class BuildGate
{
    public static GateResult RunContent(string repoRoot, string author, GateRules rules, Catalogue cat)
    {
        var r = new GateResult("build") { Kind = "content" };
        var f = StudentFolder.Load(repoRoot, author, r, rules, cat);
        string Rel(string s) => $"content/students/{author}/{s}";

        if (f.SkillLua != null && CompileLua(r, Rel("unit/skill.lua"), f.SkillLua) is { } skillLex)
            if (!skillLex.GlobalFunctions().Contains("cast"))
                r.Error(Rel("unit/skill.lua"), 0, "function cast(me) … end がありません。スキルが発動したときの処理を cast に書いてください。");

        var hooks = f.Item?.Hooks ?? new List<string>();
        if (f.ItemLua != null)
        {
            if (CompileLua(r, Rel("item/item.lua"), f.ItemLua) is { } lex && f.Item != null)
            {
                var defined = lex.GlobalFunctions().Where(n => Catalogue.Hooks.Contains(n)).ToHashSet();
                foreach (var h in hooks.Where(h => !defined.Contains(h)))
                    r.Error(Rel("item/item.lua"), 0, $"item.yaml の hooks に {h} があるのに、item.lua に function {h}(…) がありません。");
                foreach (var h in defined.Where(h => !hooks.Contains(h)))
                    r.Error(Rel("item/item.yaml"), 0, $"item.lua に {h} があるのに、item.yaml の hooks に書かれていません（書かないと呼ばれません）。");
            }
        }
        else if (hooks.Count > 0)
            r.Error(Rel("item/item.lua"), 0, $"hooks（{string.Join(", ", hooks)}）を使うなら item/item.lua を作ってください。");

        if (f.Tests.Count == 0)
            r.Error(Rel("tests/"), 0, "テスト（tests/test_〜.lua）がありません。少なくとも1つ書いてください。");
        foreach (var (rel, src) in f.Tests)
            CompileLua(r, Rel(rel), src);

        if (r.Ok) CrossCheckWithServerLoader(r, repoRoot, author);
        if (r.Ok) r.Notes.Add($"ユニット「{f.Unit?.Name}」・アイテム「{f.Item?.Name}」のデータとLuaは正しく読めました。");
        return r;
    }

    /// <summary>The server ingest validates with Tensei.Content (40-server §11). Whatever it would reject must fail
    /// here too, so a merged PR never becomes an `invalid` revision. Rules come from content/rules/rules.yaml.</summary>
    static void CrossCheckWithServerLoader(GateResult r, string repoRoot, string author)
    {
        try
        {
            var rulesPath = Path.Combine(repoRoot, "content", "rules", "rules.yaml");
            var rules = File.Exists(rulesPath) ? global::Tensei.Content.RulesYaml.Load(rulesPath).Value?.Sim : null;
            rules ??= global::Tensei.Core.RulesConfig.CreateDefault();
            var dir = Path.Combine(repoRoot, "content", "students", author);
            var loaded = global::Tensei.Content.StudentFolder.Load(dir);
            var errors = new List<global::Tensei.Content.ContentError>(loaded.Errors);
            if (loaded.Value != null) errors.AddRange(global::Tensei.Content.StudentFolder.Validate(loaded.Value, rules));
            foreach (var e in errors)
                r.Error($"content/students/{author}/{e.File}", e.Line ?? 0, $"（サーバー側の検証）{e.Message}");
        }
        catch (Exception e) when (e is NotImplementedException or TypeLoadException)
        {
            r.Warn("", 0, "サーバー側の検証はまだ準備中のため省略しました。");
        }
    }

    /// <summary>Compiles (does not run) a chunk with MoonSharp's hard sandbox; returns the lexer if it compiled.</summary>
    public static LuaLexer? CompileLua(GateResult r, string rel, string source)
    {
        var lex = new LuaLexer(source);
        if (lex.Error != null)
        {
            r.Error(rel, lex.ErrorLine, $"Luaの文法エラー: {lex.Error}");
            return null;
        }
        try
        {
            var script = new Script(CoreModules.Preset_HardSandbox);
            script.LoadString(source, null, rel);
            return lex;
        }
        catch (SyntaxErrorException e)
        {
            var msg = e.DecoratedMessage ?? e.Message;
            var m = Regex.Match(msg, @":\((\d+),\d+(?:-\d+)?\):\s*(.*)$");
            int line = m.Success ? int.Parse(m.Groups[1].Value) : 0;
            var detail = m.Success ? m.Groups[2].Value : msg;
            r.Error(rel, line, $"Luaの文法エラー: {Translate(detail)}");
            return null;
        }
    }

    static string Translate(string m)
    {
        if (m.Contains("'end' expected")) return $"end が足りません（{m}）";
        if (m.Contains("unexpected symbol")) return $"思わぬ記号があります（{m}）";
        if (m.Contains("expected near")) return $"書き方が途中で終わっています（{m}）";
        return m;
    }

    // ---- library PRs -------------------------------------------------------------------------------------------

    public static string Pascal(string id) =>
        string.Concat(id.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

    static readonly Regex AttrRx = new(@"\[(LuaEffect|LuaSelector|LuaShape|LuaTrigger)\(\s*""([^""]*)""(?<rest>[^\]]*)\]");
    static readonly Regex SnakeRx = new("^[a-z][a-z0-9_]{1,31}$");

    /// <summary>Clock reads in test code (REQ-0029, 80-test-strategy §8; the C# rule of tools/perf/check_timing_asserts.py):
    /// a test that times itself fails at random on the shared, CPU-limited runner — in every later library PR too, since
    /// the gate runs all tests. A line (or one of the 6 above) with <c>timing-ok: &lt;reason&gt;</c> is exempt.</summary>
    static readonly Regex ClockRx = new(@"\bStopwatch\b|\.Elapsed(?:Milliseconds|Ticks)?\b|\bDateTime(?:Offset)?\.(?:Utc)?Now\b|\bEnvironment\.TickCount");
    static readonly Regex StringRx = new(@"""(?:[^""\\]|\\.)*""");
    static readonly Regex TimingOkRx = new(@"timing-ok:\s*\S.{7,}");

    public static IEnumerable<int> ClockReads(string src)
    {
        var lines = src.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var code = StringRx.Replace(lines[i], "\"\"").Split("//")[0];   // strings first: "//" may sit inside one
            if (!ClockRx.IsMatch(code)) continue;
            bool ok = false;
            for (int j = i; j >= Math.Max(0, i - 6) && !ok; j--) ok = TimingOkRx.IsMatch(lines[j]);
            if (!ok) yield return i + 1;
        }
    }

    public static GateResult RunLibrary(string repoRoot, string author, Catalogue cat, bool runDotnet = true)
    {
        var r = new GateResult("build") { Kind = "library" };
        var dir = Path.Combine(repoRoot, "core", "Tensei.Library", "Extensions", author);
        var testDir = Path.Combine(repoRoot, "core", "tests~", "Tensei.Library.Tests", "Extensions", author);
        var ns = $"Tensei.Library.Extensions.{Pascal(author)}";
        var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories) : Array.Empty<string>();
        if (files.Length == 0) r.Error($"core/Tensei.Library/Extensions/{author}/", 0, "拡張のC#ファイルがありません。");
        int extensions = 0;
        foreach (var p in files.OrderBy(x => x, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(repoRoot, p).Replace('\\', '/');
            if (!p.EndsWith(".cs", StringComparison.Ordinal)) { r.Error(rel, 0, "ここには .cs ファイルだけを置けます。"); continue; }
            var src = File.ReadAllText(p);
            if (!Regex.IsMatch(src, $@"namespace\s+{Regex.Escape(ns)}\b"))
                r.Error(rel, 0, $"namespace は {ns} にしてください。");
            foreach (Match m in AttrRx.Matches(src))
            {
                extensions++;
                var name = m.Groups[2].Value;
                int line = src[..m.Index].Count(c => c == '\n') + 1;
                if (!SnakeRx.IsMatch(name)) r.Error(rel, line, $"名前「{name}」は英小文字・数字・_ にしてください。");
                var builtIn = m.Groups[1].Value switch
                {
                    "LuaEffect" => cat.Effects.ContainsKey(name), "LuaSelector" => cat.Selectors.ContainsKey(name),
                    "LuaShape" => cat.Shapes.ContainsKey(name), _ => cat.Triggers.Contains(name),
                };
                if (builtIn) r.Error(rel, line, $"「{name}」はすでにある名前です。別の名前にしてください。");
                var rest = m.Groups["rest"].Value;
                if (!Regex.IsMatch(rest, @"\bJa\s*=\s*""[^""]+""")) r.Error(rel, line, "Ja = \"日本語の名前\" を書いてください（効果の一覧に載ります）。");
                if (!Regex.IsMatch(rest, @"\bHelp\s*=\s*""[^""]+""")) r.Error(rel, line, "Help = \"説明\" を書いてください（効果の一覧に載ります）。");
            }
        }
        if (files.Length > 0 && extensions == 0)
            r.Error($"core/Tensei.Library/Extensions/{author}/", 0, "[LuaEffect(\"名前\", …)] などの属性がついたクラスがありません。");
        var tests = Directory.Exists(testDir) ? Directory.GetFiles(testDir, "*.cs", SearchOption.AllDirectories) : Array.Empty<string>();
        if (tests.Length == 0)
            r.Error($"core/tests~/Tensei.Library.Tests/Extensions/{author}/", 0, "拡張ごとに1つ以上の xUnit テストを書いてください。");
        foreach (var p in tests.OrderBy(x => x, StringComparer.Ordinal))
            foreach (var line in ClockReads(File.ReadAllText(p)))
                r.Error(Path.GetRelativePath(repoRoot, p).Replace('\\', '/'), line,
                    "テストで時計（Stopwatch・DateTime.Now など）を使わないでください。かかった時間はサーバーの混み具合で変わり、" +
                    "ほかの人のPRまで落ちることがあります。結果（ダメージ・回数・ログ）を確かめるテストにしてください。");

        var proj = Path.Combine(repoRoot, "core", "Tensei.Library", "Tensei.Library.csproj");
        if (!runDotnet) return r;
        if (!File.Exists(proj))
        {
            r.Error("core/Tensei.Library/", 0, "ライブラリのプロジェクトがまだありません（講師側の準備待ち）。");
            return r;
        }
        var (code, output) = Proc.Run("dotnet", new[] { "build", proj, "-c", "Release", "-warnaserror", "-nologo", "-v", "q" },
            repoRoot, TimeSpan.FromMinutes(8));
        if (code != 0)
        {
            foreach (var line in output.Split('\n').Where(l => l.Contains(": error ")).Distinct().Take(20))
            {
                var m = Regex.Match(line, @"([^\s(]+)\((\d+),\d+\): error (\w+): (.*?)(\s\[.*)?$");
                if (m.Success)
                    r.Error(Path.GetRelativePath(repoRoot, m.Groups[1].Value).Replace('\\', '/'), int.Parse(m.Groups[2].Value),
                        $"C#のビルドエラー {m.Groups[3].Value}: {m.Groups[4].Value}");
                else r.Error("", 0, "C#のビルドエラー: " + line.Trim());
            }
            if (r.Errors.Count == 0) r.Error("", 0, "C#のビルドに失敗しました（ログを確認してください）。");
        }
        else r.Notes.Add($"ライブラリのビルドに成功しました（拡張 {extensions} 個、警告もエラー扱い）。");
        return r;
    }
}

public static class Proc
{
    public static (int Code, string Output) Run(string exe, IEnumerable<string> args, string cwd, TimeSpan timeout,
        IDictionary<string, string?>? env = null)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { p.Kill(true); } catch { /* already gone */ }
            return (124, o.Result + e.Result + "\n(timeout)");
        }
        return (p.ExitCode, o.Result + e.Result);
    }
}
