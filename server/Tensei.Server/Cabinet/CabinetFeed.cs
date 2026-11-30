using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Game;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Cabinet;

public sealed class AnnouncementService(Db db, IClock clock)
{
    public long Post(string kind, string title, string body, JsonObject? payload, DateTimeOffset? until)
        => db.Q(c => c.ExecuteScalar<long>("""
            INSERT INTO announcements(kind,title,body,payload_json,created_at,show_until) VALUES(@kind,@title,@body,@p,@now,@until);
            SELECT last_insert_rowid();
            """, new { kind, title, body, p = payload?.ToJsonString(), now = Jst.Iso(clock.Now), until = until == null ? null : Jst.Iso(until.Value) }));

    public List<AnnouncementRow> Active() => db.Q(c => c.Query<AnnouncementRow>(
        "SELECT * FROM announcements WHERE show_until IS NULL OR show_until > @now ORDER BY id DESC LIMIT 20", new { now = Jst.Iso(clock.Now) }).ToList());

    public List<AnnouncementRow> Recent(int n = 50) => db.Q(c => c.Query<AnnouncementRow>("SELECT * FROM announcements ORDER BY id DESC LIMIT @n", new { n }).ToList());

    public bool Exists(string kind, string payloadContains) => db.Q(c => c.ExecuteScalar<long>(
        "SELECT COUNT(*) FROM announcements WHERE kind=@kind AND payload_json LIKE @p", new { kind, p = "%" + payloadContains + "%" })) > 0;

    public static JsonObject ToCabinet(AnnouncementRow a) => new()
    {
        ["kind"] = a.Kind, ["title_ja"] = a.Title, ["body_ja"] = a.Body, ["until"] = a.ShowUntil,
    };
}

/// <summary>Builds the server→Unity messages of I5 from the current state (40-server §12.1).</summary>
public sealed class CabinetFeed(GameService game, StageProvider stages, Catalog catalog, StudentService students, ShopService shop,
    AnnouncementService ann, CabinetHub hub, TenseiOptions opt, IServiceProvider sp, Tensei.Server.Avatars.AvatarStore avatars)
{
    public const string ServerVersion = "1.0.0";
    public int FidWhite { get; set; } = 128;

    public JsonObject HelloAck() => new()
    {
        ["server_version"] = ServerVersion,
        ["library_hash"] = sp.GetRequiredService<Engine.IWaveEngine>().LibraryHash,
        ["fid_white"] = FidWhite, ["scan_bg"] = 16, ["board_px"] = 2160,
    };

    public JsonObject Roster()
    {
        var units = new JsonArray();
        var shopItems = catalog.ShopItems().ToDictionary(i => i.AuthorId);
        foreach (var s in students.All(activeOnly: true))
        {
            var u = catalog.FieldedUnit(s.Id);
            var preview = (u.Yaml["skill"]?["preview"] as JsonObject)?.DeepClone() ?? new JsonObject { ["shape"] = "none" };
            var equipped = new JsonArray();
            foreach (var (_, itemId) in shop.Equipment(s.Id).OrderBy(e => e.Key))
                if (shopItems.TryGetValue(itemId, out var it))
                    equipped.Add(new JsonObject { ["id"] = itemId, ["name"] = it.Item.Name, ["author"] = DisplayOf(itemId) });
            units.Add(new JsonObject
            {
                ["id"] = s.Id, ["display_name"] = StudentService.DisplayName(s, u.Name), ["unit_name"] = u.Name,
                ["marker_id"] = s.MarkerId, ["skill_name"] = u.SkillName, ["preview"] = preview,
                // spec 1.5 / REQ-0014: a VRM only with consent and a licence that allows class display, else the stand-in
                ["avatar_url"] = avatars.CabinetAllowed(s) ? $"/api/cabinet/avatars/{s.Id}.vrm" : null, ["face_url"] = $"/api/cabinet/faces/{s.Id}.png",
                ["equipped"] = equipped,
            });
        }
        return new JsonObject { ["units"] = units };
    }

    string DisplayOf(string sid)
    {
        var s = students.Get(sid);
        return s == null ? sid : StudentService.DisplayName(s, catalog.FieldedUnit(sid).Name);
    }

    public JsonObject? BoardMap()
    {
        var g = game.Get();
        var stageId = g.CurrentStage ?? "1-1";
        var st = stages.Load(g.Season ?? opt.Season, stageId);
        if (st == null) return null;
        var next = game.NextWaveAt();
        return new JsonObject
        {
            ["stage"] = st.Public(), ["next_wave_at"] = next == null ? null : Jst.Iso(next.Value),
            ["attempt"] = game.Attempt(g), ["consecutive_losses"] = g.ConsecutiveLosses, ["game_state"] = game.State(g),
        };
    }

    public async Task SendStateAsync(CancellationToken ct)
    {
        await hub.SendAsync("roster", Roster(), ct);
        if (BoardMap() is { } bm) await hub.SendAsync("board_map", bm, ct);
        foreach (var a in ann.Active().Take(3)) await hub.SendAsync("announce", AnnouncementService.ToCabinet(a), ct);
        foreach (var extra in sp.GetServices<ICabinetStateContributor>()) await extra.SendStateAsync(hub, ct);
    }
}

/// <summary>Other features (voting) add their live state on (re)connect.</summary>
public interface ICabinetStateContributor
{
    Task SendStateAsync(CabinetHub hub, CancellationToken ct);
}
