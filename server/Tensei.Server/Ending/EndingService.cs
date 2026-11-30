using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Game;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Ending;

/// <summary>End-roll statistics (spec 3.10, 4.7 「Git とログから集計」; 40-server §14). Cached once the game is cleared.</summary>
public sealed class EndingService(Db db, GameService game, StageProvider stages, StudentService students, Catalog catalog, ContentStore content,
    TeacherService teacher, TenseiOptions opt, IHttpClientFactory http, ILogger<EndingService> log, Tensei.Server.Avatars.AvatarStore avatars)
{
    JsonObject? _cache;

    public async Task<JsonObject> BuildAsync(CancellationToken ct = default)
    {
        var g = game.Get();
        if (g.Cleared && _cache != null) return _cache;
        var waves = db.Q(c => c.Query<WaveRow>("SELECT * FROM waves WHERE published_at IS NOT NULL ORDER BY id").ToList());
        var days = db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM days WHERE status='published'"));
        string Name(string? id) => id != null && students.Get(id) is { } s ? StudentService.DisplayName(s, catalog.FieldedUnit(id).Name) : "";
        var stageList = new JsonArray();
        foreach (var id in StageProvider.Order)
        {
            var on = waves.Where(w => w.StageId == id).ToList();
            if (on.Count == 0) continue;
            var win = on.FirstOrDefault(w => w.Outcome == "win");
            stageList.Add(new JsonObject
            {
                ["id"] = id, ["name"] = stages.Load(g.Season ?? opt.Season, id)?.Name ?? id, ["attempts"] = on.Count, ["cleared_at"] = win?.PublishedAt,
                ["mvp"] = win?.MvpId is { } m ? new JsonObject { ["id"] = m, ["display_name"] = Name(m) } : null,
            });
        }
        // MVP wave (proposed): the winning wave with the lowest final temple HP; ties → later stage, then later date; last 30 s
        var mvpWave = waves.Where(w => w.Outcome == "win")
            .OrderBy(w => w.TempleHp).ThenByDescending(w => Array.IndexOf(StageProvider.Order, w.StageId)).ThenByDescending(w => w.Date).ThenByDescending(w => w.Id)
            .FirstOrDefault();
        var popular = db.Q(c => c.Query<(string ItemId, long N)>("SELECT item_id, COUNT(*) n FROM inventory GROUP BY item_id ORDER BY n DESC, item_id LIMIT 5").ToList());
        var shop = catalog.ShopItems().ToDictionary(i => i.AuthorId);
        var head = content.Head();
        var prs = await LibraryPrsAsync(ct);
        var mvpCounts = waves.Where(w => w.MvpId != null).GroupBy(w => w.MvpId!).ToDictionary(x => x.Key, x => x.Count());
        var studs = new JsonArray();
        var credits = new JsonArray();
        foreach (var s in students.All(activeOnly: true))
        {
            if (avatars.Credit(s, StudentService.DisplayName(s, catalog.FieldedUnit(s.Id).Name)) is { } credit) credits.Add(credit);
            var item = catalog.Approved(s.Id, "item");
            studs.Add(new JsonObject
            {
                ["id"] = s.Id, ["display_name"] = StudentService.DisplayName(s, catalog.FieldedUnit(s.Id).Name), ["unit_name"] = catalog.FieldedUnit(s.Id).Name,
                ["item_name"] = item?.Name, ["commits"] = head == null ? 0 : content.CommitCount(head, $"content/students/{s.Id}/"),
                ["library_prs"] = prs.GetValueOrDefault(s.Id), ["mvp_count"] = mvpCounts.GetValueOrDefault(s.Id),
                ["seat"] = s.SeatLabel == null && s.SeatX == null ? null : new JsonObject { ["label"] = s.SeatLabel, ["x"] = s.SeatX, ["y"] = s.SeatY },
            });
        }
        var json = new JsonObject
        {
            ["cleared_at"] = g.ClearedAt, ["school_days"] = days, ["waves"] = waves.Count,
            ["wins"] = waves.Count(w => w.Outcome == "win"), ["losses"] = waves.Count(w => w.Outcome == "loss"), ["stages"] = stageList,
            ["mvp_wave"] = mvpWave == null ? null : new JsonObject
            {
                ["wave_id"] = mvpWave.Id, ["stage_id"] = mvpWave.StageId, ["temple_hp"] = mvpWave.TempleHp,
                ["highlight_from_tick"] = Math.Max(0, mvpWave.EndTick - 600),
            },
            ["popular_items"] = new JsonArray(popular.Select(p => (JsonNode)new JsonObject
            {
                ["id"] = p.ItemId, ["name"] = shop.TryGetValue(p.ItemId, out var it) ? it.Item.Name : p.ItemId, ["author"] = Name(p.ItemId), ["purchases"] = (int)p.N,
            }).ToArray()),
            ["students"] = studs, ["avatar_credits"] = credits, ["teacher"] = teacher.DisplayName,
        };
        if (g.Cleared) _cache = json;
        return json;
    }

    /// <summary>Merged PRs touching core/Tensei.Library/Extensions/&lt;id&gt;/ per student (Forgejo API). Empty without a token.</summary>
    async Task<Dictionary<string, int>> LibraryPrsAsync(CancellationToken ct)
    {
        var result = new Dictionary<string, int>();
        var token = Paths.ReadSecret(opt.ForgejoTokenFile);
        if (token == null) return result;
        try
        {
            var c = http.CreateClient("forgejo");
            c.BaseAddress = new Uri(opt.ForgejoApiUrl.TrimEnd('/') + "/");
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", token);
            c.Timeout = TimeSpan.FromSeconds(10);
            for (var page = 1; page <= 20; page++)
            {
                var prs = await c.GetFromJsonAsync<JsonArray>($"repos/class/tensei/pulls?state=closed&limit=50&page={page}", ct);
                if (prs == null || prs.Count == 0) break;
                foreach (var pr in prs)
                {
                    if (pr?["merged"]?.GetValue<bool>() != true) continue;
                    var labels = (pr["labels"] as JsonArray ?? []).Select(l => l?["name"]?.GetValue<string>()).ToList();
                    var login = pr["user"]?["login"]?.GetValue<string>();
                    if (login != null && labels.Contains("library")) result[login] = result.GetValueOrDefault(login) + 1;
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            log.LogInformation("ending: Forgejo unavailable ({Err})", e.GetType().Name);
        }
        return result;
    }
}
