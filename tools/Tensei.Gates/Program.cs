using System.Text;
using System.Text.Json;

namespace Tensei.Gates;

/// <summary>
/// tensei-gates &lt;ownership|build|card|tests|all&gt; --base SHA --head SHA --author LOGIN
///     [--repo DIR (PR head checkout, default .)] [--tools DIR (base checkout with the teacher's tools, default = --repo)]
///     [--branch NAME] [--labels a,b] [--out DIR (default gate-out)]
/// Exit code 0 = every requested gate passed (or was skipped), 1 = a gate failed, 2 = usage/internal error.
/// </summary>
public static class Program
{
    public static readonly string[] Order = { "ownership", "build", "card", "tests" };

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try { return Run(args); }
        catch (Exception e)
        {
            Console.Error.WriteLine($"tensei-gates: 内部エラー: {e.Message}");
            return 2;
        }
    }

    public static int Run(string[] args)
    {
        if (args.Length == 0) { Console.Error.WriteLine("usage: tensei-gates <ownership|build|card|tests|all> --base SHA --head SHA --author LOGIN"); return 2; }
        var gate = args[0];
        var opt = new Dictionary<string, string>();
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) { Console.Error.WriteLine($"bad arg {args[i]}"); return 2; }
            opt[args[i][2..]] = args[i + 1];
        }
        string repo = Path.GetFullPath(opt.GetValueOrDefault("repo", "."));
        string tools = Path.GetFullPath(opt.GetValueOrDefault("tools", repo));
        string outDir = Path.GetFullPath(opt.GetValueOrDefault("out", "gate-out"));
        string author = opt.GetValueOrDefault("author", "");
        string baseRev = opt.GetValueOrDefault("base", "");
        string headRev = opt.GetValueOrDefault("head", "HEAD");
        var labels = opt.GetValueOrDefault("labels", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (author == "" || baseRev == "") { Console.Error.WriteLine("--author and --base are required"); return 2; }

        // Rules and catalogue always come from the BASE (teacher) checkout, never from the PR.
        var rules = GateRules.Load(tools);
        var cat = Catalogue.Load(tools);
        var gates = gate == "all" ? Order : new[] { gate };
        if (gates.Any(g => !Order.Contains(g))) { Console.Error.WriteLine($"unknown gate {gate}"); return 2; }

        string? kind = null;
        var ownFile = Path.Combine(outDir, "gate-ownership.json");
        bool failed = false;
        foreach (var g in gates)
        {
            if (g != "ownership" && kind == null)
                kind = ReadKind(ownFile) ?? OwnershipGate.Run(repo, baseRev, headRev, author).Kind;
            GateResult r = g switch
            {
                "ownership" => OwnershipGate.Run(repo, baseRev, headRev, author, opt.GetValueOrDefault("branch")),
                "build" => kind switch
                {
                    "library" => BuildGate.RunLibrary(repo, author, cat),
                    "teacher" => TeacherNote("build"),
                    _ => BuildGate.RunContent(repo, author, rules, cat),
                },
                "card" => kind switch
                {
                    "library" => NotApplicable("card", "ライブラリのPRにはカードがありません（効果の一覧は Ja/Help から自動で作られます）。"),
                    "teacher" => TeacherNote("card"),
                    _ => CardGate.Run(repo, author, rules, cat),
                },
                "tests" => kind switch
                {
                    "library" => TestsGate.RunLibrary(repo, author, labels.Contains("library-run")),
                    "teacher" => TeacherNote("tests"),
                    _ => TestsGate.RunContent(repo, tools, author, rules, cat),
                },
                _ => throw new InvalidOperationException(g),
            };
            if (g == "ownership") kind = r.Kind;
            r.Write(outDir);
            Console.WriteLine(r.ToMarkdown());
            if (!r.Ok && !r.Skipped) failed = true;
            if (g == "ownership" && !r.Ok && gates.Length > 1)
            {
                // Later gates are meaningless when the PR touches foreign paths: record them as failed, not run.
                foreach (var rest in gates.Skip(1))
                {
                    var x = new GateResult(rest);
                    x.Error("", 0, "ゲート0（所有権）が不合格のため実行していません。");
                    x.Write(outDir);
                }
                break;
            }
        }
        return failed ? 1 : 0;
    }

    static string? ReadKind(string path)
    {
        if (!File.Exists(path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
    }

    static GateResult NotApplicable(string gate, string note)
    {
        var r = new GateResult(gate);
        r.Notes.Add(note);
        return r;
    }

    static GateResult TeacherNote(string gate) => NotApplicable(gate, "講師のPRです（このゲートは main の CI で全体を確認します）。");
}
