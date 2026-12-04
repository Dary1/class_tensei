using System.Collections.Generic;

namespace Tensei.Core
{
    public sealed partial class SimWorld
    {
        private SimView _view;
        private long _viewVersion = -1;

        // ------------------------------------------------------------------ hashing (10-game-rules §17)

        /// <summary>
        /// Checkpoint k = FNV-1a 64 over (checkpoint k−1 as 8 bytes LE ‖ state bytes). State bytes (all int32 LE):
        /// tick, temple HP, unit count, then per unit in slot order: slot, x, y, facing, hp, down_timer, cd_remaining, attack_timer,
        /// shield total, status count, statuses sorted by (key, expiry, seq) as (key, expiry, value, stat, src kind,
        /// src id); then enemy count and per living enemy in spawn_id order: spawn_id, archetype index, lane, progress,
        /// move_acc, x, y, hp, attack_timer, special_timer, status count, statuses.
        /// </summary>
        private void Checkpoint()
        {
            _checkpoint = StateHash(_checkpoint);
            _checkpointHex.Add(Fnv1a64.Hex(_checkpoint));
        }

        /// <summary>Hash of the current state chained to <paramref name="previous"/> (also used by tests).</summary>
        public ulong StateHash(ulong previous)
        {
            var h = Fnv1a64.Start();
            h.ULong(previous);
            h.Int(Tick);
            h.Int(TempleHp);
            h.Int(_units.Count);
            foreach (var u in _units)
            {
                h.Int(u.Slot);
                h.Int(u.X);
                h.Int(u.Y);
                h.Int(u.Facing);
                h.Int(u.Hp);
                h.Int(u.DownTimer);
                h.Int(u.CdRemaining);
                h.Int(u.AttackTimer);
                h.Int(ShieldTotal(u));
                HashStatuses(ref h, u.Statuses);
            }
            int alive = 0;
            foreach (var e in _enemies) if (!e.Dead) alive++;
            h.Int(alive);
            foreach (var e in _enemies)
            {
                if (e.Dead) continue;
                h.Int(e.SpawnId);
                h.Int(e.ArchetypeIndex);
                h.Int(e.Lane);
                h.Int(e.Progress);
                h.Int(e.MoveAcc);
                h.Int(e.X);
                h.Int(e.Y);
                h.Int(e.Hp);
                h.Int(e.AttackTimer);
                h.Int(e.SpecialTimer);
                HashStatuses(ref h, e.Statuses);
            }
            return h.Value;
        }

        private static void HashStatuses(ref Fnv1a64 h, List<StatusInstance> list)
        {
            h.Int(list.Count);
            if (list.Count == 0) return;
            var sorted = new List<StatusInstance>(list);
            sorted.Sort((a, b) =>
            {
                int c = ((int)a.Key).CompareTo((int)b.Key);
                if (c != 0) return c;
                c = a.ExpiresAt.CompareTo(b.ExpiresAt);
                return c != 0 ? c : a.Seq.CompareTo(b.Seq);
            });
            foreach (var s in sorted)
            {
                h.Int((int)s.Key);
                h.Int(s.ExpiresAt);
                h.Int(s.Value);
                h.Int((int)s.Stat);
                h.Int((int)s.Source.Kind);
                h.Int(s.Source.Id);
            }
        }

        // ------------------------------------------------------------------ result (30-content-format §8)

        private void Finish()
        {
            var r = new WaveResult
            {
                WaveId = Bundle.WaveId,
                BundleSha256 = BundleJson.Sha256(Bundle),
                Outcome = Phase == SimPhase.Won ? WaveResult.Win : WaveResult.Loss,
                TempleHp = TempleHp,
                EndTick = Tick,
                FinalHash = CheckpointHashHex,
                Checkpoints = new List<string>(_checkpointHex),
                Spawned = Spawned,
                Killed = Killed,
                Leaked = Leaked,
            };
            long best = -1;
            foreach (var u in _units)
            {
                r.Placements.Add(new PlacementResult { Unit = u.Id, X = u.X, Y = u.Y, Facing = u.Facing, Misplaced = u.Misplaced });
                var s = u.Stats;
                s.MvpScore = s.Damage + s.Healing + s.Shield + s.Taken;
                r.Units.Add(s);
                if (s.MvpScore > best) { best = s.MvpScore; r.Mvp = u.Id; }
            }
            foreach (var e in _allLogEvents)
            {
                if (r.Log.Count >= WaveResult.MaxLogEntries) break;
                r.Log.Add(ToLogEntry(e));
            }
            foreach (var e in _allLogEvents)
            {
                if (e.Kind != SimEventKind.LuaError) continue;
                r.Errors.Add(new ScriptError { Tick = e.Tick, Unit = e.Unit ?? "", Script = e.Script ?? "", Hook = e.Hook ?? "", Message = e.Text ?? "" });
            }
            r.TextDigestHex = r.TextDigest();   // REQ-0031
            Result = r;
        }

        private LogEntry ToLogEntry(SimEvent e)
        {
            var le = new LogEntry { Tick = e.Tick, Unit = e.Unit };
            switch (e.Kind)
            {
                case SimEventKind.LuaLog: le.Kind = "lua_log"; le.Text = e.Text; break;
                case SimEventKind.LuaWarn: le.Kind = "lua_warn"; le.Text = e.Text; break;
                case SimEventKind.LuaError: le.Kind = "lua_error"; le.Text = e.Text; break;
                case SimEventKind.Down: le.Kind = "down"; break;
                case SimEventKind.Revive: le.Kind = "revive"; break;
                case SimEventKind.Kill: le.Kind = "boss_kill"; le.Enemy = e.EnemyType; break;
                case SimEventKind.Leak: le.Kind = "leak"; le.Enemy = e.EnemyType; le.Amount = e.Amount; break;
            }
            return le;
        }

        // ------------------------------------------------------------------ view

        /// <summary>Snapshot for drawing/tests; cached until the next step or mutation.</summary>
        public SimView BuildView()
        {
            if (_view != null && _viewVersion == Version) return _view;
            var v = new SimView
            {
                Tick = Tick, Phase = Phase, TempleHp = TempleHp, TempleMaxHp = TempleMaxHp,
                Spawned = Spawned, Killed = Killed, Leaked = Leaked, PendingSpawns = PendingSpawns,
            };
            var units = new List<UnitView>(_units.Count);
            foreach (var u in _units)
            {
                var eq = new List<string>();
                foreach (var it in u.Items) eq.Add(it.Id);
                units.Add(new UnitView
                {
                    Slot = u.Slot, Id = u.Id, Name = u.Spec.Name, Nickname = u.Spec.Nickname,
                    X = u.X, Y = u.Y, ScannedX = u.ScannedX, ScannedY = u.ScannedY, Misplaced = u.Misplaced, Facing = u.Facing,
                    Hp = u.Hp, MaxHp = u.MaxHp, Shield = ShieldTotal(u), Down = u.Down, DownTicksLeft = u.DownTimer,
                    CooldownTicks = u.CooldownTicks, CdRemaining = u.CdRemaining, AttackTimer = u.AttackTimer,
                    Atk = EffectiveAtk(u), RangeLu = EffectiveRange(u), IntervalTicks = EffectiveInterval(u),
                    SkillStopped = u.SkillStopped, Equipped = eq, Statuses = StatusViews(u.Statuses),
                });
            }
            v.Units = units;
            var enemies = new List<EnemyView>(_enemies.Count);
            foreach (var e in _enemies)
            {
                if (!e.Alive) continue;
                enemies.Add(new EnemyView
                {
                    SpawnId = e.SpawnId, Type = e.Type, Ja = e.Archetype.Ja, IsBoss = e.IsBoss, Flying = e.Flying, Lane = e.Lane,
                    Progress = e.Progress, Remaining = Remaining(e), X = e.X, Y = e.Y, Hp = e.Hp, MaxHp = e.MaxHp,
                    HitRadius = e.Archetype.HitRadius, Statuses = StatusViews(e.Statuses),
                });
            }
            v.Enemies = enemies;
            _view = v;
            _viewVersion = Version;
            return v;
        }

        private static List<StatusView> StatusViews(List<StatusInstance> list)
        {
            var l = new List<StatusView>(list.Count);
            foreach (var s in list) l.Add(new StatusView { Key = s.Key, Stat = s.Stat, Value = s.Value, ExpiresAt = s.ExpiresAt, Source = s.Source });
            return l;
        }
    }
}
