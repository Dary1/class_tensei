using System;
using Lu = Tensei.Core.Units;
using System.Collections.Generic;
using Geo = Tensei.Core.Geometry;

namespace Tensei.Core
{
    /// <summary>Built-in selector names (10-game-rules §7, 20-lua-api §3).</summary>
    public static class SelectorNames
    {
        public const string MostAdvanced = "most_advanced";
        public const string LeastAdvanced = "least_advanced";
        public const string Nearest = "nearest";
        public const string Farthest = "farthest";
        public const string Strongest = "strongest";
        public const string Weakest = "weakest";
        public const string Boss = "boss";
        public const string Ranged = "ranged";
        public const string LowestHpPct = "lowest_hp_pct";
        public const string Self = "self";
        public const string All = "all";
        public const string Down = "down";
        /// <summary>Enemies with range ≥ this are "ranged".</summary>
        public const int RangedThreshold = 2000;
        public static readonly string[] EnemySide = { MostAdvanced, LeastAdvanced, Nearest, Farthest, Strongest, Weakest, Boss, Ranged, All };
        public static readonly string[] AllySide = { Nearest, Farthest, LowestHpPct, Self, All, Down };
    }

    public sealed partial class SimWorld
    {
        // ------------------------------------------------------------------ lookup

        public UnitState UnitBySlot(int slot) => slot >= 0 && slot < _units.Count ? _units[slot] : null;

        public UnitState UnitOf(EntityRef e) => e.IsUnit ? UnitBySlot(e.Id) : null;

        /// <summary>Enemy on the board by spawn id (binary search), or the enemy whose on_kill hooks are running.</summary>
        public EnemyState EnemyById(int spawnId)
        {
            int lo = 0, hi = _enemies.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int id = _enemies[mid].SpawnId;
                if (id == spawnId) return _enemies[mid];
                if (id < spawnId) lo = mid + 1; else hi = mid - 1;
            }
            if (_deadEnemyForHook != null && _deadEnemyForHook.SpawnId == spawnId) return _deadEnemyForHook;
            return null;
        }

        public EnemyState EnemyOf(EntityRef e) => e.IsEnemy ? EnemyById(e.Id) : null;

        public UnitState UnitById(string studentId)
        {
            foreach (var u in _units) if (u.Id == studentId) return u;
            return null;
        }

        // ------------------------------------------------------------------ queries (library)

        /// <summary>Units in slot order (living, or all when <paramref name="includeDown"/>).</summary>
        public void QueryUnits(List<EntityRef> output, bool includeDown)
        {
            foreach (var u in _units) if (includeDown || u.Alive) output.Add(EntityRef.Unit(u.Slot));
        }

        /// <summary>Living enemies in spawn_id order.</summary>
        public void QueryEnemies(List<EntityRef> output)
        {
            foreach (var e in _enemies) if (e.Alive) output.Add(EntityRef.Enemy(e.SpawnId));
        }

        public bool IsAlive(EntityRef e)
        {
            if (e.IsUnit) { var u = UnitOf(e); return u != null && u.Alive; }
            if (e.IsEnemy) { var x = EnemyOf(e); return x != null && x.Alive; }
            return false;
        }

        public int HpOf(EntityRef e) => e.IsUnit ? (UnitOf(e)?.Hp ?? 0) : e.IsEnemy ? (EnemyOf(e)?.Hp ?? 0) : e.Kind == EntityKind.Temple ? TempleHp : 0;
        public int MaxHpOf(EntityRef e) => e.IsUnit ? (UnitOf(e)?.MaxHp ?? 0) : e.IsEnemy ? (EnemyOf(e)?.MaxHp ?? 0) : e.Kind == EntityKind.Temple ? TempleMaxHp : 0;
        public bool IsBoss(EntityRef e) => EnemyOf(e)?.IsBoss ?? false;
        public bool IsRanged(EntityRef e) { var x = EnemyOf(e); return x != null && x.Archetype.Range >= SelectorNames.RangedThreshold; }
        public int FacingOf(EntityRef unit) => UnitOf(unit)?.Facing ?? 0;

        public bool TryPosition(EntityRef e, out int x, out int y)
        {
            if (e.IsUnit) { var u = UnitOf(e); if (u != null) { x = u.X; y = u.Y; return true; } }
            else if (e.IsEnemy) { var en = EnemyOf(e); if (en != null) { x = en.X; y = en.Y; return true; } }
            else if (e.Kind == EntityKind.Temple) { x = Geometry.TempleX; y = Geometry.TempleY; return true; }
            x = 0; y = 0;
            return false;
        }

        public void PositionOf(EntityRef e, out int x, out int y) => TryPosition(e, out x, out y);

        public int HitRadiusOf(EntityRef e)
        {
            if (e.IsUnit) return Rules.UnitHitRadius;
            var en = EnemyOf(e);
            return en != null ? en.Archetype.HitRadius : 0;
        }

        /// <summary>Remaining distance to the temple in lu (10-game-rules §7).</summary>
        public int RemainingOf(EntityRef e)
        {
            var en = EnemyOf(e);
            return en == null ? 0 : Remaining(en);
        }

        public int Remaining(EnemyState e)
        {
            if (!e.Flying && !e.Stationary && e.Lane >= 0 && e.Lane < Geometry.Lanes.Count)
                return Geometry.Lanes[e.Lane].Length - e.Progress;
            if (!Geometry.HasTemple) return 0;
            return (int)IntMath.Isqrt(IntMath.Dist2(e.X, e.Y, Geometry.TempleX, Geometry.TempleY));
        }

        public long Distance2(EntityRef a, EntityRef b)
        {
            if (!TryPosition(a, out int ax, out int ay) || !TryPosition(b, out int bx, out int by)) return long.MaxValue;
            return IntMath.Dist2(ax, ay, bx, by);
        }

        // ------------------------------------------------------------------ selectors (total orders; ties → id ascending)

        /// <summary>First enemy of a built-in enemy selector within range (+ hit radius), or null.</summary>
        public EnemyState FirstEnemy(string selector, int cx, int cy, int rangeLu)
        {
            if (selector == SelectorNames.MostAdvanced)
            {
                // hot path (every basic attack): linear minimum, no allocation; same order as SelectEnemies
                EnemyState best = null;
                int bestRem = 0;
                foreach (var e in _enemies)
                {
                    if (!e.Alive) continue;
                    if (rangeLu >= 0 && !Geo.CircleTouches(cx, cy, rangeLu, e.X, e.Y, e.Archetype.HitRadius)) continue;
                    int rem = Remaining(e);
                    if (best == null || rem < bestRem) { best = e; bestRem = rem; } // spawn_id ascending: first wins ties
                }
                return best;
            }
            var tmp = new List<EnemyState>();
            if (!SelectEnemies(selector, cx, cy, rangeLu, tmp)) return null;
            return tmp.Count > 0 ? tmp[0] : null;
        }

        /// <summary>
        /// Living enemies within <paramref name="rangeLu"/> of (cx, cy) (entity hit radius touching; rangeLu &lt; 0 =
        /// whole board) in the order of a built-in selector. Returns false for an unknown selector name.
        /// </summary>
        public bool SelectEnemies(string selector, int cx, int cy, int rangeLu, List<EnemyState> output)
        {
            int start = output.Count;
            bool bossOnly = selector == SelectorNames.Boss, rangedOnly = selector == SelectorNames.Ranged;
            switch (selector)
            {
                case SelectorNames.MostAdvanced: case SelectorNames.LeastAdvanced: case SelectorNames.Nearest:
                case SelectorNames.Farthest: case SelectorNames.Strongest: case SelectorNames.Weakest:
                case SelectorNames.Boss: case SelectorNames.Ranged: case SelectorNames.All:
                    break;
                default:
                    return false;
            }
            foreach (var e in _enemies)
            {
                if (!e.Alive) continue;
                if (bossOnly && !e.IsBoss) continue;
                if (rangedOnly && e.Archetype.Range < SelectorNames.RangedThreshold) continue;
                if (rangeLu >= 0 && !Geo.CircleTouches(cx, cy, rangeLu, e.X, e.Y, e.Archetype.HitRadius)) continue;
                output.Add(e);
            }
            int count = output.Count - start;
            if (count <= 1) return true;
            Comparison<EnemyState> cmp;
            switch (selector)
            {
                case SelectorNames.LeastAdvanced: cmp = (a, b) => Then(Remaining(b).CompareTo(Remaining(a)), a, b); break;
                case SelectorNames.Nearest: cmp = (a, b) => Then(IntMath.Dist2(cx, cy, a.X, a.Y).CompareTo(IntMath.Dist2(cx, cy, b.X, b.Y)), a, b); break;
                case SelectorNames.Farthest: cmp = (a, b) => Then(IntMath.Dist2(cx, cy, b.X, b.Y).CompareTo(IntMath.Dist2(cx, cy, a.X, a.Y)), a, b); break;
                case SelectorNames.Strongest: cmp = (a, b) => Then(b.MaxHp.CompareTo(a.MaxHp), a, b); break;
                case SelectorNames.Weakest: cmp = (a, b) => Then(a.Hp.CompareTo(b.Hp), a, b); break;
                default: cmp = (a, b) => Then(Remaining(a).CompareTo(Remaining(b)), a, b); break; // most advanced
            }
            output.Sort(start, count, Comparer<EnemyState>.Create(cmp));
            return true;
        }

        private static int Then(int primary, EnemyState a, EnemyState b) => primary != 0 ? primary : a.SpawnId.CompareTo(b.SpawnId);

        /// <summary>
        /// Allies for a built-in ally selector, measured from <paramref name="casterSlot"/> (range: hit radius touching;
        /// rangeLu &lt; 0 = whole board). nearest/farthest exclude the caster. Returns false for an unknown name.
        /// </summary>
        public bool SelectUnits(string selector, int casterSlot, int rangeLu, List<UnitState> output)
        {
            var c = UnitBySlot(casterSlot);
            if (c == null) return true;
            int start = output.Count;
            int hr = Rules.UnitHitRadius;
            switch (selector)
            {
                case SelectorNames.Self:
                    if (c.Alive) output.Add(c);
                    return true;
                case SelectorNames.Nearest: case SelectorNames.Farthest: case SelectorNames.LowestHpPct:
                case SelectorNames.All: case SelectorNames.Down:
                    break;
                default:
                    return false;
            }
            bool wantDown = selector == SelectorNames.Down;
            foreach (var u in _units)
            {
                if (wantDown ? !u.Down : !u.Alive) continue;
                if ((selector == SelectorNames.Nearest || selector == SelectorNames.Farthest) && u.Slot == casterSlot) continue;
                if (rangeLu >= 0 && !Geo.CircleTouches(c.X, c.Y, rangeLu, u.X, u.Y, hr)) continue;
                output.Add(u);
            }
            int count = output.Count - start;
            if (count <= 1) return true;
            Comparison<UnitState> cmp;
            switch (selector)
            {
                case SelectorNames.Nearest: cmp = (a, b) => ThenSlot(IntMath.Dist2(c.X, c.Y, a.X, a.Y).CompareTo(IntMath.Dist2(c.X, c.Y, b.X, b.Y)), a, b); break;
                case SelectorNames.Farthest: cmp = (a, b) => ThenSlot(IntMath.Dist2(c.X, c.Y, b.X, b.Y).CompareTo(IntMath.Dist2(c.X, c.Y, a.X, a.Y)), a, b); break;
                case SelectorNames.LowestHpPct: cmp = (a, b) => ThenSlot(((long)a.Hp * 1000 / a.MaxHp).CompareTo((long)b.Hp * 1000 / b.MaxHp), a, b); break;
                default: cmp = (a, b) => a.Slot.CompareTo(b.Slot); break;
            }
            output.Sort(start, count, Comparer<UnitState>.Create(cmp));
            return true;
        }

        private static int ThenSlot(int primary, UnitState a, UnitState b) => primary != 0 ? primary : a.Slot.CompareTo(b.Slot);
    }
}
