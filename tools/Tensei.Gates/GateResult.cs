using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace Tensei.Gates;

/// <summary>One finding. <c>Line</c> is 1-based, 0 = whole file.</summary>
public sealed record Finding(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("message_ja")] string MessageJa);

/// <summary>Output of one gate: <c>gate-&lt;name&gt;.json</c> (60-pr-gates §3) + Japanese Markdown.</summary>
public sealed class GateResult
{
    [JsonPropertyName("gate")] public string Gate { get; }
    [JsonPropertyName("ok")] public bool Ok => Errors.Count == 0 && !Skipped;
    [JsonPropertyName("skipped")] public bool Skipped { get; set; }
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("errors")] public List<Finding> Errors { get; } = new();
    [JsonPropertyName("warnings")] public List<Finding> Warnings { get; } = new();
    [JsonPropertyName("notes_ja")] public List<string> Notes { get; } = new();
    /// <summary>Extra Markdown appended to the summary (e.g. rendered cards, test output).</summary>
    [JsonPropertyName("detail_md")] public string? DetailMarkdown { get; set; }

    public GateResult(string gate) { Gate = gate; }

    public void Error(string file, int line, string msg) => Errors.Add(new Finding(file, line, msg));
    public void Warn(string file, int line, string msg) => Warnings.Add(new Finding(file, line, msg));

    public static readonly Dictionary<string, string> TitlesJa = new()
    {
        ["ownership"] = "ゲート0 所有権（自分のフォルダだけ）",
        ["build"] = "ゲート1 ビルドチェック",
        ["ai-review"] = "ゲート2 AIによる一次レビュー",
        ["card"] = "ゲート3 説明文と設計データの一致",
        ["tests"] = "ゲート4 効果のテスト",
    };

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        var title = TitlesJa.TryGetValue(Gate, out var t) ? t : Gate;
        var mark = Skipped ? "⏭️ スキップ" : Ok ? "✅ 合格" : "❌ 不合格";
        sb.Append("### ").Append(title).Append(" — ").AppendLine(mark);
        foreach (var n in Notes) sb.Append("- ").AppendLine(n);
        if (Errors.Count > 0)
        {
            sb.AppendLine().AppendLine("**直すところ**").AppendLine();
            foreach (var e in Errors) sb.Append("- ").Append(Loc(e)).AppendLine(e.MessageJa);
        }
        if (Warnings.Count > 0)
        {
            sb.AppendLine().AppendLine("**気をつけるところ**").AppendLine();
            foreach (var w in Warnings) sb.Append("- ").Append(Loc(w)).AppendLine(w.MessageJa);
        }
        if (!string.IsNullOrEmpty(DetailMarkdown)) sb.AppendLine().AppendLine(DetailMarkdown);
        return sb.ToString();
    }

    static string Loc(Finding f) =>
        string.IsNullOrEmpty(f.File) ? "" : f.Line > 0 ? $"`{f.File}` {f.Line}行目: " : $"`{f.File}`: ";

    public void Write(string outDir)
    {
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, $"gate-{Gate}.json"), ToJson() + "\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, $"gate-{Gate}.md"), ToMarkdown(), new UTF8Encoding(false));
        var summary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (!string.IsNullOrEmpty(summary))
            File.AppendAllText(summary, ToMarkdown() + "\n", new UTF8Encoding(false));
    }
}
