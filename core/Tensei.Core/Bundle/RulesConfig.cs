using System.Collections.Generic;
using System.ComponentModel;
using Newtonsoft.Json;

namespace Tensei.Core
{
    /// <summary>
    /// Balance levers (10-game-rules §20, bundle JSON 30-content-format §7.2). Defaults = the design defaults.
    /// The hidden cooldown table is NOT here: the server resolves <see cref="SkillSpec.CooldownTicks"/>.
    /// </summary>
    public sealed class RulesConfig
    {
        [JsonProperty("ticks_per_second")] public int TicksPerSecond { get; set; } = 20;
        [JsonProperty("stat_budget")] public int StatBudget { get; set; } = 20;
        [JsonProperty("stat_base_min")] public int StatBaseMin { get; set; } = 1;
        [JsonProperty("stat_base_max")] public int StatBaseMax { get; set; } = 10;
        [JsonProperty("stat_eff_min")] public int StatEffMin { get; set; } = 1;
        [JsonProperty("stat_eff_max")] public int StatEffMax { get; set; } = 15;
        [JsonProperty("stat_formula")] public StatFormulas StatFormula { get; set; } = new StatFormulas();
        [JsonProperty("revive_s")] public decimal ReviveS { get; set; } = 12;
        [JsonProperty("temple_hp")] public int TempleHp { get; set; } = 20;
        [JsonProperty("unit_hit_radius")] public int UnitHitRadius { get; set; } = 400;
        [JsonProperty("level_scaling")] public LevelScaling LevelScaling { get; set; } = new LevelScaling();
        /// <summary>Enemy archetypes by id. Never enumerated in sim order without an ordinal sort.</summary>
        [JsonProperty("enemies")] public Dictionary<string, EnemyArchetype> Enemies { get; set; } = new Dictionary<string, EnemyArchetype>();
        [JsonProperty("lua")] public LuaLimits Lua { get; set; } = new LuaLimits();
        [JsonProperty("item_caps")] public ItemCaps ItemCaps { get; set; } = new ItemCaps();
        [JsonProperty("equip_slots")] public int EquipSlots { get; set; } = 3;
        /// <summary>Deviation from 仕様 3.6 (REQ-0017, ratified by the user 2026-11-23): true = effects may override the enemy target rule
        /// (today only <c>taunt</c>: enemies attack the taunter); false = strict spec 3.6 — enemies always attack the
        /// nearest unit in range; a taunt is still applied as a status (visible, readable with <c>h:has</c>) but changes
        /// no target. Omitted from the JSON while true, so existing bundles and their hashes are unchanged.</summary>
        [JsonProperty("target_override_effects", DefaultValueHandling = DefaultValueHandling.Ignore)]
        [DefaultValue(true)]
        public bool TargetOverrideEffects { get; set; } = true;

        /// <summary>The design defaults including the enemy table of 10-game-rules §11.</summary>
        public static RulesConfig CreateDefault()
        {
            var r = new RulesConfig();
            foreach (var kv in EnemyArchetype.DefaultTable()) r.Enemies[kv.Key] = kv.Value;
            return r;
        }
    }

    public sealed class StatFormulas
    {
        [JsonProperty("hp")] public StatFormula Hp { get; set; } = new StatFormula(100, 50);
        [JsonProperty("atk")] public StatFormula Atk { get; set; } = new StatFormula(5, 3);
        [JsonProperty("range")] public StatFormula Range { get; set; } = new StatFormula(1000, 250);
        [JsonProperty("speed")] public StatFormula Speed { get; set; } = new StatFormula(32, -2, 8);
    }

    /// <summary>value = base + per × p, then clamped below by <see cref="Min"/> when set.</summary>
    public sealed class StatFormula
    {
        [JsonProperty("base")] public int Base { get; set; }
        [JsonProperty("per")] public int Per { get; set; }
        [JsonProperty("min", NullValueHandling = NullValueHandling.Ignore)] public int? Min { get; set; }

        public StatFormula() { }
        public StatFormula(int b, int per, int? min = null) { Base = b; Per = per; Min = min; }

        public int Eval(int points)
        {
            int v = Base + Per * points;
            if (Min.HasValue && v < Min.Value) v = Min.Value;
            return v;
        }
    }

    public sealed class LevelScaling
    {
        [JsonProperty("hp_pct")] public int HpPct { get; set; } = 15;
        [JsonProperty("atk_pct")] public int AtkPct { get; set; } = 6;
    }

    /// <summary>Enemy archetype (10-game-rules §11). speed in lu/s, range and radii in lu.</summary>
    public sealed class EnemyArchetype
    {
        [JsonProperty("ja")] public string Ja { get; set; } = "";
        [JsonProperty("hp")] public int Hp { get; set; }
        [JsonProperty("speed")] public int Speed { get; set; }
        [JsonProperty("range")] public int Range { get; set; }
        [JsonProperty("atk")] public int Atk { get; set; }
        [JsonProperty("interval_s")] public decimal IntervalS { get; set; } = 1;
        [JsonProperty("def")] public int Def { get; set; }
        [JsonProperty("leak")] public int Leak { get; set; } = 1;
        [JsonProperty("hit_radius")] public int HitRadius { get; set; } = 250;
        [JsonProperty("stops")] public bool Stops { get; set; } = true;
        [JsonProperty("ranged")] public bool Ranged { get; set; }
        [JsonProperty("boss")] public bool Boss { get; set; }
        [JsonProperty("flying")] public bool Flying { get; set; }
        /// <summary>Splash radius of its attack in lu (0 = single target).</summary>
        [JsonProperty("splash")] public int Splash { get; set; }
        [JsonProperty("special")] public EnemySpecial Special { get; set; }

        public EnemyArchetype Clone()
        {
            var c = (EnemyArchetype)MemberwiseClone();
            if (Special != null) c.Special = (EnemySpecial)Special.Clone();
            return c;
        }

        /// <summary>10-game-rules §11 table, keyed by id.</summary>
        public static SortedList<string, EnemyArchetype> DefaultTable()
        {
            var t = new SortedList<string, EnemyArchetype>(System.StringComparer.Ordinal);
            t["grunt"] = new EnemyArchetype { Ja = "小鬼兵", Hp = 120, Speed = 600, Range = 900, Atk = 8, IntervalS = 1.0m, Def = 0, Leak = 1, HitRadius = 250, Stops = true };
            t["runner"] = new EnemyArchetype { Ja = "斥候", Hp = 70, Speed = 1200, Range = 900, Atk = 5, IntervalS = 0.8m, Def = 0, Leak = 1, HitRadius = 200, Stops = false };
            t["brute"] = new EnemyArchetype { Ja = "重装兵", Hp = 420, Speed = 400, Range = 1000, Atk = 18, IntervalS = 1.5m, Def = 30, Leak = 2, HitRadius = 350, Stops = true };
            t["archer"] = new EnemyArchetype { Ja = "弓兵", Hp = 90, Speed = 600, Range = 3500, Atk = 10, IntervalS = 1.5m, Def = 0, Leak = 1, HitRadius = 250, Stops = true, Ranged = true };
            t["mage"] = new EnemyArchetype { Ja = "魔導士", Hp = 110, Speed = 500, Range = 3000, Atk = 12, IntervalS = 2.0m, Def = 0, Leak = 1, HitRadius = 250, Stops = true, Ranged = true, Splash = 1000 };
            t["shaman"] = new EnemyArchetype
            {
                Ja = "祈祷師", Hp = 100, Speed = 500, Range = 2500, Atk = 0, IntervalS = 3.0m, Def = 0, Leak = 1, HitRadius = 250, Stops = true, Ranged = true,
                Special = new EnemySpecial { Kind = EnemySpecial.HealPulse, EveryS = 3, Radius = 2000, Amount = 15 }
            };
            t["flyer"] = new EnemyArchetype { Ja = "飛竜の子", Hp = 80, Speed = 900, Range = 900, Atk = 6, IntervalS = 1.0m, Def = 0, Leak = 1, HitRadius = 250, Stops = false, Flying = true };
            t["boss_gate"] = new EnemyArchetype
            {
                Ja = "門番", Hp = 4000, Speed = 300, Range = 1200, Atk = 45, IntervalS = 2.0m, Def = 20, Leak = 10, HitRadius = 600, Stops = false, Boss = true,
                Special = new EnemySpecial { Kind = EnemySpecial.StunPulse, EveryS = 10, Radius = 1500, Sec = 1.5m }
            };
            t["boss_dragon"] = new EnemyArchetype { Ja = "黒竜", Hp = 7000, Speed = 350, Range = 4000, Atk = 30, IntervalS = 2.5m, Def = 10, Leak = 10, HitRadius = 700, Stops = false, Boss = true, Ranged = true, Splash = 1500 };
            t["boss_lord"] = new EnemyArchetype
            {
                Ja = "魔王", Hp = 12000, Speed = 300, Range = 2500, Atk = 50, IntervalS = 2.0m, Def = 25, Leak = 20, HitRadius = 700, Stops = false, Boss = true,
                Special = new EnemySpecial { Kind = EnemySpecial.Summon, EveryS = 15, Enemy = "grunt", Count = 4 }
            };
            return t;
        }
    }

    /// <summary>Special ability of an archetype (30-content-format §7.2).</summary>
    public sealed class EnemySpecial
    {
        public const string StunPulse = "stun_pulse";
        public const string Summon = "summon";
        public const string HealPulse = "heal_pulse";

        [JsonProperty("kind")] public string Kind { get; set; } = "";
        [JsonProperty("every_s")] public decimal EveryS { get; set; }
        [JsonProperty("radius", NullValueHandling = NullValueHandling.Ignore)] public int? Radius { get; set; }
        [JsonProperty("sec", NullValueHandling = NullValueHandling.Ignore)] public decimal? Sec { get; set; }
        [JsonProperty("enemy", NullValueHandling = NullValueHandling.Ignore)] public string Enemy { get; set; }
        [JsonProperty("count", NullValueHandling = NullValueHandling.Ignore)] public int? Count { get; set; }
        [JsonProperty("amount", NullValueHandling = NullValueHandling.Ignore)] public int? Amount { get; set; }

        public EnemySpecial Clone() => (EnemySpecial)MemberwiseClone();
    }

    /// <summary>Lua execution limits (20-lua-api §5).</summary>
    public sealed class LuaLimits
    {
        [JsonProperty("instr_limit")] public int InstrLimit { get; set; } = 100000;
        [JsonProperty("calls_limit")] public int CallsLimit { get; set; } = 64;
        [JsonProperty("targets_limit")] public int TargetsLimit { get; set; } = 200;
        [JsonProperty("after_limit")] public int AfterLimit { get; set; } = 8;
        [JsonProperty("log_limit")] public int LogLimit { get; set; } = 3;
        [JsonProperty("log_chars")] public int LogChars { get; set; } = 40;
        [JsonProperty("source_max_bytes")] public int SourceMaxBytes { get; set; } = 16384;
        /// <summary>Max length of a string.rep result (20-lua-api §5). (proposed, additive)</summary>
        [JsonProperty("string_rep_max")] public int StringRepMax { get; set; } = 1000;
    }

    public sealed class ItemCaps
    {
        [JsonProperty("stat_delta_min")] public int StatDeltaMin { get; set; } = -3;
        [JsonProperty("stat_delta_max")] public int StatDeltaMax { get; set; } = 3;
        [JsonProperty("stat_positive_sum_max")] public int StatPositiveSumMax { get; set; } = 4;
    }
}
