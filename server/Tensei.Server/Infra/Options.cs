namespace Tensei.Server.Infra;

/// <summary>`Tensei:` configuration section (40-server §1). Paths may start with `~/`.</summary>
public sealed class TenseiOptions
{
    public string StateDir { get; set; } = "~/class_tensei_state/server";
    public string PrivateRepoPath { get; set; } = "~/class_tensei_state/private";
    public string ContentRepoUrl { get; set; } = "http://127.0.0.1:8940/class/tensei.git";
    public string? ContentMirror { get; set; }
    public string ForgejoApiUrl { get; set; } = "http://127.0.0.1:8940/api/v1";
    public string ForgejoTokenFile { get; set; } = "~/secrets/class_tensei/forgejo_server_token";
    public string ForgejoWebhookSecretFile { get; set; } = "~/secrets/class_tensei/forgejo_webhook_secret";
    public string CabinetTokenFile { get; set; } = "~/secrets/class_tensei/cabinet_token";
    /// <summary>Dev only: bearer token for /api/admin/* automation (semester simulation).</summary>
    public string SimTokenFile { get; set; } = "~/secrets/class_tensei/sim_token";
    public string VisionUrl { get; set; } = "http://127.0.0.1:8931";
    public string PublicBaseUrl { get; set; } = "http://127.0.0.1:8920";
    /// <summary>Dev mode enables the fake clock endpoint and the sim token. Never true in production.</summary>
    public bool DevMode { get; set; }
    /// <summary>Dev only (ignored unless DevMode): playback speed sent in `wave_play.speed`; the playback timeout scales
    /// with it. Lets the semester simulation run the real Unity player faster than real time (REQ-0012).</summary>
    public double DevWaveSpeed { get; set; } = 1.0;
    public double WaveSpeed => DevMode && DevWaveSpeed is > 0 and <= 64 ? DevWaveSpeed : 1.0;
    /// <summary>Run the 1 s scheduler loop (off in tests that drive DayRunner directly).</summary>
    public bool SchedulerEnabled { get; set; } = true;
    /// <summary>Season folder under private/stages.</summary>
    public string Season { get; set; } = "s1";
    /// <summary>Login rate limits (per client IP and global, per minute).</summary>
    public int LoginPerIpPerMinute { get; set; } = 10;
    public int LoginGlobalPerMinute { get; set; } = 60;
    public int TeacherLoginPerIpPerMinute { get; set; } = 5;

    /// <summary>Student test runs (untrusted Lua) run in a child process with a GC heap limit and a wall-clock kill.</summary>
    public int TestRunTimeoutS { get; set; } = 60;
    public int TestRunHeapLimitMb { get; set; } = 512;

    /// <summary>REQ-0018 character prism print jobs (/admin/prism): the CLI, the renderer (unity | placeholder), the Unity
    /// player (null = the CLI default builds/unity-latest), the render cache, and the limits of the job's own scope.</summary>
    public string PrismTool { get; set; } = "~/class_tensei/tools/prism/prism.sh";
    public string PrismRenderer { get; set; } = "unity";
    public string? PrismPlayer { get; set; }
    public string PrismCacheDir { get; set; } = "~/class_tensei_state/cache/prism";
    public bool PrismUseSystemdScope { get; set; } = true;
    public int PrismTimeoutS { get; set; } = 3600;
    public string PrismMemoryMax { get; set; } = "6G";
    public string PrismCpuQuota { get; set; } = "300%";

    public string StatePath => Paths.Expand(StateDir);
    public string PrivatePath => Paths.Expand(PrivateRepoPath);
    public string MirrorPath => Paths.Expand(ContentMirror ?? Path.Combine(StatePath, "content-mirror"));
}

public static class Paths
{
    public static string Expand(string p)
    {
        if (p == "~") return Home;
        if (p.StartsWith("~/", StringComparison.Ordinal)) return Path.Combine(Home, p[2..]);
        return p;
    }

    static string Home => Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } h
        ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Reads a one-line secret file; null when absent. Never logs the value.</summary>
    public static string? ReadSecret(string file)
    {
        var f = Expand(file);
        if (!File.Exists(f)) return null;
        var s = File.ReadAllText(f).Trim();
        return s.Length == 0 ? null : s;
    }
}
