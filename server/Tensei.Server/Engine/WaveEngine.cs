using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Tensei.Server.Engine;

/// <summary>Output of one headless run: the WaveResult JSON (30-content-format §8) and fallback frames (gz JSON).</summary>
/// <summary>CanonicalBundle: the bundle text as the engine re-serialises it (stored/served so hashes match); null = input as is.</summary>
public sealed record EngineOutput(string ResultJson, byte[] FramesGz, string? CanonicalBundle = null);

/// <summary>Boundary to Tensei.Core (I7). The server never interprets the sim beyond the result JSON.</summary>
public interface IWaveEngine
{
    string Name { get; }
    string LibraryHash { get; }
    string CoreCommit { get; }
    EngineOutput Run(string bundleJson, CancellationToken ct);
}

/// <summary>
/// STUB ENGINE — test double only (scripted outcomes for the day-loop tests). Production uses <c>CoreWaveEngine</c>.
/// Produces schema-valid, deterministic results (same bundle → same result and hashes) so the day loop,
/// the cabinet protocol and every page can be built and tested. Outcome policy is injectable for tests.
/// Swapped for <c>CoreWaveEngine</c> by configuration `Tensei:Engine=core`.
/// </summary>
public sealed class StubWaveEngine : IWaveEngine
{
    public string Name => "stub";
    public string LibraryHash => "0000000000000000";
    public string CoreCommit => "stub";

    /// <summary>Returns "win" or "loss" for a bundle. Default: win.</summary>
    public Func<JsonObject, string> Outcome { get; set; } = _ => "win";
    /// <summary>Simulated failure (exception) for the "core bug" failure row.</summary>
    public Func<JsonObject, bool> Throw { get; set; } = _ => false;

    public EngineOutput Run(string bundleJson, CancellationToken ct)
    {
        var b = JsonNode.Parse(bundleJson)!.AsObject();
        if (Throw(b)) throw new InvalidOperationException("stub engine: simulated core failure");
        var outcome = Outcome(b);
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes(bundleJson));
        var units = b["units"]!.AsArray();
        var endTick = 2400 + seed[0] * 10;
        var cps = new JsonArray();
        var h = seed;
        for (var k = 0; k * 20 < endTick; k++)
        {
            h = SHA256.HashData(h);
            cps.Add(Convert.ToHexString(h, 0, 8).ToLowerInvariant());
        }
        var resUnits = new JsonArray();
        string? mvp = null; long best = -1;
        for (var i = 0; i < units.Count; i++)
        {
            var u = units[i]!.AsObject();
            var id = u["id"]!.GetValue<string>();
            var r = SHA256.HashData(Encoding.UTF8.GetBytes(id + bundleJson.Length));
            long dmg = 200 + r[0] * 8, heal = r[1] % 3 == 0 ? r[2] * 3 : 0, taken = r[3] * 2, kills = r[4] % 12;
            long score = dmg + heal + taken;
            if (score > best) { best = score; mvp = id; }
            resUnits.Add(new JsonObject
            {
                ["id"] = id, ["damage"] = dmg, ["healing"] = heal, ["shield"] = 0, ["taken"] = taken, ["kills"] = kills,
                ["downs"] = r[5] % 3, ["casts"] = 3 + r[6] % 6, ["lua_errors"] = 0, ["mvp_score"] = score,
            });
        }
        var placements = new JsonArray();
        foreach (var p in b["placements"]!.AsArray())
        {
            var o = p!.AsObject().DeepClone().AsObject();
            o["misplaced"] = false;
            placements.Add(o);
        }
        var log = new JsonArray();
        foreach (var u in units.Take(3))
            log.Add(new JsonObject { ["tick"] = 120, ["kind"] = "lua_log", ["unit"] = u!["id"]!.GetValue<string>(), ["text"] = u["skill"]?["name"]?.GetValue<string>() + "！" });
        var result = new JsonObject
        {
            ["wave_id"] = b["wave_id"]?.GetValue<long>() ?? 0,
            ["bundle_sha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bundleJson))).ToLowerInvariant(),
            ["outcome"] = outcome,
            ["temple_hp"] = outcome == "win" ? 20 - seed[1] % 8 : 0,
            ["end_tick"] = endTick,
            ["final_hash"] = cps[^1]!.GetValue<string>(),
            ["checkpoints"] = cps,
            ["placements"] = placements,
            ["units"] = resUnits,
            ["mvp"] = mvp,
            ["spawned"] = 40, ["killed"] = outcome == "win" ? 40 : 30, ["leaked"] = outcome == "win" ? seed[1] % 8 : 20,
            ["log"] = log,
            ["errors"] = new JsonArray(),
        };
        var frames = new JsonObject
        {
            ["wave_id"] = result["wave_id"]!.DeepClone(), ["every"] = 2, ["end_tick"] = endTick, ["stub"] = true,
            ["frames"] = new JsonArray(new JsonObject { ["t"] = 0, ["temple"] = 20, ["units"] = new JsonArray(), ["enemies"] = new JsonArray() }),
            ["events"] = log.DeepClone(),
        };
        return new EngineOutput(result.ToJsonString(), Gzip(frames.ToJsonString()));
    }

    public static byte[] Gzip(string s)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal)) gz.Write(Encoding.UTF8.GetBytes(s));
        return ms.ToArray();
    }
}
