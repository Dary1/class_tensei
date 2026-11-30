using System;
using System.Collections.Generic;
using Tensei.Core;

namespace Tensei.Library
{
    /// <summary>
    /// The only door from extensions (and built-in effects) into the sim (20-lua-api §9): queries, geometry helpers
    /// and the primitive operations. Every operation acts with <see cref="Caster"/> as the source.
    /// New status kinds or rule changes are core changes (teacher only, spec 4.1).
    /// </summary>
    public sealed class WorldApi
    {
        private readonly SimWorld _w;

        public WorldApi(SimWorld world, EntityRef caster)
        {
            _w = world ?? throw new ArgumentNullException(nameof(world));
            Caster = caster;
        }

        public EntityRef Caster { get; }
        /// <summary>Current tick.</summary>
        public int Tick => _w.Tick;
        public RulesConfig Rules => _w.Rules;
        internal SimWorld Sim => _w;

        // ---- queries ----
        public void Units(List<EntityRef> output, bool includeDown = false) => _w.QueryUnits(output, includeDown);
        public void Enemies(List<EntityRef> output) => _w.QueryEnemies(output);
        public bool IsAlive(EntityRef e) => _w.IsAlive(e);
        public int Hp(EntityRef e) => _w.HpOf(e);
        public int MaxHp(EntityRef e) => _w.MaxHpOf(e);
        public bool IsBoss(EntityRef e) => _w.IsBoss(e);
        public bool IsRanged(EntityRef e) => _w.IsRanged(e);
        public bool HasStatus(EntityRef e, StatusKey key) => _w.HasStatus(e, key);
        public void Position(EntityRef e, out int x, out int y) => _w.PositionOf(e, out x, out y);
        public int HitRadius(EntityRef e) => _w.HitRadiusOf(e);
        /// <summary>Remaining distance to the temple (enemies), lu.</summary>
        public int Remaining(EntityRef e) => _w.RemainingOf(e);
        public int Facing(EntityRef unit) => _w.FacingOf(unit);
        public int AtkOf(EntityRef unit) => _w.EffectiveAtk(unit);
        public int RangeOf(EntityRef unit) => _w.EffectiveRange(unit);
        public long Distance2(EntityRef a, EntityRef b) => _w.Distance2(a, b);

        // ---- geometry helpers (10-game-rules §9) ----
        public bool InCircle(int cx, int cy, int r, EntityRef e) => Geometry.InCircle(_w, cx, cy, r, e);
        public bool InLine(int cx, int cy, int dirDeg, int len, int width, EntityRef e) => Geometry.InLine(_w, cx, cy, dirDeg, len, width, e);
        public bool InCone(int cx, int cy, int dirDeg, int r, int angleDeg, EntityRef e) => Geometry.InCone(_w, cx, cy, dirDeg, r, angleDeg, e);

        // ---- operations (return the amount applied / success) ----
        public int ApplyDamage(EntityRef target, int power) => _w.DealDamage(Caster, target, power);
        public int Heal(EntityRef target, int amount) => _w.Heal(Caster, target, amount);
        public int AddShield(EntityRef target, int amount, int ticks) => _w.AddShield(Caster, target, amount, ticks);
        public bool AddStatus(EntityRef target, StatusKey key, int ticks, int value = 0, BuffStat stat = BuffStat.None)
        {
            if (key == StatusKey.Shield) return AddShield(target, value, ticks) > 0;
            return _w.AddStatus(Caster, target, key, ticks, value, stat);
        }
        public bool Knockback(EntityRef target, int lu) => _w.Knockback(Caster, target, lu);
        public bool Cleanse(EntityRef target) => _w.Cleanse(Caster, target);
        public bool CutCooldown(EntityRef target, int pct) => _w.CutCooldown(Caster, target, pct);
        public bool HastenRevive(EntityRef target, int ticks) => _w.HastenRevive(Caster, target, ticks);
        /// <summary>Writes a lua_log line for the caster (≤ 40 chars; counted against the hook's log limit by the library).</summary>
        public void Log(string text) => _w.LogText(Caster, text, null, null);
    }
}
