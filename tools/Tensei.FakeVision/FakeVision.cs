using System.Text.Json.Nodes;

namespace Tensei.FakeVision;

/// <summary>
/// Test double of the vision service (frozen I6, docs/design/vision-interface.md §3). Speaks the same JSON;
/// the scene (pieces on the board, failures) is set through `PUT /fake/state` or directly on <see cref="FakeVisionState"/>.
/// </summary>
public sealed class FakeVisionState
{
    readonly object _gate = new();
    /// <summary>marker id → (x_px, y_px, heading_deg) on the 2160 px board.</summary>
    public Dictionary<int, (double X, double Y, double H)> Pieces { get; } = new();
    /// <summary>When true, every expected id that has no explicit piece is auto-placed on a grid.</summary>
    public bool AutoPlace { get; set; } = true;
    public HashSet<int> Hidden { get; } = new();
    public HashSet<int> Extra { get; } = new();
    public HashSet<int> Toppled { get; } = new();
    public HashSet<int> Duplicated { get; } = new();
    public bool Down { get; set; }
    public bool CameraOk { get; set; } = true;
    public bool Calibrated { get; set; } = true;
    public bool BoardVisible { get; set; } = true;
    public int DelayMs { get; set; }
    public int ScanCount { get; private set; }
    public JsonObject? LastResult { get; private set; }
    public List<int>? LastExpected { get; private set; }

    public void Reset()
    {
        lock (_gate)
        {
            Pieces.Clear(); Hidden.Clear(); Extra.Clear(); Toppled.Clear(); Duplicated.Clear();
            AutoPlace = true; Down = false; CameraOk = true; Calibrated = true; BoardVisible = true; DelayMs = 0;
        }
    }

    public static (double X, double Y, double H) AutoPosition(int id) =>
        // buildable-ish interior cells, 120 px per cell, centre of cell
        ((3 + id % 12) * 120 + 60, (3 + id / 12 * 3) * 120 + 60, (id * 90) % 360);

    public JsonObject Health() => new()
    {
        ["ok"] = CameraOk, ["api_version"] = "1", ["service"] = "tensei-vision", ["version"] = "fake",
        ["source"] = new JsonObject { ["kind"] = "synthetic", ["connected"] = CameraOk, ["width"] = 3840, ["height"] = 2160, ["fps"] = 30.0, ["last_frame_age_s"] = 0.03 },
        ["calibrated"] = Calibrated, ["board_pose_cached"] = true, ["scan_state"] = "idle",
    };

    public JsonObject Scan(List<int> expected, double durationS)
    {
        lock (_gate)
        {
            ScanCount++;
            LastExpected = expected;
            var seen = new SortedDictionary<int, (double X, double Y, double H)>();
            foreach (var id in expected)
            {
                if (Hidden.Contains(id)) continue;
                if (Pieces.TryGetValue(id, out var p)) seen[id] = p;
                else if (AutoPlace) seen[id] = AutoPosition(id);
            }
            foreach (var (id, p) in Pieces) if (!expected.Contains(id) && !Hidden.Contains(id)) seen[id] = p;
            foreach (var id in Extra) seen[id] = AutoPosition(id);
            var missing = expected.Where(id => !seen.ContainsKey(id)).OrderBy(i => i).ToList();
            var unexpected = seen.Keys.Where(id => !expected.Contains(id)).ToList();
            var toppled = Toppled.Where(seen.ContainsKey).OrderBy(i => i).ToList();
            var dup = Duplicated.Where(seen.ContainsKey).OrderBy(i => i).ToList();
            var errors = new List<string>();
            if (!CameraOk) errors.Add("CAMERA_UNAVAILABLE");
            if (!Calibrated) errors.Add("NOT_CALIBRATED");
            if (CameraOk && !BoardVisible) errors.Add("BOARD_NOT_FOUND");
            if (CameraOk && BoardVisible)
            {
                if (dup.Count > 0) errors.Add("DUPLICATE_ID");
                if (toppled.Count > 0) errors.Add("PIECE_NOT_UPRIGHT");
                if (missing.Count > 0) errors.Add("MISSING_PIECES");
                if (unexpected.Count > 0) errors.Add("UNEXPECTED_PIECES");
            }
            var good = CameraOk && BoardVisible;
            var pieces = new JsonArray();
            if (good)
                foreach (var (id, p) in seen)
                {
                    if (toppled.Contains(id)) continue;
                    pieces.Add(new JsonObject
                    {
                        ["id"] = id, ["x_mm"] = Math.Round(p.X * 0.2854, 3), ["y_mm"] = Math.Round(p.Y * 0.2854, 3), ["x_px"] = p.X, ["y_px"] = p.Y,
                        ["heading_deg"] = p.H, ["frames_seen"] = 30, ["confidence"] = 0.97, ["spread_mm"] = 0.2, ["upright"] = true,
                    });
                }
            var r = new JsonObject
            {
                ["api_version"] = "1", ["scan_id"] = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss") + "-fake", ["ok"] = errors.Count == 0,
                ["error_code"] = errors.FirstOrDefault(), ["error_message"] = errors.Count == 0 ? null : string.Join(", ", errors),
                ["errors"] = new JsonArray(errors.Select(e => (JsonNode)e).ToArray()), ["warnings"] = new JsonArray(),
                ["expected_count"] = expected.Count, ["found_count"] = good ? seen.Count - toppled.Count : 0, ["pieces"] = pieces,
                ["missing"] = Arr(good ? missing : []), ["unexpected"] = Arr(good ? unexpected : []), ["duplicates"] = Arr(dup), ["not_upright"] = Arr(toppled),
                ["frames"] = new JsonObject { ["processed"] = 30, ["with_board"] = good ? 30 : 0, ["received"] = 150, ["dropped"] = 120, ["duration_s"] = durationS },
                ["method"] = "ray_plane",
            };
            LastResult = r;
            return r;
        }
    }

    static JsonArray Arr(IEnumerable<int> xs) => new(xs.Select(x => (JsonNode)x).ToArray());

    /// <summary>`PUT /fake/state` body: {"reset":true,"pieces":[{"id":0,"x_px":..,"y_px":..,"heading_deg":..}],"hidden":[..],"extra":[..],
    /// "toppled":[..],"duplicated":[..],"down":false,"camera_ok":true,"calibrated":true,"board_visible":true,"auto_place":true,"delay_ms":0}</summary>
    public void Apply(JsonObject s)
    {
        lock (_gate)
        {
            if (s["reset"]?.GetValue<bool>() == true) Reset();
            if (s["pieces"] is JsonArray ps)
                foreach (var p in ps) Pieces[p!["id"]!.GetValue<int>()] = (p["x_px"]!.GetValue<double>(), p["y_px"]!.GetValue<double>(), p["heading_deg"]?.GetValue<double>() ?? 0);
            void Set(HashSet<int> h, string k) { if (s[k] is JsonArray a) { h.Clear(); foreach (var x in a) h.Add(x!.GetValue<int>()); } }
            Set(Hidden, "hidden"); Set(Extra, "extra"); Set(Toppled, "toppled"); Set(Duplicated, "duplicated");
            if (s["down"] is JsonValue d) Down = d.GetValue<bool>();
            if (s["camera_ok"] is JsonValue c) CameraOk = c.GetValue<bool>();
            if (s["calibrated"] is JsonValue k) Calibrated = k.GetValue<bool>();
            if (s["board_visible"] is JsonValue bv) BoardVisible = bv.GetValue<bool>();
            if (s["auto_place"] is JsonValue ap) AutoPlace = ap.GetValue<bool>();
            if (s["delay_ms"] is JsonValue dm) DelayMs = dm.GetValue<int>();
        }
    }
}

public static class FakeVisionApp
{
    static readonly byte[] Png1x1 = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    public static void Map(IEndpointRouteBuilder app, FakeVisionState st)
    {
        app.MapGet("/health", () => st.Down ? Results.StatusCode(503) : Results.Json(st.Health()));
        app.MapPost("/scan", async (HttpRequest req) =>
        {
            if (st.Down) return Results.StatusCode(503);
            var body = await JsonNode.ParseAsync(req.Body) as JsonObject ?? new JsonObject();
            var expected = (body["expected_ids"] as JsonArray)?.Select(x => x!.GetValue<int>()).ToList() ?? [];
            if (st.DelayMs > 0) await Task.Delay(st.DelayMs);
            return Results.Json(st.Scan(expected, body["duration_s"]?.GetValue<double>() ?? 5.0));
        });
        app.MapGet("/scan/latest", () => st.LastResult is { } r ? Results.Json(r) : Results.NotFound());
        app.MapGet("/debug/snapshot", () => Results.File(Png1x1, "image/png"));
        app.MapPost("/calibration/intrinsics/capture", () => Results.Json(new { captures = 1, corners = 54, coverage = 0.1 }));
        app.MapPost("/calibration/intrinsics/solve", () => Results.Json(new { ok = true, rms_px = 0.3, captures = 12 }));
        app.MapPost("/calibration/mount-check", () => Results.Json(new { ok = true, advice = Array.Empty<string>() }));
        app.MapGet("/fake/state", () => Results.Json(new { scans = st.ScanCount, pieces = st.Pieces.Count }));
        app.MapPut("/fake/state", async (HttpRequest req) =>
        {
            if (await JsonNode.ParseAsync(req.Body) is JsonObject o) st.Apply(o);
            return Results.Json(new { ok = true });
        });
    }
}
