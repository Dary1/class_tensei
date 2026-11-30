using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Tensei.Server.Infra;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Tensei.Server.Services;

public static class Yaml
{
    /// <summary>YAML → JSON. Plain (unquoted) scalars become bool/int/double/null; quoted scalars stay strings.</summary>
    public static JsonNode? ToJson(string yaml)
    {
        var ys = new YamlStream();
        ys.Load(new StringReader(yaml));
        return ys.Documents.Count == 0 ? null : Convert(ys.Documents[0].RootNode);
    }

    static JsonNode? Convert(YamlNode n) => n switch
    {
        YamlMappingNode m => new JsonObject(m.Children.Select(kv => KeyValuePair.Create(((YamlScalarNode)kv.Key).Value ?? "", Convert(kv.Value)))),
        YamlSequenceNode q => new JsonArray(q.Children.Select(Convert).ToArray()),
        YamlScalarNode s => Scalar(s),
        _ => null,
    };

    static JsonNode? Scalar(YamlScalarNode s)
    {
        var v = s.Value ?? "";
        if (s.Style is ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted or ScalarStyle.Literal or ScalarStyle.Folded) return JsonValue.Create(v);
        switch (v)
        {
            case "" or "~" or "null" or "Null" or "NULL": return null;
            case "true" or "True" or "TRUE": return JsonValue.Create(true);
            case "false" or "False" or "FALSE": return JsonValue.Create(false);
        }
        if (long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
            return JsonNode.Parse(l.ToString(CultureInfo.InvariantCulture));   // JsonElement-backed: GetValue<int|long|double> all work
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
            return JsonNode.Parse(d.ToString("R", CultureInfo.InvariantCulture));
        return JsonValue.Create(v);
    }
}

/// <summary>
/// The class repo as seen by the server: a bare mirror (`content-mirror/`) of `Tensei:ContentRepoUrl`
/// (40-server §11). All reads go through `git` so an approved revision is reproducible forever (30 §6).
/// </summary>
public sealed class ContentStore(TenseiOptions opt, ILogger<ContentStore> log)
{
    readonly ConcurrentDictionary<(string, string), JsonNode?> _yamlCache = new();
    readonly object _fetchGate = new();

    public string MirrorPath => opt.MirrorPath;
    public bool Available => Directory.Exists(Path.Combine(MirrorPath, "refs"));

    public void Fetch()
    {
        lock (_fetchGate)
        {
            var src = Paths.Expand(opt.ContentRepoUrl);
            var auth = HttpAuth(src);
            if (!Available)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(MirrorPath)!);
                Git(null, auth, "clone", "--bare", "--quiet", src, MirrorPath);
            }
            else
            {
                Git(MirrorPath, auth, "fetch", "--quiet", "--prune", src, "+refs/heads/*:refs/heads/*");
            }
        }
    }

    /// <summary>Commit of the class repo's `main` in the mirror (null without a mirror).</summary>
    public string? Head(string reference = "refs/heads/main")
    {
        if (!Available) return null;
        var r = TryGit(MirrorPath, "rev-parse", "--verify", "--quiet", reference + "^{commit}");
        return r?.Trim() is { Length: 40 } s ? s : null;
    }

    public string? Show(string commit, string path) => Available ? TryGit(MirrorPath, "show", $"{commit}:{path}") : null;

    public string? TreeId(string commit, string path)
    {
        if (!Available) return null;
        var r = TryGit(MirrorPath, "rev-parse", "--verify", "--quiet", $"{commit}:{path}");
        return r?.Trim() is { Length: 40 } s ? s : null;
    }

    public List<string> ListDir(string commit, string path)
    {
        if (!Available) return [];
        var r = TryGit(MirrorPath, "ls-tree", "--name-only", commit, path.TrimEnd('/') + "/");
        return r == null ? [] : r.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(p => p[(p.LastIndexOf('/') + 1)..]).ToList();
    }

    public List<string> Branches(string prefix)
    {
        if (!Available) return [];
        var r = TryGit(MirrorPath, "for-each-ref", "--format=%(refname:strip=2)", $"refs/heads/{prefix}");
        return r == null ? [] : r.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    public int CommitCount(string commit, string path)
    {
        var r = TryGit(MirrorPath, "rev-list", "--count", commit, "--", path);
        return int.TryParse(r?.Trim(), out var n) ? n : 0;
    }

    /// <summary>Teacher-owned shared YAML at the mirror head (30 §3), cached per commit.</summary>
    public JsonNode? SharedYaml(string path)
    {
        var head = Head();
        if (head == null) return null;
        return _yamlCache.GetOrAdd((head, path), k =>
        {
            var text = Show(k.Item1, k.Item2);
            try { return text == null ? null : Yaml.ToJson(text); }
            catch (Exception e) { log.LogWarning("yaml {Path}: {Err}", path, e.Message); return null; }
        });
    }

    string? TryGit(string? cwd, params string[] args)
    {
        try { return Git(cwd, args); } catch (GitException) { return null; }
    }

    /// <summary>For the Forgejo class repo (http URL): basic auth with the server's read token, passed to git through
    /// GIT_CONFIG_* environment variables (never on argv, never written to the mirror's config). REQ-0009.</summary>
    Dictionary<string, string>? HttpAuth(string src)
    {
        if (!src.StartsWith("http://", StringComparison.Ordinal) && !src.StartsWith("https://", StringComparison.Ordinal)) return null;
        var token = Paths.ReadSecret(opt.ForgejoTokenFile);
        if (token == null) { log.LogWarning("no Forgejo token ({File}); fetching anonymously", opt.ForgejoTokenFile); return null; }
        var basic = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("tensei-bot:" + token));
        return new() { ["GIT_CONFIG_COUNT"] = "1", ["GIT_CONFIG_KEY_0"] = "http.extraHeader", ["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " + basic };
    }

    static string Git(string? cwd, params string[] args) => Git(cwd, null, args);

    static string Git(string? cwd, Dictionary<string, string>? env, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        if (cwd != null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        var o = outTask.Result;
        if (p.ExitCode != 0) throw new GitException($"git {args[0]} failed ({p.ExitCode}): {err.Trim()}");
        return o;
    }

    public sealed class GitException(string m) : Exception(m);
}
