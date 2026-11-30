using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Tensei.Server.Services;

namespace Tensei.Server.Infra;

public static class Roles
{
    public const string Student = "student";
    public const string Teacher = "teacher";
    public const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;

    public static string? StudentId(this ClaimsPrincipal u) =>
        u.IsInRole(Student) ? u.FindFirstValue(ClaimTypes.NameIdentifier) : null;
}

/// <summary>Client IP for rate limiting: Cloudflare's CF-Connecting-IP is trusted only when the TCP peer is loopback
/// (the tunnel connector runs on this host); otherwise the TCP peer address.</summary>
public static class ClientIp
{
    public static string Of(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if (remote == null || IPAddress.IsLoopback(remote))
        {
            var cf = ctx.Request.Headers["CF-Connecting-IP"].ToString();
            if (IPAddress.TryParse(cf, out var ip)) return ip.ToString();
            return remote?.ToString() ?? "local";
        }
        return remote.ToString();
    }
}

/// <summary>Sliding-window login throttle (40-server §2: 10/min/IP) plus a global ceiling against distributed guessing.</summary>
public sealed class LoginThrottle(IClock clock)
{
    readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _hits = new();

    /// <summary>Records an attempt; false when over the limit (attempt not processed).</summary>
    public bool TryAcquire(string bucket, string ip, int perIp, int global)
    {
        var now = clock.Now;
        return Take($"{bucket}:ip:{ip}", perIp, now) & Take($"{bucket}:global", global, now);
    }

    bool Take(string key, int limit, DateTimeOffset now)
    {
        var q = _hits.GetOrAdd(key, _ => new Queue<DateTimeOffset>());
        lock (q)
        {
            while (q.Count > 0 && now - q.Peek() >= TimeSpan.FromMinutes(1)) q.Dequeue();
            if (q.Count >= limit) return false;
            q.Enqueue(now);
            return true;
        }
    }

    public void Reset() => _hits.Clear();
}

public static class Tokens
{
    public static bool FixedEquals(string? a, string? b)
    {
        if (a == null || b == null) return false;
        var x = Encoding.UTF8.GetBytes(a); var y = Encoding.UTF8.GetBytes(b);
        return x.Length == y.Length && CryptographicOperations.FixedTimeEquals(x, y);
    }

    public static string? Bearer(HttpContext ctx)
    {
        var h = ctx.Request.Headers.Authorization.ToString();
        return h.StartsWith("Bearer ", StringComparison.Ordinal) ? h[7..].Trim() : null;
    }

    public static bool IsCabinet(HttpContext ctx, TenseiOptions o) =>
        Paths.ReadSecret(o.CabinetTokenFile) is { } t && FixedEquals(Bearer(ctx), t);

    public static bool IsSim(HttpContext ctx, TenseiOptions o) =>
        o.DevMode && Paths.ReadSecret(o.SimTokenFile) is { } t && FixedEquals(Bearer(ctx), t);
}

/// <summary>Endpoint filters for the JSON APIs.</summary>
public static class ApiGuards
{
    public static RouteHandlerBuilder RequireCabinet(this RouteHandlerBuilder b) => b.AddEndpointFilter(async (ctx, next) =>
        Tokens.IsCabinet(ctx.HttpContext, ctx.HttpContext.RequestServices.GetRequiredService<TenseiOptions>())
            ? await next(ctx) : Results.StatusCode(401));

    /// <summary>Student cookie + antiforgery header (the JS sends RequestVerificationToken).</summary>
    public static RouteHandlerBuilder RequireStudent(this RouteHandlerBuilder b, bool antiforgery = true) => b.AddEndpointFilter(async (ctx, next) =>
    {
        var http = ctx.HttpContext;
        if (http.User.StudentId() == null) return Results.StatusCode(401);
        if (antiforgery && !await ValidAntiforgery(http)) return Results.StatusCode(400);
        return await next(ctx);
    });

    /// <summary>Teacher cookie (+ antiforgery for unsafe methods) or, in dev mode only, the sim bearer token.</summary>
    public static RouteHandlerBuilder RequireTeacher(this RouteHandlerBuilder b) => b.AddEndpointFilter(async (ctx, next) =>
    {
        var http = ctx.HttpContext;
        var o = http.RequestServices.GetRequiredService<TenseiOptions>();
        if (Tokens.IsSim(http, o)) return await next(ctx);
        if (!http.User.IsInRole(Roles.Teacher)) return Results.StatusCode(401);
        if (!HttpMethods.IsGet(http.Request.Method) && !await ValidAntiforgery(http)) return Results.StatusCode(400);
        return await next(ctx);
    });

    static async Task<bool> ValidAntiforgery(HttpContext http)
    {
        try { await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http); return true; }
        catch (AntiforgeryValidationException) { return false; }
    }
}

/// <summary>Rejects cookies of deactivated students or after a code reset (auth_epoch), on every request.</summary>
public sealed class StudentCookieEvents(StudentService students) : CookieAuthenticationEvents
{
    public override Task ValidatePrincipal(CookieValidatePrincipalContext ctx)
    {
        var p = ctx.Principal;
        if (p?.IsInRole(Roles.Student) == true)
        {
            var id = p.FindFirstValue(ClaimTypes.NameIdentifier);
            var s = id == null ? null : students.Get(id);
            if (s == null || s.Active != 1 || p.FindFirstValue("epoch") != s.AuthEpoch.ToString())
            {
                ctx.RejectPrincipal();
            }
        }
        return Task.CompletedTask;
    }

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> ctx)
    {
        if (ctx.Request.Path.StartsWithSegments("/api")) { ctx.Response.StatusCode = 401; return Task.CompletedTask; }
        var admin = ctx.Request.Path.StartsWithSegments("/admin");
        ctx.Response.Redirect(admin ? "/admin/login" : "/login");
        return Task.CompletedTask;
    }

    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> ctx)
    {
        if (ctx.Request.Path.StartsWithSegments("/api")) { ctx.Response.StatusCode = 403; return Task.CompletedTask; }
        var admin = ctx.Request.Path.StartsWithSegments("/admin");
        ctx.Response.Redirect(admin ? "/admin/login" : "/login");
        return Task.CompletedTask;
    }
}
