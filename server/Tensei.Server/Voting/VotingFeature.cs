using System.Text.Json.Nodes;
using Tensei.Server.Cabinet;
using Tensei.Server.Game;
using Tensei.Server.Infra;
using Tensei.Server.Services;
using Tensei.Server.Voting;

namespace Tensei.Server;

public static partial class Features
{
    static partial void AddVoting(IServiceCollection s)
    {
        s.AddSingleton<VoteService>();
        s.AddSingleton<VoteFeatureState>();
        s.AddSingleton<IHomeBanner>(sp => sp.GetRequiredService<VoteFeatureState>());
        s.AddSingleton<IBusyState>(sp => sp.GetRequiredService<VoteFeatureState>());
        s.AddSingleton<ICabinetStateContributor>(sp => sp.GetRequiredService<VoteFeatureState>());
        AddTestEnv(s);
        AddEnding(s);
    }

    static partial void AddTestEnv(IServiceCollection s);
    static partial void AddEnding(IServiceCollection s);
    static partial void MapTestEnv(WebApplication app);
    static partial void MapEnding(WebApplication app);

    static partial void MapVoting(WebApplication app)
    {
        // ---- students (40-server §6.2, polled every 2 s by /vote) ----
        app.MapGet("/api/vote/state", (HttpContext ctx, VoteService v, Catalog catalog, StudentService students) =>
        {
            var me = ctx.User.StudentId()!;
            var s = v.ActiveSession();
            if (s == null) return Results.Json(new JsonObject { ["session"] = null });
            var items = v.Items(s.Id);
            var measures = items.Select(i => i.Measure).Distinct().ToList();
            var cal = new JsonArray();
            foreach (var m in measures)
            {
                if (!v.CalibrationAvailable(m)) continue;
                var done = v.Calibration(s.Id, me, m);
                cal.Add(new JsonObject
                {
                    ["measure"] = m, ["measure_ja"] = VoteService.MeasureJa(m),
                    ["cards"] = new JsonArray(new[] { "low", "mid", "high" }.Select(a => (JsonNode)new JsonObject
                    {
                        ["anchor"] = a, ["html"] = catalog.RenderCardHtml(v.ReferenceCard(m, a)!, "先生"),
                        ["level"] = done.TryGetValue(a, out var lv) ? lv : null,
                    }).ToArray()),
                });
            }
            var open = v.OpenItem();
            JsonObject? item = null;
            if (open != null && open.SessionId == s.Id) item = ItemJson(v, catalog, students, open, me);
            var list = new JsonArray(items.Select(i => (JsonNode)new JsonObject
            {
                ["id"] = i.Id, ["subject"] = Display(students, catalog, i.SubjectId), ["measure_ja"] = VoteService.MeasureJa(i.Measure), ["status"] = i.Status,
                ["result_level"] = i.Status == "closed" ? i.ResultLevel : null, ["result_approved"] = i.Status == "closed" ? i.ResultApproved : null,
                ["mine"] = i.SubjectId == me,
            }).ToArray());
            return Results.Json(new JsonObject
            {
                ["session"] = new JsonObject { ["id"] = s.Id, ["kind"] = s.Kind, ["kind_ja"] = VoteService.KindJa[s.Kind], ["title"] = s.Title, ["provisional"] = s.Provisional == 1 },
                ["calibration"] = cal, ["item"] = item, ["items"] = list,
            });
        }).RequireStudent(antiforgery: false);

        app.MapPost("/api/vote/calibration", async (HttpContext ctx, VoteService v) =>
        {
            var b = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject;
            try
            {
                v.SetCalibration(b?["session_id"]?.GetValue<long>() ?? 0, ctx.User.StudentId()!, b?["measure"]?.GetValue<string>() ?? "",
                    b?["anchor"]?.GetValue<string>() ?? "", b?["level"]?.GetValue<int>() ?? 0);
                return Results.Json(new { ok = true });
            }
            catch (VoteException e) { return Results.Json(new { ok = false, message = e.Message }, statusCode: 409); }
        }).RequireStudent();

        app.MapPost("/api/vote/{itemId:long}", async (long itemId, HttpContext ctx, VoteService v) =>
        {
            JsonObject? b;
            try { b = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject; } catch (System.Text.Json.JsonException) { b = null; }
            var level = b?["level"] is JsonValue lv && lv.TryGetValue<int>(out var l) ? l : 0;
            bool? approve = b?["approve"] is JsonValue av && av.TryGetValue<bool>(out var a) ? a : null;
            try { await v.CastAsync(ctx.User.StudentId()!, itemId, level, approve); return Results.Json(new { ok = true, message = "投票しました（締め切りまで変更できます）" }); }
            catch (VoteException e) { return Results.Json(new { ok = false, message = e.Message }, statusCode: 409); }
        }).RequireStudent();

        // ---- teacher automation (40-server §13) ----
        var adm = app.MapGroup("/api/admin/sessions");
        adm.MapPost("", async (HttpContext ctx, VoteService v) =>
        {
            var b = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject;
            try { return Results.Json(new { id = v.CreateSession(b?["kind"]?.GetValue<string>() ?? "", b?["title"]?.GetValue<string>(), Who(ctx)) }); }
            catch (VoteException e) { return Results.Json(new { message = e.Message }, statusCode: 409); }
        }).RequireTeacher();
        adm.MapGet("/{id:long}", (long id, VoteService v) =>
            v.Session(id) is { } s ? Results.Json(new { session = s, items = v.Items(id).Select(i => new { item = i, tally = v.Tally(i) }) }) : Results.NotFound()).RequireTeacher();
        adm.MapPost("/{id:long}/items/{itemId:long}/{action}", async (long id, long itemId, string action, HttpContext ctx, VoteService v) =>
        {
            if (v.Item(itemId)?.SessionId != id) return Results.NotFound();
            try
            {
                switch (action)
                {
                    case "open": await v.OpenAsync(itemId, Who(ctx)); break;
                    case "close": await v.CloseAsync(itemId, Who(ctx)); break;
                    case "revote": await v.RevoteAsync(itemId, Who(ctx)); break;
                    default: return Results.NotFound();
                }
                return Results.Json(new { item = v.Item(itemId) });
            }
            catch (VoteException e) { return Results.Json(new { message = e.Message }, statusCode: 409); }
        }).RequireTeacher();
        adm.MapPost("/{id:long}/apply", async (long id, HttpContext ctx, VoteService v) =>
        {
            try { return Results.Json(new { message = await v.ApplyAsync(id, Who(ctx)) }); }
            catch (VoteException e) { return Results.Json(new { message = e.Message }, statusCode: 409); }
        }).RequireTeacher();

        MapTestEnv(app);
        MapEnding(app);
    }

    static string Who(HttpContext h) => h.User.IsInRole(Roles.Teacher) ? "teacher" : "sim";

    static string Display(StudentService students, Catalog catalog, string sid) =>
        students.Get(sid) is { } st ? StudentService.DisplayName(st, catalog.FieldedUnit(sid).Name) : sid;

    static JsonObject ItemJson(VoteService v, Catalog catalog, StudentService students, VoteItemRow it, string me)
    {
        var spec = it.RevisionId is { } r ? catalog.Revision(r) : null;
        var name = Display(students, catalog, it.SubjectId);
        var mine = v.MyVote(me, it);
        var t = v.Tally(it);
        return new JsonObject
        {
            ["id"] = it.Id, ["subject"] = name, ["measure"] = it.Measure, ["measure_ja"] = VoteService.MeasureJa(it.Measure),
            ["card_html"] = spec == null ? "" : catalog.RenderCardHtml(spec, name), ["needs_approval"] = it.NeedsApproval == 1,
            ["round"] = it.Round, ["is_author"] = it.SubjectId == me,
            ["my_level"] = mine?.Level, ["my_approve"] = mine?.Approve, ["votes_cast"] = t.Count, ["eligible"] = v.Eligible(it),
        };
    }
}
