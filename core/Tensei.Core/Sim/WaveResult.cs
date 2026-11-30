using System.Collections.Generic;
using Newtonsoft.Json;

namespace Tensei.Core
{
    /// <summary>Wave result JSON (I1, 30-content-format §8).</summary>
    public sealed class WaveResult
    {
        [JsonProperty("wave_id")] public long WaveId { get; set; }
        [JsonProperty("bundle_sha256")] public string BundleSha256 { get; set; } = "";
        /// <summary>"win" | "loss".</summary>
        [JsonProperty("outcome")] public string Outcome { get; set; } = "";
        [JsonProperty("temple_hp")] public int TempleHp { get; set; }
        [JsonProperty("end_tick")] public int EndTick { get; set; }
        /// <summary>Last checkpoint hash, "%016x".</summary>
        [JsonProperty("final_hash")] public string FinalHash { get; set; } = "";
        [JsonProperty("checkpoints")] public List<string> Checkpoints { get; set; } = new List<string>();
        [JsonProperty("placements")] public List<PlacementResult> Placements { get; set; } = new List<PlacementResult>();
        [JsonProperty("units")] public List<UnitResult> Units { get; set; } = new List<UnitResult>();
        /// <summary>Student id of the MVP (highest mvp_score, ties → lower slot); "" when there are no units.</summary>
        [JsonProperty("mvp")] public string Mvp { get; set; } = "";
        [JsonProperty("spawned")] public int Spawned { get; set; }
        [JsonProperty("killed")] public int Killed { get; set; }
        [JsonProperty("leaked")] public int Leaked { get; set; }
        /// <summary>Kinds lua_log, lua_warn, lua_error, down, revive, boss_kill, leak (≤ 2000 entries).</summary>
        [JsonProperty("log")] public List<LogEntry> Log { get; set; } = new List<LogEntry>();
        [JsonProperty("errors")] public List<ScriptError> Errors { get; set; } = new List<ScriptError>();

        public const string Win = "win";
        public const string Loss = "loss";
        public const int MaxLogEntries = 2000;
    }

    public static class WaveResultJson
    {
        public static WaveResult Parse(string json) => CanonicalJson.Deserialize<WaveResult>(json);
        public static string Write(WaveResult r) => CanonicalJson.Serialize(r, indented: true);
    }

    public sealed class PlacementResult
    {
        [JsonProperty("unit")] public string Unit { get; set; } = "";
        /// <summary>Final (snapped) position in lu.</summary>
        [JsonProperty("x")] public int X { get; set; }
        [JsonProperty("y")] public int Y { get; set; }
        [JsonProperty("facing")] public int Facing { get; set; }
        [JsonProperty("misplaced")] public bool Misplaced { get; set; }
    }

    public sealed class UnitResult
    {
        [JsonProperty("id")] public string Id { get; set; } = "";
        [JsonProperty("damage")] public long Damage { get; set; }
        [JsonProperty("healing")] public long Healing { get; set; }
        [JsonProperty("shield")] public long Shield { get; set; }
        [JsonProperty("taken")] public long Taken { get; set; }
        [JsonProperty("kills")] public int Kills { get; set; }
        [JsonProperty("downs")] public int Downs { get; set; }
        [JsonProperty("casts")] public int Casts { get; set; }
        [JsonProperty("lua_errors")] public int LuaErrors { get; set; }
        /// <summary>damage + healing + shield + taken.</summary>
        [JsonProperty("mvp_score")] public long MvpScore { get; set; }
    }

    public sealed class LogEntry
    {
        [JsonProperty("tick")] public int Tick { get; set; }
        [JsonProperty("kind")] public string Kind { get; set; } = "";
        [JsonProperty("unit", NullValueHandling = NullValueHandling.Ignore)] public string Unit { get; set; }
        [JsonProperty("enemy", NullValueHandling = NullValueHandling.Ignore)] public string Enemy { get; set; }
        [JsonProperty("amount", NullValueHandling = NullValueHandling.Ignore)] public int? Amount { get; set; }
        [JsonProperty("text", NullValueHandling = NullValueHandling.Ignore)] public string Text { get; set; }
    }

    public sealed class ScriptError
    {
        [JsonProperty("tick")] public int Tick { get; set; }
        [JsonProperty("unit")] public string Unit { get; set; } = "";
        /// <summary>"skill:&lt;student id&gt;" or "item:&lt;item id&gt;".</summary>
        [JsonProperty("script")] public string Script { get; set; } = "";
        [JsonProperty("hook")] public string Hook { get; set; } = "";
        [JsonProperty("message")] public string Message { get; set; } = "";
    }
}
