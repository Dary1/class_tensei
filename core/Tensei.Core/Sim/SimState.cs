using System.Collections.Generic;

namespace Tensei.Core
{
    /// <summary>Per-unit mutable state.</summary>
    public sealed class UnitState
    {
        public int Slot { get; internal set; }
        public UnitSpec Spec { get; internal set; }
        public string Id => Spec.Id;
        public int X { get; internal set; }
        public int Y { get; internal set; }
        public int ScannedX { get; internal set; }
        public int ScannedY { get; internal set; }
        public bool Misplaced { get; internal set; }
        public int Facing { get; internal set; }
        public int Hp { get; internal set; }
        public int MaxHp { get; internal set; }
        /// <summary>Effective stat points after item deltas and clamping.</summary>
        public StatBlock Points { get; internal set; } = new StatBlock();
        public int BaseAtk { get; internal set; }
        public int BaseRange { get; internal set; }
        public int BaseInterval { get; internal set; }
        public bool Down { get; internal set; }
        public int DownTimer { get; internal set; }
        public int CooldownTicks { get; internal set; }
        public int CdRemaining { get; internal set; }
        public int AttackTimer { get; internal set; }
        public bool SkillStopped { get; internal set; }
        /// <summary>Items equipped, resolved against bundle.items (missing ids skipped), in equip order.</summary>
        public IReadOnlyList<ItemSpec> Items { get; internal set; } = new List<ItemSpec>();
        public List<StatusInstance> Statuses { get; } = new List<StatusInstance>();
        public UnitResult Stats { get; } = new UnitResult();
        /// <summary>Tick of the last on_hurt call (first damage per tick only).</summary>
        internal int HurtTick = -1;
        /// <summary>Alive = not down and hp > 0 (hp ≤ 0 units are skipped for the rest of the tick).</summary>
        public bool Alive => !Down && Hp > 0;
    }

    /// <summary>Per-enemy mutable state.</summary>
    public sealed class EnemyState
    {
        public int SpawnId { get; internal set; }
        public string Type { get; internal set; } = "";
        public int ArchetypeIndex { get; internal set; }
        public EnemyArchetype Archetype { get; internal set; }
        public int Level { get; internal set; }
        /// <summary>Lane index; -1 = flyer or stationary.</summary>
        public int Lane { get; internal set; }
        public bool Flying { get; internal set; }
        public bool Stationary { get; internal set; }
        /// <summary>lu along the lane (walkers) or flown along the straight line (flyers).</summary>
        public int Progress { get; internal set; }
        public int MoveAcc { get; internal set; }
        public int X { get; internal set; }
        public int Y { get; internal set; }
        /// <summary>Flyer path start and total straight-line length.</summary>
        internal int FromX, FromY, FlyTotal;
        public int Hp { get; internal set; }
        public int MaxHp { get; internal set; }
        public int Atk { get; internal set; }
        public int IntervalTicks { get; internal set; }
        public int AttackTimer { get; internal set; }
        public int SpecialTimer { get; internal set; }
        public int SpecialEveryTicks { get; internal set; }
        public bool Dead { get; internal set; }
        public int LastDamageSlot { get; internal set; } = -1;
        public bool IsBoss => Archetype.Boss;
        public List<StatusInstance> Statuses { get; } = new List<StatusInstance>();
        public bool Alive => !Dead && Hp > 0;
    }

    /// <summary>One status instance (10-game-rules §8).</summary>
    public sealed class StatusInstance
    {
        public StatusKey Key { get; internal set; }
        public BuffStat Stat { get; internal set; }
        /// <summary>pct (slow/weaken/mark/buff), raw damage per second (dot), heal per second (hot), remaining amount (shield).</summary>
        public int Value { get; internal set; }
        public int AppliedAt { get; internal set; }
        public int ExpiresAt { get; internal set; }
        public EntityRef Source { get; internal set; }
        /// <summary>Insertion sequence (stable order among equal keys/expiry).</summary>
        public long Seq { get; internal set; }
    }
}
