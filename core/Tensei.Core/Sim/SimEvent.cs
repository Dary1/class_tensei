using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System.Runtime.Serialization;

namespace Tensei.Core
{
    /// <summary>Kinds of <see cref="SimEvent"/> (10-game-rules §18). JSON names are snake_case.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum SimEventKind
    {
        [EnumMember(Value = "spawn")] Spawn,
        [EnumMember(Value = "attack")] Attack,
        [EnumMember(Value = "skill_cast")] SkillCast,
        [EnumMember(Value = "effect")] Effect,
        [EnumMember(Value = "damage")] Damage,
        [EnumMember(Value = "heal")] Heal,
        [EnumMember(Value = "shield")] Shield,
        [EnumMember(Value = "status_on")] StatusOn,
        [EnumMember(Value = "status_off")] StatusOff,
        [EnumMember(Value = "down")] Down,
        [EnumMember(Value = "revive")] Revive,
        [EnumMember(Value = "kill")] Kill,
        [EnumMember(Value = "leak")] Leak,
        [EnumMember(Value = "summon")] Summon,
        [EnumMember(Value = "lua_log")] LuaLog,
        [EnumMember(Value = "lua_warn")] LuaWarn,
        [EnumMember(Value = "lua_error")] LuaError,
        [EnumMember(Value = "wave_end")] WaveEnd,
    }

    /// <summary>Which kind of entity an <see cref="EntityRef"/> points at.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum EntityKind : byte
    {
        [EnumMember(Value = "none")] None = 0,
        [EnumMember(Value = "unit")] Unit = 1,
        [EnumMember(Value = "enemy")] Enemy = 2,
        [EnumMember(Value = "temple")] Temple = 3,
    }

    /// <summary>Reference to a sim entity: a unit by slot or an enemy by spawn id. JSON: "u3" / "e17" / "temple" / "-".</summary>
    [JsonConverter(typeof(EntityRefJsonConverter))]
    public readonly struct EntityRef : System.IEquatable<EntityRef>
    {
        public readonly EntityKind Kind;
        /// <summary>Slot (units) or spawn id (enemies); 0 for the temple; -1 for none.</summary>
        public readonly int Id;

        public EntityRef(EntityKind kind, int id) { Kind = kind; Id = id; }

        public static EntityRef None => new EntityRef(EntityKind.None, -1);
        public static EntityRef Temple => new EntityRef(EntityKind.Temple, 0);
        public static EntityRef Unit(int slot) => new EntityRef(EntityKind.Unit, slot);
        public static EntityRef Enemy(int spawnId) => new EntityRef(EntityKind.Enemy, spawnId);

        public bool IsNone => Kind == EntityKind.None;
        public bool IsUnit => Kind == EntityKind.Unit;
        public bool IsEnemy => Kind == EntityKind.Enemy;

        public bool Equals(EntityRef o) => Kind == o.Kind && Id == o.Id;
        public override bool Equals(object obj) => obj is EntityRef o && Equals(o);
        public override int GetHashCode() => ((int)Kind << 24) ^ Id;
        public static bool operator ==(EntityRef a, EntityRef b) => a.Equals(b);
        public static bool operator !=(EntityRef a, EntityRef b) => !a.Equals(b);

        /// <summary>"u3" / "e17" / "temple" / "-".</summary>
        public override string ToString()
        {
            switch (Kind)
            {
                case EntityKind.Unit: return "u" + Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                case EntityKind.Enemy: return "e" + Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                case EntityKind.Temple: return "temple";
                default: return "-";
            }
        }
    }

    /// <summary>
    /// Resolved geometry of an area (10-game-rules §9), in lu / degrees, carried by skill_cast and effect events so
    /// Unity can draw exactly what the sim used.
    /// </summary>
    public sealed class ShapeInfo
    {
        /// <summary>circle | line | cone | all.</summary>
        [JsonProperty("kind")] public string Kind { get; set; } = "circle";
        [JsonProperty("x")] public int X { get; set; }
        [JsonProperty("y")] public int Y { get; set; }
        /// <summary>circle/cone radius (lu).</summary>
        [JsonProperty("r", NullValueHandling = NullValueHandling.Ignore)] public int? R { get; set; }
        /// <summary>line/cone direction (degrees, 0 = board top, clockwise).</summary>
        [JsonProperty("dir", NullValueHandling = NullValueHandling.Ignore)] public int? Dir { get; set; }
        [JsonProperty("len", NullValueHandling = NullValueHandling.Ignore)] public int? Len { get; set; }
        [JsonProperty("w", NullValueHandling = NullValueHandling.Ignore)] public int? W { get; set; }
        /// <summary>cone full angle in degrees.</summary>
        [JsonProperty("angle", NullValueHandling = NullValueHandling.Ignore)] public int? Angle { get; set; }
    }

    /// <summary>
    /// One thing that happened in the sim (10-game-rules §18). Flat record: which fields are set depends on
    /// <see cref="Kind"/>. <see cref="Source"/> is the acting entity, <see cref="Target"/> the affected one.
    /// </summary>
    public sealed class SimEvent
    {
        [JsonProperty("tick")] public int Tick { get; set; }
        [JsonProperty("kind")] public SimEventKind Kind { get; set; }
        [JsonProperty("src")] public EntityRef Source { get; set; } = EntityRef.None;
        [JsonProperty("dst")] public EntityRef Target { get; set; } = EntityRef.None;
        /// <summary>damage/heal/shield amount actually applied, leak damage, status pct, summon count.</summary>
        [JsonProperty("amount", DefaultValueHandling = DefaultValueHandling.Ignore)] public int Amount { get; set; }
        /// <summary>Status key for status_on/off (snake_case, e.g. "slow").</summary>
        [JsonProperty("status", NullValueHandling = NullValueHandling.Ignore)] public string Status { get; set; }
        /// <summary>Duration in ticks for status_on; down duration for down.</summary>
        [JsonProperty("duration", DefaultValueHandling = DefaultValueHandling.Ignore)] public int Duration { get; set; }
        /// <summary>Effect name for effect events (e.g. "damage", "slow", extension names).</summary>
        [JsonProperty("effect", NullValueHandling = NullValueHandling.Ignore)] public string Effect { get; set; }
        /// <summary>Resolved shape (skill_cast, effect, enemy splash attacks, pulses).</summary>
        [JsonProperty("shape", NullValueHandling = NullValueHandling.Ignore)] public ShapeInfo Shape { get; set; }
        /// <summary>Enemy archetype id (spawn, summon, kill).</summary>
        [JsonProperty("enemy_type", NullValueHandling = NullValueHandling.Ignore)] public string EnemyType { get; set; }
        /// <summary>Position in lu (spawn, summon, down, kill).</summary>
        [JsonProperty("x", DefaultValueHandling = DefaultValueHandling.Ignore)] public int X { get; set; }
        [JsonProperty("y", DefaultValueHandling = DefaultValueHandling.Ignore)] public int Y { get; set; }
        [JsonProperty("boss", DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Boss { get; set; }
        /// <summary>Student id of the unit concerned (lua_*, down, revive; convenience for logs).</summary>
        [JsonProperty("unit", NullValueHandling = NullValueHandling.Ignore)] public string Unit { get; set; }
        /// <summary>"skill:&lt;id&gt;" or "item:&lt;item id&gt;" for lua_* events.</summary>
        [JsonProperty("script", NullValueHandling = NullValueHandling.Ignore)] public string Script { get; set; }
        [JsonProperty("hook", NullValueHandling = NullValueHandling.Ignore)] public string Hook { get; set; }
        /// <summary>lua_log text, lua_warn / lua_error message (≤ 200 chars), wave_end outcome ("win"/"loss").</summary>
        [JsonProperty("text", NullValueHandling = NullValueHandling.Ignore)] public string Text { get; set; }
    }
}
