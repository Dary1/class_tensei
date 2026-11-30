using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Tensei.Core;

namespace Tensei.Server.Engine;

/// <summary>
/// The real engine: Tensei.Core (I7) with the Tensei.Library Lua host. Produces the WaveResult JSON, the canonical
/// bundle text (what is stored and served, so `bundle_sha256` matches byte-for-byte) and the fallback frames.
/// </summary>
public sealed class CoreWaveEngine(IConfiguration cfg) : IWaveEngine
{
    public string Name => "core";
    public string LibraryHash { get; } = SafeLibraryHash();
    public string CoreCommit { get; } = cfg["Tensei:CoreCommit"] ?? "dev";

    static string SafeLibraryHash()
    {
        try { return Tensei.Library.LibraryInfo.Hash; }
        catch (Exception) { return "0000000000000000"; }
    }

    public EngineOutput Run(string bundleJson, CancellationToken ct)
    {
        var bundle = BundleJson.Parse(bundleJson);
        var canonical = BundleJson.Write(bundle);
        var sim = new Simulation(bundle);   // Tensei.Library (Lua host) is referenced; a missing host is a deployment error
        using (sim)
        {
            var units = new JsonArray();
            var frames = new JsonArray();
            var events = new JsonArray();
            var first = sim.View;
            foreach (var u in first.Units) units.Add(new JsonObject { ["slot"] = u.Slot, ["id"] = u.Id, ["misplaced"] = u.Misplaced });
            frames.Add(Frame(first));
            while (sim.Phase == SimPhase.Running)
            {
                sim.Step();
                foreach (var e in sim.DrainEvents()) events.Add(JsonNode.Parse(CanonicalJson.Serialize(e, indented: false)));
                if (sim.Tick % 2 == 0 || sim.Phase != SimPhase.Running) frames.Add(Frame(sim.View));
                if (sim.Tick % 400 == 0) ct.ThrowIfCancellationRequested();
            }
            var result = sim.Result;
            var resultJson = WaveResultJson.Write(result);
            var framesDoc = new JsonObject
            {
                ["wave_id"] = bundle.WaveId, ["every"] = 2, ["end_tick"] = result.EndTick, ["units"] = units, ["frames"] = frames, ["events"] = events,
            };
            return new EngineOutput(resultJson, StubWaveEngine.Gzip(framesDoc.ToJsonString()), canonical);
        }
    }

    /// <summary>Fallback frame (proposed format, 40-server §12.2 `/frames`): t, temple, units [x,y,hp,max_hp,shield,down,cd_remaining,cooldown_ticks],
    /// enemies [spawn_id,type,x,y,hp,max_hp,boss].</summary>
    static JsonObject Frame(SimView v)
    {
        var u = new JsonArray();
        foreach (var x in v.Units) u.Add(new JsonArray(x.X, x.Y, x.Hp, x.MaxHp, x.Shield, x.Down ? 1 : 0, x.CdRemaining, x.CooldownTicks));
        var e = new JsonArray();
        foreach (var x in v.Enemies) e.Add(new JsonArray(x.SpawnId, x.Type, x.X, x.Y, x.Hp, x.MaxHp, x.IsBoss ? 1 : 0));
        return new JsonObject { ["t"] = v.Tick, ["temple"] = v.TempleHp, ["u"] = u, ["e"] = e };
    }

    public static string Sha256(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}
