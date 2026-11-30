using System.Text.RegularExpressions;

namespace Tensei.Gates;

/// <summary>Gate 0 (60-pr-gates §2): a student PR touches only the author's content folder (content PR) or only the
/// author's library extension folders (library PR) — never both, never anything else. Teacher PRs are unrestricted.</summary>
public static class OwnershipGate
{
    public static readonly Regex StudentId = new("^[a-z][a-z0-9_]{1,19}$", RegexOptions.CultureInvariant);
    public const string Teacher = "teacher";
    static readonly HashSet<string> Reserved = new() { "teacher", "tensei-bot", "tensei-reviewer", "admin", "root" };
    public const long MaxFileBytes = 1L << 20;          // non-LFS file ≤ 1 MB
    public const long MaxFolderBytes = 80L << 20;       // a student folder ≤ 80 MB (LFS sizes counted)

    public static string ContentPrefix(string id) => $"content/students/{id}/";
    public static string LibraryPrefix(string id) => $"core/Tensei.Library/Extensions/{id}/";
    public static string LibraryTestPrefix(string id) => $"core/tests~/Tensei.Library.Tests/Extensions/{id}/";

    public static GateResult Run(string repo, string baseRev, string headRev, string author, string? branch = null)
    {
        var r = new GateResult("ownership");
        if (author == Teacher)
        {
            r.Kind = "teacher";
            r.Notes.Add("講師のPRです（変更範囲の制限はありません）。");
            return r;
        }
        if (!StudentId.IsMatch(author) || Reserved.Contains(author))
        {
            r.Error("", 0, $"作者「{author}」は生徒IDの形式ではありません（英小文字で始まる2〜20文字）。");
            return r;
        }
        if (branch != null && !branch.StartsWith(author + "/", StringComparison.Ordinal))
            r.Warn("", 0, $"ブランチ名は「{author}/〜」にしてください（いまは「{branch}」）。");

        var mb = Git.MergeBase(repo, baseRev, headRev);
        var changes = Git.Changes(repo, mb, headRev);
        if (changes.Count == 0)
        {
            r.Error("", 0, "変更がありません。");
            return r;
        }
        bool content = false, library = false;
        foreach (var (_, path) in changes)
        {
            if (path.StartsWith(ContentPrefix(author), StringComparison.Ordinal)) content = true;
            else if (path.StartsWith(LibraryPrefix(author), StringComparison.Ordinal) ||
                     path.StartsWith(LibraryTestPrefix(author), StringComparison.Ordinal)) library = true;
            else r.Error(path, 0, ForeignMessage(path, author));
        }
        if (content && library)
            r.Error("", 0, "ユニット・アイテムの変更とライブラリ（C#）の変更は、別々のPRに分けてください。");
        r.Kind = library && !content ? "library" : "content";

        // Head-tree checks on the author's own folders: no symlinks/submodules, size limits, LFS for .vrm.
        var touched = changes.Where(c => c.Status != 'D').Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var tree = r.Kind == "library"
            ? Git.LsTree(repo, headRev, LibraryPrefix(author)).Concat(Git.LsTree(repo, headRev, LibraryTestPrefix(author))).ToList()
            : Git.LsTree(repo, headRev, ContentPrefix(author));
        long folderBytes = 0;
        foreach (var e in tree)
        {
            bool mine = e.Path.StartsWith(ContentPrefix(author), StringComparison.Ordinal);
            long size = e.Size;
            bool lfs = false;
            if (e.Type == "blob" && size < 400)
            {
                var head = Git.Show(repo, headRev, e.Path);
                var m = Regex.Match(head, @"^version https://git-lfs\.github\.com/spec/v1\n(?:.*\n)*?size (\d+)", RegexOptions.Multiline);
                if (m.Success) { lfs = true; size = long.Parse(m.Groups[1].Value); }
            }
            if (mine) folderBytes += size;
            if (!touched.Contains(e.Path)) continue;
            if (e.Mode == "120000") r.Error(e.Path, 0, "シンボリックリンクは置けません。ふつうのファイルにしてください。");
            else if (e.Mode == "160000") r.Error(e.Path, 0, "サブモジュールは置けません。");
            else if (!lfs && e.Size > MaxFileBytes)
                r.Error(e.Path, 0, $"ファイルが大きすぎます（{e.Size / 1024} KB）。1 MB までです（VRMはGit LFSで）。");
            if (e.Path.EndsWith(".vrm", StringComparison.OrdinalIgnoreCase) && !lfs)
                r.Error(e.Path, 0, "VRMファイルはGit LFSで追加してください（git lfs track \"*.vrm\"）。");
        }
        if (folderBytes > MaxFolderBytes)
            r.Error(ContentPrefix(author), 0, $"フォルダ全体が大きすぎます（{folderBytes >> 20} MB）。80 MB までです。");

        if (r.Ok)
            r.Notes.Add(r.Kind == "library"
                ? $"ライブラリ拡張のPRです（`{LibraryPrefix(author)}`）。テストの実行には講師の確認ラベル `library-run` が必要です。"
                : $"ユニット・アイテムのPRです（`{ContentPrefix(author)}` だけを変更）。");
        return r;
    }

    static string ForeignMessage(string path, string author)
    {
        var m = Regex.Match(path, "^content/students/([^/]+)/");
        if (m.Success)
            return $"ほかの人のフォルダ（{m.Groups[1].Value}）は変更できません。自分のフォルダ `content/students/{author}/` だけを変更してください。";
        if (path.StartsWith("core/Tensei.Library/Extensions/", StringComparison.Ordinal))
            return $"ライブラリ拡張は自分のフォルダ `{LibraryPrefix(author)}` にだけ追加できます。";
        if (path.StartsWith("core/", StringComparison.Ordinal))
            return "コア（core/）は講師が管理しています。生徒は変更できません。";
        if (path.StartsWith(".forgejo/", StringComparison.Ordinal) || path.StartsWith("tools/", StringComparison.Ordinal))
            return "ゲートやツールの設定は変更できません。";
        return $"このファイルは変更できません。自分のフォルダ `content/students/{author}/` だけを変更してください。";
    }
}
