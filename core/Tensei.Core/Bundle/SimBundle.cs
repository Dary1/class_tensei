using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Tensei.Core
{
    /// <summary>
    /// The single input of a simulation (frozen interface I1, 30-content-format §7). Mirrors the bundle JSON 1:1.
    /// All sim numbers are integers; Lua param values and "seconds"/"cells" fields that may be fractional are
    /// <see cref="decimal"/> (exact) and are converted to ticks / lu by the core with RoundHalfAwayFromZero.
    /// </summary>
    public sealed class SimBundle
    {
        [JsonProperty("bundle_version")] public int BundleVersion { get; set; } = 1;
        [JsonProperty("library_api")] public int LibraryApi { get; set; } = 1;
        /// <summary>16 hex: first 16 hex of SHA-256 over the sorted library registry signature (20-lua-api §9).</summary>
        [JsonProperty("library_hash")] public string LibraryHash { get; set; } = "";
        [JsonProperty("core_commit")] public string CoreCommit { get; set; } = "";
        /// <summary>"prod" | "test".</summary>
        [JsonProperty("mode")] public string Mode { get; set; } = "prod";
        [JsonProperty("wave_id")] public long WaveId { get; set; }
        [JsonProperty("rules")] public RulesConfig Rules { get; set; } = RulesConfig.CreateDefault();
        [JsonProperty("stage")] public StageSpec Stage { get; set; } = new StageSpec();
        /// <summary>Sorted by id; array index = slot.</summary>
        [JsonProperty("units")] public List<UnitSpec> Units { get; set; } = new List<UnitSpec>();
        /// <summary>Sorted by id; only items equipped by someone.</summary>
        [JsonProperty("items")] public List<ItemSpec> Items { get; set; } = new List<ItemSpec>();
        /// <summary>One per unit; x, y in lu, facing 0..359.</summary>
        [JsonProperty("placements")] public List<Placement> Placements { get; set; } = new List<Placement>();
    }

    public static class BundleModes
    {
        public const string Prod = "prod";
        public const string Test = "test";
    }

    public sealed class Placement
    {
        [JsonProperty("unit")] public string Unit { get; set; } = "";
        [JsonProperty("x")] public int X { get; set; }
        [JsonProperty("y")] public int Y { get; set; }
        [JsonProperty("facing")] public int Facing { get; set; }
    }

    /// <summary>The four stats (spec 3.4). For units: allocated points; for items: deltas.</summary>
    public sealed class StatBlock
    {
        [JsonProperty("hp")] public int Hp { get; set; }
        [JsonProperty("atk")] public int Atk { get; set; }
        [JsonProperty("range")] public int Range { get; set; }
        [JsonProperty("speed")] public int Speed { get; set; }

        public StatBlock() { }
        public StatBlock(int hp, int atk, int range, int speed) { Hp = hp; Atk = atk; Range = range; Speed = speed; }

        public int Get(string key)
        {
            switch (key)
            {
                case "hp": return Hp;
                case "atk": return Atk;
                case "range": return Range;
                case "speed": return Speed;
                default: throw new System.ArgumentException("unknown stat: " + key);
            }
        }

        public static readonly string[] Keys = { "hp", "atk", "range", "speed" };
    }

    /// <summary>A student's unit as the sim sees it (30-content-format §7.3).</summary>
    public sealed class UnitSpec
    {
        [JsonProperty("id")] public string Id { get; set; } = "";
        [JsonProperty("nickname")] public string Nickname { get; set; } = "";
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("revision")] public string Revision { get; set; } = "";
        [JsonProperty("default_unit")] public bool DefaultUnit { get; set; }
        [JsonProperty("stats")] public StatBlock Stats { get; set; } = new StatBlock(5, 5, 5, 5);
        /// <summary>Item ids (≤ equip_slots), in equip order.</summary>
        [JsonProperty("equipped")] public List<string> Equipped { get; set; } = new List<string>();
        [JsonProperty("skill")] public SkillSpec Skill { get; set; } = new SkillSpec();
    }

    public sealed class SkillSpec
    {
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("trigger")] public TriggerSpec Trigger { get; set; } = new TriggerSpec();
        /// <summary>Resolved by the server from the voted level (hidden table) or the test rules.</summary>
        [JsonProperty("cooldown_ticks")] public int CooldownTicks { get; set; }
        /// <summary>The script's P table. Values are exact decimals (≤ 2 decimals by schema).</summary>
        [JsonProperty("params")] public Dictionary<string, decimal> Params { get; set; } = new Dictionary<string, decimal>();
        [JsonProperty("lua")] public string Lua { get; set; } = "";
        /// <summary>Optional preview shape (board idle/preview only; not used by the sim). (proposed, additive)</summary>
        [JsonProperty("preview", NullValueHandling = NullValueHandling.Ignore)] public PreviewSpec Preview { get; set; }
    }

    /// <summary>Declarative skill trigger (10-game-rules §6). <c>range</c> is in cells (マス).</summary>
    public sealed class TriggerSpec
    {
        /// <summary>enemy_in_range (default) | enemies_at_least | boss_in_range | ally_hurt | always | extension name.</summary>
        [JsonProperty("kind")] public string Kind { get; set; } = "enemy_in_range";
        [JsonProperty("count", NullValueHandling = NullValueHandling.Ignore)] public int? Count { get; set; }
        [JsonProperty("range", NullValueHandling = NullValueHandling.Ignore)] public decimal? Range { get; set; }
        [JsonProperty("pct", NullValueHandling = NullValueHandling.Ignore)] public int? Pct { get; set; }
        /// <summary>Extra parameters of extension triggers.</summary>
        [JsonExtensionData] public IDictionary<string, JToken> Extra { get; set; }
    }

    /// <summary>Preview shape of a skill (30-content-format §2). Sizes in cells.</summary>
    public sealed class PreviewSpec
    {
        /// <summary>circle | self_circle | line | cone | none.</summary>
        [JsonProperty("shape")] public string Shape { get; set; } = "none";
        [JsonProperty("radius", NullValueHandling = NullValueHandling.Ignore)] public decimal? Radius { get; set; }
        [JsonProperty("length", NullValueHandling = NullValueHandling.Ignore)] public decimal? Length { get; set; }
        [JsonProperty("width", NullValueHandling = NullValueHandling.Ignore)] public decimal? Width { get; set; }
        [JsonProperty("angle", NullValueHandling = NullValueHandling.Ignore)] public decimal? Angle { get; set; }
    }

    /// <summary>An item (30-content-format §7.3).</summary>
    public sealed class ItemSpec
    {
        [JsonProperty("id")] public string Id { get; set; } = "";
        [JsonProperty("author_nickname")] public string AuthorNickname { get; set; } = "";
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("revision")] public string Revision { get; set; } = "";
        /// <summary>Deltas, each −3…+3.</summary>
        [JsonProperty("stats")] public StatBlock Stats { get; set; } = new StatBlock();
        [JsonProperty("hooks")] public List<string> Hooks { get; set; } = new List<string>();
        /// <summary>on_timer period in seconds (1…30); 0 when there is no on_timer hook.</summary>
        [JsonProperty("timer_sec")] public int TimerSec { get; set; }
        [JsonProperty("params")] public Dictionary<string, decimal> Params { get; set; } = new Dictionary<string, decimal>();
        [JsonProperty("lua")] public string Lua { get; set; } = "";
    }

    /// <summary>Stage file (frozen interface I4, 30-content-format §4) as JSON (same keys as the YAML).</summary>
    public sealed class StageSpec
    {
        [JsonProperty("schema")] public int Schema { get; set; } = 1;
        [JsonProperty("id")] public string Id { get; set; } = "";
        [JsonProperty("act")] public int Act { get; set; }
        [JsonProperty("index")] public int Index { get; set; }
        [JsonProperty("wall")] public bool Wall { get; set; }
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("theme")] public string Theme { get; set; } = "plains";
        [JsonProperty("generator", NullValueHandling = NullValueHandling.Ignore)] public GeneratorInfo Generator { get; set; }
        [JsonProperty("map")] public StageMap Map { get; set; } = new StageMap();
        [JsonProperty("temple_hp", NullValueHandling = NullValueHandling.Ignore)] public int? TempleHp { get; set; }
        [JsonProperty("time_limit_s", NullValueHandling = NullValueHandling.Ignore)] public decimal? TimeLimitS { get; set; }
        [JsonProperty("groups")] public List<SpawnGroup> Groups { get; set; } = new List<SpawnGroup>();
    }

    public sealed class GeneratorInfo
    {
        [JsonProperty("version")] public string Version { get; set; } = "";
        [JsonProperty("seed")] public long Seed { get; set; }
        [JsonProperty("candidate")] public int Candidate { get; set; }
        [JsonProperty("report")] public string Report { get; set; } = "";
    }

    public sealed class StageMap
    {
        /// <summary>Exactly 18 strings of 18 chars; row 0 = board top. Codes: . # ~ = E T (10-game-rules §2).</summary>
        [JsonProperty("rows")] public List<string> Rows { get; set; } = new List<string>();
        [JsonProperty("lanes")] public List<LaneSpec> Lanes { get; set; } = new List<LaneSpec>();
    }

    public sealed class LaneSpec
    {
        /// <summary>^[A-C]$</summary>
        [JsonProperty("id")] public string Id { get; set; } = "A";
        /// <summary>[col,row] pairs from the E cell to a T cell, 4-connected.</summary>
        [JsonProperty("cells")] public List<int[]> Cells { get; set; } = new List<int[]>();
    }

    public sealed class SpawnGroup
    {
        [JsonProperty("at_s")] public decimal AtS { get; set; }
        [JsonProperty("enemy")] public string Enemy { get; set; } = "grunt";
        [JsonProperty("count")] public int Count { get; set; } = 1;
        [JsonProperty("interval_s")] public decimal IntervalS { get; set; }
        /// <summary>Lane id, or "alternate" = round-robin over the lanes in file order by spawn index.</summary>
        [JsonProperty("lane")] public string Lane { get; set; } = "A";
        [JsonProperty("level")] public int Level { get; set; } = 1;
    }
}
