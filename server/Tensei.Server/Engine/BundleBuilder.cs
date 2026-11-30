using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Services;

namespace Tensei.Server.Engine;

public sealed record Placement(string Unit, long X, long Y, int Facing)
{
    /// <summary>10-game-rules §1: lu = RoundHalfAwayFromZero(px × 25 / 3); facing = heading rounded half-away, mod 360.</summary>
    public static Placement FromScan(string unit, double xPx, double yPx, double headingDeg) =>
        new(unit, Tensei.Core.Units.PxToLu(xPx), Tensei.Core.Units.PxToLu(yPx),   // the core's single float boundary (10-game-rules §1, §21)
            ((int)Math.Round(headingDeg, MidpointRounding.AwayFromZero) % 360 + 360) % 360);

    public JsonObject Json() => new() { ["unit"] = Unit, ["x"] = X, ["y"] = Y, ["facing"] = Facing };
}

public sealed class BundleException(string m) : Exception(m);

/// <summary>Builds sim bundles (30-content-format §7). Production bundles carry hidden cooldown ticks and are only
/// ever stored on disk and served to the cabinet token.</summary>
public sealed class BundleBuilder(Db db, Catalog catalog, RulesProvider rules, IWaveEngine engine, StudentService students, ContentStore content)
{
    public JsonObject BuildProd(long waveId, StageFile stage, IReadOnlyList<Placement> placements)
    {
        var table = rules.CooldownSeconds() ?? throw new BundleException("private/balance/cooldown_seconds.yaml がありません");
        return Build("prod", waveId, stage.Json, placements, null, lvl => Ticks(table[lvl - 1]));
    }

    /// <summary>Test bundle (40-server §9): flat public test cooldown for every level, `content/test` stage only.</summary>
    public JsonObject BuildTest(long runId, JsonObject testStage, IReadOnlyList<Placement> placements, IReadOnlyList<JsonObject> unitSpecs, IReadOnlyList<JsonObject> itemSpecs)
    {
        var b = Header("test", runId);
        b["stage"] = testStage.DeepClone();
        b["units"] = new JsonArray(unitSpecs.OrderBy(u => u["id"]!.GetValue<string>(), StringComparer.Ordinal).Select(u => (JsonNode)u.DeepClone()).ToArray());
        b["items"] = new JsonArray(itemSpecs.OrderBy(u => u["id"]!.GetValue<string>(), StringComparer.Ordinal).Select(u => (JsonNode)u.DeepClone()).ToArray());
        b["placements"] = new JsonArray(placements.OrderBy(p => p.Unit, StringComparer.Ordinal).Select(p => (JsonNode)p.Json()).ToArray());
        return b;
    }

    public static int Ticks(double seconds) => Math.Max(1, (int)Math.Round(seconds * 20, MidpointRounding.AwayFromZero));

    JsonObject Header(string mode, long id)
    {
        var b = new JsonObject
        {
            ["bundle_version"] = 1, ["library_api"] = 1, ["library_hash"] = engine.LibraryHash, ["core_commit"] = engine.CoreCommit,
            ["mode"] = mode, ["wave_id"] = id, ["rules"] = rules.SimRules(),
        };
        if (content.Head() is { } h) b["content_commit"] = h;   // additive: shared content commit used (40-server §11)
        return b;
    }

    JsonObject Build(string mode, long waveId, JsonObject stageJson, IReadOnlyList<Placement> placements, string? _, Func<int, int> cooldownTicks)
    {
        var b = Header(mode, waveId);
        b["stage"] = stageJson.DeepClone();
        var all = students.All(activeOnly: true).OrderBy(s => s.Id, StringComparer.Ordinal).ToList();
        var equip = db.Q(c => c.Query<(string Sid, long Slot, string ItemId)>("SELECT student_id, slot, item_id FROM equipment ORDER BY student_id, slot").ToList());
        var shop = catalog.ShopItems().ToDictionary(i => i.AuthorId);
        var units = new JsonArray();
        var usedItems = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var s in all)
        {
            var unit = catalog.FieldedUnit(s.Id);
            var eq = equip.Where(e => e.Sid == s.Id && shop.ContainsKey(e.ItemId)).OrderBy(e => e.Slot).Select(e => e.ItemId).ToList();
            foreach (var i in eq) usedItems.Add(i);
            units.Add(UnitSpec(s, unit, eq, cooldownTicks(catalog.CooldownLevel(s.Id, unit))));
        }
        b["units"] = units;
        var byId = all.ToDictionary(s => s.Id);
        b["items"] = new JsonArray(usedItems.Select(id => (JsonNode)ItemSpec(shop[id].Item, byId.TryGetValue(id, out var a) ? DisplayName(a) : id)).ToArray());
        var known = all.Select(s => s.Id).ToHashSet();
        b["placements"] = new JsonArray(placements.Where(p => known.Contains(p.Unit)).OrderBy(p => p.Unit, StringComparer.Ordinal).Select(p => (JsonNode)p.Json()).ToArray());
        if (b["placements"]!.AsArray().Count != units.Count) throw new BundleException("配置の数がユニット数と一致しません");
        return b;
    }

    string DisplayName(StudentRow s) => StudentService.DisplayName(s, catalog.FieldedUnit(s.Id).Name);

    public JsonObject UnitSpec(StudentRow s, ContentSpec unit, IReadOnlyList<string> equipped, int cooldownTicks)
    {
        var skill = unit.Yaml["skill"] as JsonObject ?? new JsonObject();
        return new JsonObject
        {
            ["id"] = s.Id, ["nickname"] = DisplayName(s), ["name"] = unit.Name, ["revision"] = unit.Revision,
            ["default_unit"] = unit.IsDefault,
            ["stats"] = StatsJson(unit.Stats),
            ["equipped"] = new JsonArray(equipped.Select(e => (JsonNode)e).ToArray()),
            ["skill"] = new JsonObject
            {
                ["name"] = unit.SkillName,
                ["trigger"] = skill["trigger"]?.DeepClone() ?? new JsonObject { ["kind"] = "enemy_in_range" },
                ["cooldown_ticks"] = cooldownTicks,
                ["params"] = FlatParams(unit.Params),
                ["lua"] = unit.Lua,
            },
        };
    }

    public static JsonObject ItemSpec(ContentSpec item, string authorName) => new()
    {
        ["id"] = item.StudentId, ["author_nickname"] = authorName, ["name"] = item.Name, ["revision"] = item.Revision,
        ["stats"] = StatsJson(item.Stats),
        ["hooks"] = new JsonArray(item.Hooks.Select(h => (JsonNode)h).ToArray()),
        ["timer_sec"] = item.Yaml["timer_sec"]?.DeepClone() ?? 0,
        ["params"] = FlatParams(item.Params),
        ["lua"] = item.Lua,
    };

    static JsonObject StatsJson(Stats s) => new() { ["hp"] = s.Hp, ["atk"] = s.Atk, ["range"] = s.Range, ["speed"] = s.Speed };

    /// <summary>`params: {radius: {type: cells, value: 2}}` → `{"radius": 2}` (30 §7.3).</summary>
    public static JsonObject FlatParams(JsonObject p)
    {
        var o = new JsonObject();
        foreach (var kv in p.OrderBy(k => k.Key, StringComparer.Ordinal))
            o[kv.Key] = kv.Value is JsonObject po ? po["value"]?.DeepClone() : kv.Value?.DeepClone();
        return o;
    }
}
