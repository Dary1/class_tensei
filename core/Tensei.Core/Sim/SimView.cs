using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System.Runtime.Serialization;

namespace Tensei.Core
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum SimPhase
    {
        [EnumMember(Value = "running")] Running,
        [EnumMember(Value = "won")] Won,
        [EnumMember(Value = "lost")] Lost,
    }

    /// <summary>Status effect keys (10-game-rules §8). Knockback is instant and has no key.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum StatusKey
    {
        [EnumMember(Value = "slow")] Slow = 0,
        [EnumMember(Value = "stun")] Stun = 1,
        [EnumMember(Value = "shield")] Shield = 2,
        [EnumMember(Value = "dot")] Dot = 3,
        [EnumMember(Value = "hot")] Hot = 4,
        [EnumMember(Value = "buff")] Buff = 5,
        [EnumMember(Value = "weaken")] Weaken = 6,
        [EnumMember(Value = "mark")] Mark = 7,
        [EnumMember(Value = "taunt")] Taunt = 8,
    }

    /// <summary>Stat a buff instance raises.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum BuffStat
    {
        [EnumMember(Value = "none")] None = 0,
        [EnumMember(Value = "atk")] Atk = 1,
        [EnumMember(Value = "speed")] Speed = 2,
        [EnumMember(Value = "range")] Range = 3,
    }

    public static class StatusKeys
    {
        public static readonly string[] Names = { "slow", "stun", "shield", "dot", "hot", "buff", "weaken", "mark", "taunt" };
        public static string Name(StatusKey k) => Names[(int)k];

        public static bool TryParse(string name, out StatusKey key)
        {
            for (int i = 0; i < Names.Length; i++)
                if (Names[i] == name) { key = (StatusKey)i; return true; }
            key = StatusKey.Slow;
            return false;
        }
    }

    /// <summary>Read-only snapshot of the sim (Unity drawing, data pane, tests). Built on demand, cached per tick.</summary>
    public sealed class SimView
    {
        public int Tick { get; internal set; }
        public SimPhase Phase { get; internal set; }
        public int TempleHp { get; internal set; }
        public int TempleMaxHp { get; internal set; }
        public int Spawned { get; internal set; }
        public int Killed { get; internal set; }
        public int Leaked { get; internal set; }
        /// <summary>Enemies still to spawn from the stage groups.</summary>
        public int PendingSpawns { get; internal set; }
        /// <summary>Units in slot order.</summary>
        public IReadOnlyList<UnitView> Units { get; internal set; } = new List<UnitView>();
        /// <summary>Living enemies in spawn_id order.</summary>
        public IReadOnlyList<EnemyView> Enemies { get; internal set; } = new List<EnemyView>();
    }

    public sealed class UnitView
    {
        public int Slot { get; internal set; }
        public string Id { get; internal set; } = "";
        public string Name { get; internal set; } = "";
        public string Nickname { get; internal set; } = "";
        /// <summary>Position in lu after snapping.</summary>
        public int X { get; internal set; }
        public int Y { get; internal set; }
        /// <summary>Position as scanned (before snapping).</summary>
        public int ScannedX { get; internal set; }
        public int ScannedY { get; internal set; }
        public bool Misplaced { get; internal set; }
        public int Facing { get; internal set; }
        public int Hp { get; internal set; }
        public int MaxHp { get; internal set; }
        public int Shield { get; internal set; }
        public bool Down { get; internal set; }
        public int DownTicksLeft { get; internal set; }
        public int CooldownTicks { get; internal set; }
        public int CdRemaining { get; internal set; }
        public int AttackTimer { get; internal set; }
        /// <summary>Effective ATK incl. buffs.</summary>
        public int Atk { get; internal set; }
        /// <summary>Effective basic-attack range in lu incl. buffs.</summary>
        public int RangeLu { get; internal set; }
        /// <summary>Effective basic-attack interval in ticks incl. buffs.</summary>
        public int IntervalTicks { get; internal set; }
        /// <summary>True once the skill script was disabled by an error/limit (data pane ⚠).</summary>
        public bool SkillStopped { get; internal set; }
        public IReadOnlyList<string> Equipped { get; internal set; } = new List<string>();
        public IReadOnlyList<StatusView> Statuses { get; internal set; } = new List<StatusView>();
    }

    public sealed class EnemyView
    {
        public int SpawnId { get; internal set; }
        public string Type { get; internal set; } = "";
        public string Ja { get; internal set; } = "";
        public bool IsBoss { get; internal set; }
        public bool Flying { get; internal set; }
        /// <summary>Lane index into stage.map.lanes; -1 for flyers and stationary test enemies.</summary>
        public int Lane { get; internal set; }
        public int Progress { get; internal set; }
        /// <summary>Remaining distance to the temple in lu ("advance", 10-game-rules §7).</summary>
        public int Remaining { get; internal set; }
        public int X { get; internal set; }
        public int Y { get; internal set; }
        public int Hp { get; internal set; }
        public int MaxHp { get; internal set; }
        public int HitRadius { get; internal set; }
        public IReadOnlyList<StatusView> Statuses { get; internal set; } = new List<StatusView>();
    }

    public sealed class StatusView
    {
        public StatusKey Key { get; internal set; }
        public BuffStat Stat { get; internal set; }
        /// <summary>pct for slow/weaken/mark/buff; per-second amount for dot/hot; remaining amount for shield.</summary>
        public int Value { get; internal set; }
        /// <summary>Tick at whose start the instance expires.</summary>
        public int ExpiresAt { get; internal set; }
        public EntityRef Source { get; internal set; }
    }
}
