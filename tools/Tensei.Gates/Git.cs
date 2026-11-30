using System.Diagnostics;
using System.Text;

namespace Tensei.Gates;

/// <summary>Minimal git plumbing (no libgit2): runs <c>git -C repo …</c> and returns stdout.</summary>
public static class Git
{
    public static string Run(string repo, params string[] args) => RunBytes(repo, args).Text;

    public static (string Text, int Code, string Err) RunBytes(string repo, string[] args, bool check = true)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(repo);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=off");
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.StandardOutputEncoding = Encoding.UTF8;
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        var text = outTask.Result;
        if (check && p.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({p.ExitCode}): {err.Trim()}");
        return (text, p.ExitCode, err);
    }

    public static string MergeBase(string repo, string a, string b) => Run(repo, "merge-base", a, b).Trim();

    /// <summary>Changed paths between base..head (no rename detection: a rename = delete + add, both checked).</summary>
    public static List<(char Status, string Path)> Changes(string repo, string baseRev, string headRev)
    {
        var text = Run(repo, "diff", "--name-status", "-z", "--no-renames", baseRev, headRev);
        var parts = text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var list = new List<(char, string)>();
        for (int i = 0; i + 1 < parts.Length; i += 2) list.Add((parts[i][0], parts[i + 1]));
        return list;
    }

    public sealed record TreeEntry(string Mode, string Type, string Sha, long Size, string Path);

    public static List<TreeEntry> LsTree(string repo, string rev, string? prefix = null)
    {
        var args = new List<string> { "ls-tree", "-r", "-z", "--long", rev };
        if (prefix != null) { args.Add("--"); args.Add(prefix); }
        var text = Run(repo, args.ToArray());
        var list = new List<TreeEntry>();
        foreach (var rec in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = rec.IndexOf('\t');
            var meta = rec[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            long size = meta.Length > 3 && long.TryParse(meta[3], out var s) ? s : 0;
            list.Add(new TreeEntry(meta[0], meta[1], meta[2], size, rec[(tab + 1)..]));
        }
        return list;
    }

    public static string Show(string repo, string rev, string path) => Run(repo, "show", $"{rev}:{path}");
}
