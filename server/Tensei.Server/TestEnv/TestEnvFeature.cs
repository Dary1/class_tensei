using System.Text.Json.Nodes;
using Tensei.Server.Infra;
using Tensei.Server.TestEnv;

namespace Tensei.Server;

public static partial class Features
{
    static partial void AddTestEnv(IServiceCollection s)
    {
        s.AddSingleton<TestEnvService>();
        s.AddHostedService(sp => sp.GetRequiredService<TestEnvService>());
    }

    static partial void MapTestEnv(WebApplication app)
    {
        app.MapPost("/api/test/runs", async (HttpContext ctx, TestEnvService t) =>
        {
            JsonObject? b;
            try { b = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject; } catch (System.Text.Json.JsonException) { b = null; }
            if (b == null) return Results.Json(new { ok = false, message = "リクエストが正しくありません" }, statusCode: 400);
            try
            {
                var allies = (b["allies"] as JsonArray ?? []).Select(x => x!.GetValue<string>()).ToList();
                var at = (b["allies_at"] as JsonArray ?? []).Select(x => (x!["x"]!.GetValue<double>(), x["y"]!.GetValue<double>())).ToList();
                var req = new TestRequest(b["source"]?.GetValue<string>() ?? "", b["ref"]?.GetValue<string>(), b["map"]?.GetValue<string>() ?? "",
                    b["wave"]?.GetValue<string>() ?? "", b["me"]?["x"]?.GetValue<double>() ?? -1, b["me"]?["y"]?.GetValue<double>() ?? -1,
                    ((b["me"]?["facing"]?.GetValue<int>() ?? 0) % 360 + 360) % 360,
                    (b["items"] as JsonArray ?? []).Select(x => x!.GetValue<string>()).ToList(), allies, at);
                var id = t.Enqueue(ctx.User.StudentId()!, req, b["kind"]?.GetValue<string>() == "tests" ? "tests" : "wave");
                return Results.Json(new { ok = true, id });
            }
            catch (TestEnvException e) { return Results.Json(new { ok = false, message = e.Message }, statusCode: 409); }
            catch (Exception e) when (e is InvalidOperationException or FormatException or NullReferenceException) { return Results.Json(new { ok = false, message = "リクエストが正しくありません" }, statusCode: 400); }
        }).RequireStudent();

        app.MapGet("/api/test/runs/{id:long}", (long id, HttpContext ctx, TestEnvService t) =>
        {
            var r = t.Run(id, ctx.User.StudentId()!);
            return r == null ? Results.NotFound() : Results.Json(new { r.Id, r.Status, r.Error });
        }).RequireStudent(antiforgery: false);

        app.MapGet("/api/test/runs/{id:long}/frames", (long id, HttpContext ctx, TestEnvService t) =>
        {
            var r = t.Run(id, ctx.User.StudentId()!);
            var f = r == null ? null : t.ResultFile(r, "frames.json.gz");
            if (f == null) return Results.NotFound();
            ctx.Response.Headers.ContentEncoding = "gzip";
            return Results.File(f, "application/json");
        }).RequireStudent(antiforgery: false);
    }
}
