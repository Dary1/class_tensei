using System;
using Lu = Tensei.Core.Units;
using System.Collections.Generic;

namespace Tensei.Core
{
    public sealed partial class SimWorld
    {
        /// <summary>Per-key instance cap (10-game-rules §8).</summary>
        public const int MaxInstancesPerKey = 8;
        public const int BuffCapPct = 100;

        // ------------------------------------------------------------------ derived stats

        public static bool IsStunned(List<StatusInstance> list)
        {
            foreach (var s in list) if (s.Key == StatusKey.Stun) return true;
            return false;
        }

        public static int MaxValue(List<StatusInstance> list, StatusKey key)
        {
            int m = 0;
            foreach (var s in list) if (s.Key == key && s.Value > m) m = s.Value;
            return m;
        }

        private static int BuffSum(List<StatusInstance> list, BuffStat stat)
        {
            int sum = 0;
            foreach (var s in list) if (s.Key == StatusKey.Buff && s.Stat == stat) sum += s.Value;
            return sum > BuffCapPct ? BuffCapPct : sum;
        }

        public int EffectiveAtk(UnitState u) => (int)((long)u.BaseAtk * (100 + BuffSum(u.Statuses, BuffStat.Atk)) / 100);
        public int EffectiveRange(UnitState u) => (int)((long)u.BaseRange * (100 + BuffSum(u.Statuses, BuffStat.Range)) / 100);
        public int EffectiveInterval(UnitState u) => Math.Max(1, (int)((long)u.BaseInterval * 100 / (100 + BuffSum(u.Statuses, BuffStat.Speed))));
        public static int ShieldTotal(UnitState u)
        {
            int s = 0;
            foreach (var x in u.Statuses) if (x.Key == StatusKey.Shield) s += x.Value;
            return s;
        }

        public int EffectiveAtk(EntityRef unit) { var u = UnitOf(unit); return u == null ? 0 : EffectiveAtk(u); }
        public int EffectiveRange(EntityRef unit) { var u = UnitOf(unit); return u == null ? 0 : EffectiveRange(u); }

        // ------------------------------------------------------------------ damage (10-game-rules §9)

        /// <summary>Damage with <paramref name="power"/> % of the source's ATK (units) or attack (enemies).
        /// Wrong side / dead target → 0. Returns HP actually removed.</summary>
        public int DealDamage(EntityRef source, EntityRef target, int power)
        {
            if (power <= 0) return 0;
            Version++;
            if (source.IsUnit && target.IsEnemy)
            {
                var e = EnemyOf(target);
                var su = UnitOf(source);
                if (e == null || !e.Alive || su == null) return 0;
                int raw = (int)((long)EffectiveAtk(su) * power / 100);
                return DamageEnemyRaw(source, e, raw);
            }
            if (source.IsEnemy && target.IsUnit)
            {
                var se = EnemyOf(source);
                var u = UnitOf(target);
                if (se == null || u == null || !u.Alive) return 0;
                int weaken = MaxValue(se.Statuses, StatusKey.Weaken);
                int dmg = Math.Max(1, (int)((long)se.Atk * power / 100) * (100 - weaken) / 100);
                return DamageUnit(source, u, dmg, source);
            }
            return 0;
        }

        /// <summary>raw → def → mark → max(1) (floor at every step). Credits damage and kill to a unit source.</summary>
        internal int DamageEnemyRaw(EntityRef source, EnemyState e, int raw)
        {
            if (!e.Alive) return 0;
            long after = (long)raw * (100 - e.Archetype.Def) / 100;
            long marked = after * (100 + MaxValue(e.Statuses, StatusKey.Mark)) / 100;
            int final = (int)Math.Max(1, Math.Min(marked, int.MaxValue));
            int actual = Math.Min(final, e.Hp);
            e.Hp -= actual;
            if (source.IsUnit)
            {
                e.LastDamageSlot = source.Id;
                var su = UnitOf(source);
                if (su != null) su.Stats.Damage += actual;
            }
            Emit(new SimEvent { Kind = SimEventKind.Damage, Source = source, Target = EntityRef.Enemy(e.SpawnId), Amount = actual });
            return actual;
        }

        /// <summary>Damage to a unit: shields absorb first (oldest first), HP never below 0, on_hurt once per tick.</summary>
        internal int DamageUnit(EntityRef source, UnitState u, int dmg, EntityRef attackerForHook)
        {
            if (!u.Alive || dmg <= 0) return 0;
            int rest = dmg;
            for (int i = 0; i < u.Statuses.Count && rest > 0; i++)
            {
                var s = u.Statuses[i];
                if (s.Key != StatusKey.Shield) continue;
                int a = Math.Min(rest, s.Value);
                s.Value -= a;
                rest -= a;
                var caster = UnitOf(s.Source);
                if (caster != null) caster.Stats.Shield += a;
                if (s.Value <= 0)
                {
                    u.Statuses.RemoveAt(i--);
                    if (!HasKey(u.Statuses, StatusKey.Shield))
                        Emit(new SimEvent { Kind = SimEventKind.StatusOff, Target = EntityRef.Unit(u.Slot), Status = "shield" });
                }
            }
            int lost = Math.Min(rest, u.Hp);
            u.Hp -= lost;
            u.Stats.Taken += lost;
            Emit(new SimEvent { Kind = SimEventKind.Damage, Source = source, Target = EntityRef.Unit(u.Slot), Amount = lost, Duration = dmg - rest });
            if (u.HurtTick != Tick && u.Alive)
            {
                u.HurtTick = Tick;
                RunItemHooks(u, "on_hurt", attackerForHook, lost);
            }
            return lost;
        }

        // ------------------------------------------------------------------ heal / shield

        /// <summary>Heal an ally (alive). Returns HP actually restored.</summary>
        public int Heal(EntityRef source, EntityRef target, int amount)
        {
            var u = UnitOf(target);
            if (u == null || !u.Alive || amount <= 0) return 0;
            Version++;
            return HealInternal(source, u, amount);
        }

        private int HealInternal(EntityRef source, UnitState u, int amount)
        {
            int h = Math.Min(amount, u.MaxHp - u.Hp);
            if (h <= 0) return 0;
            u.Hp += h;
            var su = UnitOf(source);
            if (su != null) su.Stats.Healing += h;
            Emit(new SimEvent { Kind = SimEventKind.Heal, Source = source, Target = EntityRef.Unit(u.Slot), Amount = h });
            return h;
        }

        /// <summary>Add a shield instance (total ≤ max HP). Returns the amount added.</summary>
        public int AddShield(EntityRef source, EntityRef target, int amount, int ticks)
        {
            var u = UnitOf(target);
            if (u == null || !u.Alive || amount <= 0 || ticks <= 0) return 0;
            int add = Math.Min(amount, u.MaxHp - ShieldTotal(u));
            if (add <= 0) return 0;
            Version++;
            AddInstance(u.Statuses, StatusKey.Shield, BuffStat.None, add, ticks, source);
            Emit(new SimEvent { Kind = SimEventKind.Shield, Source = source, Target = target, Amount = add, Duration = ticks });
            return add;
        }

        // ------------------------------------------------------------------ statuses (10-game-rules §8)

        /// <summary>
        /// Apply a status. Units accept stun, hot, buff (shield via <see cref="AddShield"/>); enemies accept slow, stun,
        /// dot, weaken, mark, taunt. Bosses: stun → slow 50 % for half the duration, slow ≤ 30 %, immune to taunt.
        /// <paramref name="value"/>: pct (slow/weaken/mark/buff), raw damage per second (dot), heal per second (hot).
        /// </summary>
        public bool AddStatus(EntityRef source, EntityRef target, StatusKey key, int ticks, int value, BuffStat stat = BuffStat.None)
        {
            if (ticks <= 0) return false;
            if (key == StatusKey.Shield) return AddShield(source, target, value, ticks) > 0;
            List<StatusInstance> list;
            bool bossStun = false; // a stun on a boss becomes slow 50 % (exempt from the 30 % slow cap)
            if (target.IsUnit)
            {
                var u = UnitOf(target);
                if (u == null || !u.Alive) return false;
                if (key != StatusKey.Stun && key != StatusKey.Hot && key != StatusKey.Buff) return false;
                if (key == StatusKey.Buff && stat == BuffStat.None) return false;
                list = u.Statuses;
            }
            else if (target.IsEnemy)
            {
                var e = EnemyOf(target);
                if (e == null || !e.Alive) return false;
                if (key != StatusKey.Slow && key != StatusKey.Stun && key != StatusKey.Dot && key != StatusKey.Weaken
                    && key != StatusKey.Mark && key != StatusKey.Taunt) return false;
                if (e.IsBoss)
                {
                    if (key == StatusKey.Taunt) return false;
                    if (key == StatusKey.Stun) { key = StatusKey.Slow; value = 50; ticks = Math.Max(1, ticks / 2); bossStun = true; }
                }
                list = e.Statuses;
            }
            else return false;

            switch (key)
            {
                case StatusKey.Slow:
                    value = IntMath.Clamp(value, 0, 100);
                    if (!bossStun && target.IsEnemy && EnemyOf(target).IsBoss && value > 30) value = 30;
                    break;
                case StatusKey.Weaken: value = IntMath.Clamp(value, 0, 100); break;
                case StatusKey.Mark: value = IntMath.Clamp(value, 0, 1000); break;
                case StatusKey.Buff: value = IntMath.Clamp(value, 0, BuffCapPct); break;
                case StatusKey.Dot:
                case StatusKey.Hot:
                    if (value <= 0) return false;
                    break;
            }
            Version++;
            if (key == StatusKey.Stun)
            {
                StatusInstance cur = null;
                foreach (var s in list) if (s.Key == StatusKey.Stun) { cur = s; break; }
                if (cur != null)
                {
                    int exp = Expiry(ticks);
                    if (exp > cur.ExpiresAt) cur.ExpiresAt = exp;
                    Emit(new SimEvent { Kind = SimEventKind.StatusOn, Source = source, Target = target, Status = "stun", Duration = cur.ExpiresAt - Tick });
                    return true;
                }
            }
            if (key == StatusKey.Taunt)
                for (int i = 0; i < list.Count; i++) if (list[i].Key == StatusKey.Taunt) list.RemoveAt(i--);
            AddInstance(list, key, stat, value, ticks, source);
            Emit(new SimEvent { Kind = SimEventKind.StatusOn, Source = source, Target = target, Status = StatusKeys.Name(key), Duration = ticks, Amount = value });
            return true;
        }

        private void AddInstance(List<StatusInstance> list, StatusKey key, BuffStat stat, int value, int ticks, EntityRef source)
        {
            int n = 0;
            foreach (var s in list) if (s.Key == key) n++;
            if (n >= MaxInstancesPerKey)
            {
                // drop the oldest of that key (list order = insertion order)
                for (int i = 0; i < list.Count; i++) if (list[i].Key == key) { list.RemoveAt(i); break; }
            }
            list.Add(new StatusInstance { Key = key, Stat = stat, Value = value, AppliedAt = Tick, ExpiresAt = Expiry(ticks), Source = source, Seq = ++_statusSeq });
        }

        /// <summary>Tick + ticks, saturating at int.MaxValue: an extension may pass a huge duration (REQ-0030); a wrapped
        /// negative expiry would end the status at once. Equal to Tick + ticks for every value a built-in effect produces.</summary>
        private int Expiry(int ticks) => (int)Math.Min((long)Tick + ticks, int.MaxValue);

        public bool HasStatus(EntityRef e, StatusKey key)
        {
            var list = StatusesOf(e);
            if (list == null) return false;
            foreach (var s in list) if (s.Key == key) return true;
            return false;
        }

        private List<StatusInstance> StatusesOf(EntityRef e)
        {
            if (e.IsUnit) return UnitOf(e)?.Statuses;
            if (e.IsEnemy) return EnemyOf(e)?.Statuses;
            return null;
        }

        // ------------------------------------------------------------------ other primitives

        /// <summary>Push a walking/flying enemy back by <paramref name="lu"/> (≥ 0 progress); bosses and stationary enemies are immune.</summary>
        public bool Knockback(EntityRef source, EntityRef target, int lu)
        {
            var e = EnemyOf(target);
            if (e == null || !e.Alive || e.IsBoss || e.Stationary || lu <= 0) return false;
            Version++;
            e.Progress = Math.Max(0, e.Progress - lu);
            UpdateWalkerPosition(e);
            Emit(new SimEvent { Kind = SimEventKind.Effect, Source = source, Target = target, Effect = "knockback", Amount = lu, X = e.X, Y = e.Y });
            return true;
        }

        /// <summary>Remove stun from an ally.</summary>
        public bool Cleanse(EntityRef source, EntityRef target)
        {
            var u = UnitOf(target);
            if (u == null || !u.Alive) return false;
            bool any = false;
            for (int i = 0; i < u.Statuses.Count; i++)
                if (u.Statuses[i].Key == StatusKey.Stun) { u.Statuses.RemoveAt(i--); any = true; }
            if (any)
            {
                Version++;
                Emit(new SimEvent { Kind = SimEventKind.StatusOff, Source = source, Target = target, Status = "stun" });
            }
            return true;
        }

        /// <summary>Cut <paramref name="pct"/> % of the ally's remaining cooldown.</summary>
        public bool CutCooldown(EntityRef source, EntityRef target, int pct)
        {
            var u = UnitOf(target);
            if (u == null || !u.Alive || pct <= 0) return false;
            Version++;
            u.CdRemaining -= (int)((long)u.CdRemaining * Math.Min(100, pct) / 100);
            Emit(new SimEvent { Kind = SimEventKind.Effect, Source = source, Target = target, Effect = "cooldown_cut", Amount = pct });
            return true;
        }

        /// <summary>Shorten a down ally's revive timer by <paramref name="ticks"/> (never below 1).</summary>
        public bool HastenRevive(EntityRef source, EntityRef target, int ticks)
        {
            var u = UnitOf(target);
            if (u == null || !u.Down || ticks <= 0) return false;
            Version++;
            u.DownTimer = Math.Max(1, u.DownTimer - ticks);
            Emit(new SimEvent { Kind = SimEventKind.Effect, Source = source, Target = target, Effect = "hasten_revive", Amount = ticks });
            return true;
        }
    }
}
