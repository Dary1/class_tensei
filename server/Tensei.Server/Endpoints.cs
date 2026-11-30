using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Cabinet;
using Tensei.Server.Data;
using Tensei.Server.Engine;
using Tensei.Server.Game;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server;

/// <summary>Non-page endpoints (40-server §12, §13).</summary>
public static class Endpoints
{
    static string Actor(HttpContext h) => h.User.IsInRole(Roles.Teacher) ? "teacher" : "sim";

    public static void Map(WebApplication app)
    {
        app.MapGet("/healthz", (Db db, IWaveEngine engine, CabinetHub hub) =>
        {
            db.Q(c => c.ExecuteScalar<long>("SELECT 1"));
            return Results.Json(new { ok = true, engine = engine.Name, cabinet = hub.Connected });
        });

        // ---- cabinet (I5) ----
        app.Map("/ws/cabinet", async (HttpContext ctx, CabinetHub hub, TenseiOptions o) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) return Results.StatusCode(400);
            if (!Tokens.IsCabinet(ctx, o)) return Results.StatusCode(401);
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await hub.RunAsync(ws, ctx.RequestAborted);
            return Results.Empty;
        });
        var cab = app.MapGroup("/api/cabinet");
        cab.MapGet("/waves/{id:long}/bundle", (long id, DayRunner r) => WaveFile(r, id, "bundle.json", "application/json")).RequireCabinet();
        cab.MapGet("/waves/{id:long}/frames", (long id, DayRunner r) => WaveFile(r, id, "frames.json.gz", "application/gzip")).RequireCabinet();
        cab.MapGet("/waves/{id:long}/checkpoints", (long id, DayRunner r) =>
        {
            var f = Path.Combine(r.WavesDir, id.ToString(), "result.json");
            if (!File.Exists(f)) return Results.NotFound();
            var res = JsonNode.Parse(File.ReadAllText(f))!;
            return Results.Text((res["checkpoints"] ?? new JsonArray()).ToJsonString(), "application/json");
        }).RequireCabinet();
        cab.MapGet("/roster", (CabinetFeed feed) => Results.Text(feed.Roster().ToJsonString(), "application/json")).RequireCabinet();
        cab.MapGet("/avatars/{file}", (string file, TenseiOptions o, StudentService st, Tensei.Server.Avatars.AvatarStore av) =>
        {
            // defence in depth: the file is served only while consent + licence allow class display (REQ-0014)
            var s = file.EndsWith(".vrm", StringComparison.Ordinal) ? st.Get(file[..^4]) : null;
            return s != null && av.CabinetAllowed(s) ? StateFile(o, "avatars", file, ".vrm", "model/gltf-binary") : Results.NotFound();
        }).RequireCabinet();
        cab.MapGet("/faces/{file}", (string file, TenseiOptions o) => StateFile(o, "faces", file, ".png", "image/png")).RequireCabinet();
        cab.MapGet("/voice/king/{file}", (string file, TenseiOptions o) => StateFile(o, Path.Combine("voice", "king"), file, ".wav", "audio/wav")).RequireCabinet();
        cab.MapGet("/voice/{file}", (string file, TenseiOptions o) => StateFile(o, "voice", file, ".wav", "audio/wav")).RequireCabinet();
        cab.MapGet("/photos/classroom.jpg", (TenseiOptions o) => StateFile(o, "photos", "classroom.jpg", ".jpg", "image/jpeg")).RequireCabinet();

        // ---- content ingest (40-server §11) ----
        app.MapPost("/api/hooks/forgejo", async (HttpContext ctx, TenseiOptions o, IngestService ingest) =>
        {
            var secret = Paths.ReadSecret(o.ForgejoWebhookSecretFile);
            if (secret == null) return Results.StatusCode(503);
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            if (ms.Length > 5_000_000) return Results.StatusCode(413);
            var body = ms.ToArray();
            var sig = ctx.Request.Headers["X-Forgejo-Signature"].ToString();
            if (sig.Length == 0) sig = ctx.Request.Headers["X-Gitea-Signature"].ToString();
            var expect = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant();
            if (!Tokens.FixedEquals(sig.ToLowerInvariant(), expect)) return Results.StatusCode(401);
            var json = JsonNode.Parse(body);
            if (json?["ref"]?.GetValue<string>() != "refs/heads/main") return Results.Json(new { ignored = true });
            var r = await ingest.RunAsync("forgejo");
            return Results.Json(new { r.Commit, r.Added, r.Invalid });
        });

        // ---- student APIs ----
        app.MapPost("/api/preview", (HttpContext ctx, DayRunner r) =>
        {
            var err = r.StartAdHocScan("preview", ctx.User.StudentId()!);
            return err == null ? Results.Json(new { ok = true, message = "盤を見てください。射程とスキルの範囲が60秒表示されます" })
                               : Results.Json(new { ok = false, message = err }, statusCode: 409);
        }).RequireStudent();

        // ---- admin automation API (teacher cookie, or the sim token in dev mode) ----
        var adm = app.MapGroup("/api/admin");
        adm.MapPost("/ingest", async (HttpContext ctx, IngestService ingest) =>
        {
            var r = await ingest.RunAsync(Actor(ctx));
            return Results.Json(new { r.Commit, r.Added, r.Invalid, r.Messages });
        }).RequireTeacher();
        adm.MapPost("/game/{action}", async (string action, HttpContext ctx, AdminActions a) =>
        {
            var who = Actor(ctx);
            var msg = action switch
            {
                "start" => await a.StartGameAsync(who),
                "scan" => a.ScanNow(who),
                "wave" => await a.RunNowAsync(who),
                "skip" => await a.SkipAsync(who),
                "pause" => a.SetPaused(true, who),
                "resume" => a.SetPaused(false, who),
                "retry" => await a.RetryAsync(who),
                "force" => await a.ForceRunAsync(who),
                "opening" => await a.PlayOpeningAsync(who),
                "ending" => await a.PlayEndingAsync(who),
                _ => null,
            };
            return msg == null ? Results.NotFound() : Results.Json(new { message = msg });
        }).RequireTeacher();
        adm.MapPost("/step", async (DayRunner r) => { await r.StepAsync(); return Results.Json(new { ok = true }); }).RequireTeacher();
        adm.MapGet("/state", (GameService g, DayRunner r, CabinetHub hub) =>
        {
            var gr = g.Get();
            var d = g.Today();
            return Results.Json(new { game = gr, state = g.State(gr), today = d, cabinet = hub.Connected,
                cinematics = new { opening_done = hub.Done("opening_done"), ending_done = hub.Done("ending_done") } });
        }).RequireTeacher();
        adm.MapPost("/clock", async (HttpContext ctx, TenseiOptions o, SwitchableClock clock) =>
        {
            if (!o.DevMode) return Results.NotFound();
            var body = await JsonNode.ParseAsync(ctx.Request.Body);
            if (body?["reset"]?.GetValue<bool>() == true) clock.Reset();
            else if (body?["set"]?.GetValue<string>() is { } t) clock.SetFake(DateTimeOffset.Parse(t, System.Globalization.CultureInfo.InvariantCulture));
            else if (body?["advance_s"]?.GetValue<double>() is { } s) clock.Advance(TimeSpan.FromSeconds(s));
            return Results.Json(new { now = Jst.Iso(clock.Now), fake = clock.IsFake });
        }).RequireTeacher();
        // Dev only (40-server §12.4): forward an autotest request to a player started with --tensei-autotest and return its
        // reply, so the semester simulation can screenshot the real cabinet (REQ-0012).
        adm.MapPost("/cabinet/autotest", async (HttpContext ctx, TenseiOptions o, CabinetHub hub) =>
        {
            if (!o.DevMode) return Results.NotFound();
            var body = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject;
            var type = body?["type"]?.GetValue<string>();
            if (type is not ("autotest_capture" or "autotest_state" or "autotest_quit")) return Results.BadRequest();
            var data = body!["data"]?.DeepClone() as JsonObject ?? new JsonObject();
            if (type == "autotest_quit") { await hub.SendAsync(type, data); return Results.Json(new { sent = true }); }
            if (!hub.Connected) return Results.StatusCode(503);
            var r = await hub.AutotestAsync(type, data, TimeSpan.FromSeconds(30), ctx.RequestAborted);
            return r == null ? Results.StatusCode(504) : Results.Text(r.ToJsonString(), "application/json");
        }).RequireTeacher();

        Features.MapFeatureEndpoints(app);
        Prism.PrismEndpoints.Map(app);
    }

    static IResult WaveFile(DayRunner r, long id, string name, string type)
    {
        var f = Path.Combine(r.WavesDir, id.ToString(), name);
        return File.Exists(f) ? Results.File(f, type) : Results.NotFound();
    }

    static IResult StateFile(TenseiOptions o, string sub, string file, string ext, string type)
    {
        if (!file.EndsWith(ext, StringComparison.Ordinal)) return Results.NotFound();
        var stem = file[..^ext.Length];
        if (stem != "classroom" && !StudentService.IdRe.IsMatch(stem) && !System.Text.RegularExpressions.Regex.IsMatch(stem, "^[a-z0-9_]{1,40}$")) return Results.NotFound();
        var f = Path.Combine(o.StatePath, sub, file);
        return File.Exists(f) ? Results.File(f, type) : Results.NotFound();
    }
}
