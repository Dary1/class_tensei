using System;
using Lu = Tensei.Core.Units;
using System.Collections.Generic;
using Geo = Tensei.Core.Geometry;

namespace Tensei.Core
{
    /// <summary>
    /// Mutable world of one wave: the tick loop of 10-game-rules §16 plus public read access and the primitive
    /// operations the library builds effects on (20-lua-api §9 WorldApi). Library-facing; not part of the I7 freeze.
    /// </summary>
    public sealed partial class SimWorld : IDisposable
    {
        public SimBundle Bundle { get; }
        public RulesConfig Rules => Bundle.Rules;
        public IScriptHost Host { get; }
        /// <summary>Next tick to run (the current tick while a step is running).</summary>
        public int Tick { get; private set; }
        public SimPhase Phase { get; private set; }
        public int TempleHp { get; private set; }
        public int TempleMaxHp { get; private set; }
        public StageGeometry Geometry { get; }
        /// <summary>Units in slot order.</summary>
        public IReadOnlyList<UnitState> Units => _units;
        /// <summary>Enemies on the board (incl. ones at hp ≤ 0 until step 6 of the tick), spawn_id ascending.</summary>
        public IReadOnlyList<EnemyState> Enemies => _enemies;
        public WaveResult Result { get; private set; }
        public string CheckpointHashHex => Fnv1a64.Hex(_checkpoint);
        public IReadOnlyList<string> Checkpoints => _checkpointHex;
        /// <summary>Last tick of the wave (time limit), 0-based.</summary>
        public int LastTick { get; private set; }
        /// <summary>Test worlds (student test API): no win/loss/time limit, no stage spawns. Set before the first step.</summary>
        public bool Endless { get; set; }
        /// <summary>The skill_cast event of the cast in progress (the library attaches the first area shape to it).</summary>
        public SimEvent CurrentCast { get; private set; }
        /// <summary>Bumped on every step and mutation (view cache key).</summary>
        public long Version { get; private set; }
        public int Spawned { get; private set; }
        public int Killed { get; private set; }
        public int Leaked { get; private set; }
        /// <summary>Enemies still to come from the stage groups and summon queue.</summary>
        public int PendingSpawns => _schedule.Count - _scheduleNext + _summonQueue.Count;

        private readonly List<UnitState> _units = new List<UnitState>();
        private readonly List<EnemyState> _enemies = new List<EnemyState>();
        private readonly List<SimEvent> _pending = new List<SimEvent>();
        private readonly List<SimEvent> _allLogEvents = new List<SimEvent>();
        private readonly List<string> _checkpointHex = new List<string>();
        private readonly List<SpawnOrder> _schedule = new List<SpawnOrder>();
        private readonly List<SpawnOrder> _summonQueue = new List<SpawnOrder>();
        private readonly List<string> _archetypeIds = new List<string>();
        private readonly Dictionary<string, ItemSpec> _itemsById = new Dictionary<string, ItemSpec>(StringComparer.Ordinal);
        private int _scheduleNext;
        private int _nextSpawnId = 1;
        private long _statusSeq;
        private ulong _checkpoint;
        private bool _started;
        private bool _disposed;
        private readonly int _reviveTicks;
        /// <summary>Enemies that died this tick stay addressable by id during their on_kill hooks.</summary>
        private EnemyState _deadEnemyForHook;

        /// <summary>Defensive cap on enemies per spawn group (validation allows 60).</summary>
        public const int MaxGroupCount = 1000;

        private sealed class SpawnOrder
        {
            public int Tick;
            public int Group;
            public int Index;
            public string Enemy;
            public int Level;
            public int Lane;          // -1 = flyer (or stationary for summons of stationary summoners)
            public bool FromSummon;
            public bool Stationary;
            public bool Flying;
            public int Progress;
            public int X, Y, FromX, FromY, FlyTotal;
        }

        public SimWorld(SimBundle bundle, IScriptHost host)
        {
            Bundle = bundle ?? throw new ArgumentNullException(nameof(bundle));
            Host = host ?? NullScriptHost.Instance;
            if (bundle.Rules == null) bundle.Rules = RulesConfig.CreateDefault();
            if (bundle.Rules.TicksPerSecond != Lu.TicksPerSecond)
                throw new ArgumentException("ticks_per_second must be 20");
            Geometry = new StageGeometry(bundle.Stage);
            Phase = SimPhase.Running;
            TempleMaxHp = bundle.Stage?.TempleHp ?? bundle.Rules.TempleHp;
            TempleHp = TempleMaxHp;
            _reviveTicks = Lu.SecondsToTicks(bundle.Rules.ReviveS);
            _checkpoint = 0;

            foreach (var id in bundle.Rules.Enemies.Keys) _archetypeIds.Add(id);
            _archetypeIds.Sort(StringComparer.Ordinal);
            foreach (var it in bundle.Items)
                if (it != null && !_itemsById.ContainsKey(it.Id)) _itemsById[it.Id] = it;

            for (int i = 1; i < bundle.Units.Count; i++)
                if (string.CompareOrdinal(bundle.Units[i - 1].Id, bundle.Units[i].Id) >= 0)
                    throw new ArgumentException("bundle.units must be sorted by id (ordinal) and unique: " + bundle.Units[i].Id);
            foreach (var spec in bundle.Units) AddUnitInternal(spec, FindPlacement(spec.Id));

            BuildSchedule();
            Host.Attach(this);
        }

        // ------------------------------------------------------------------ setup

        private Placement FindPlacement(string unitId)
        {
            foreach (var p in Bundle.Placements) if (p != null && p.Unit == unitId) return p;
            return null;
        }

        /// <summary>Adds a unit at the next slot (test worlds; production units come from the bundle).
        /// The caller attaches its scripts (the library's test API does).</summary>
        public UnitState AddUnit(UnitSpec spec, Placement placement)
        {
            var u = AddUnitInternal(spec, placement);
            Version++;
            return u;
        }

        /// <summary>Test API: register an extra item so units added later can equip it.</summary>
        public void AddItem(ItemSpec item)
        {
            if (item != null && !_itemsById.ContainsKey(item.Id)) _itemsById[item.Id] = item;
        }

        private UnitState AddUnitInternal(UnitSpec spec, Placement p)
        {
            var r = Rules;
            var u = new UnitState { Slot = _units.Count, Spec = spec };
            int sx = p?.X ?? 0, sy = p?.Y ?? 0;
            u.ScannedX = sx; u.ScannedY = sy;
            bool moved = Geometry.Snap(sx, sy, out int fx, out int fy);
            u.X = fx; u.Y = fy;
            u.Misplaced = moved || p == null;
            u.Facing = Trig.Norm(p?.Facing ?? 0);

            var items = new List<ItemSpec>();
            if (spec.Equipped != null)
                foreach (var id in spec.Equipped)
                {
                    if (items.Count >= r.EquipSlots) break;
                    if (id != null && _itemsById.TryGetValue(id, out var it) && !items.Contains(it)) items.Add(it);
                }
            u.Items = items;

            var st = spec.Stats ?? new StatBlock(5, 5, 5, 5);
            int hp = st.Hp, atk = st.Atk, range = st.Range, speed = st.Speed;
            foreach (var it in items)
            {
                if (it.Stats == null) continue;
                hp += it.Stats.Hp; atk += it.Stats.Atk; range += it.Stats.Range; speed += it.Stats.Speed;
            }
            var pts = new StatBlock(
                IntMath.Clamp(hp, r.StatEffMin, r.StatEffMax), IntMath.Clamp(atk, r.StatEffMin, r.StatEffMax),
                IntMath.Clamp(range, r.StatEffMin, r.StatEffMax), IntMath.Clamp(speed, r.StatEffMin, r.StatEffMax));
            u.Points = pts;
            u.MaxHp = Math.Max(1, r.StatFormula.Hp.Eval(pts.Hp));
            u.Hp = u.MaxHp;
            u.BaseAtk = Math.Max(0, r.StatFormula.Atk.Eval(pts.Atk));
            u.BaseRange = Math.Max(0, r.StatFormula.Range.Eval(pts.Range));
            u.BaseInterval = Math.Max(1, r.StatFormula.Speed.Eval(pts.Speed));
            u.CooldownTicks = Math.Max(0, spec.Skill?.CooldownTicks ?? 0);
            u.CdRemaining = u.CooldownTicks;   // spec 3.5: starts on full cooldown
            u.AttackTimer = 0;
            u.Stats.Id = spec.Id;
            _units.Add(u);
            return u;
        }

        private void BuildSchedule()
        {
            var stage = Bundle.Stage;
            int lastSpawn = 0;
            if (stage != null)
            {
                for (int g = 0; g < stage.Groups.Count; g++)
                {
                    var grp = stage.Groups[g];
                    int count = Math.Min(grp.Count, MaxGroupCount); // validated ≤ 60; defensive cap for hostile bundles
                    for (int i = 0; i < count; i++)
                    {
                        decimal at = Math.Min(grp.AtS, 1000m) + i * Math.Min(Math.Max(grp.IntervalS, 0m), 1000m);
                        int t = at > Lu.MaxWaveTicks ? Lu.MaxWaveTicks : IntMath.RoundToInt(at * Lu.TicksPerSecond);
                        if (t < 0) t = 0;
                        Rules.Enemies.TryGetValue(grp.Enemy ?? "", out var arch);
                        int lane;
                        if (arch != null && arch.Flying) lane = -1;
                        else if (grp.Lane == "alternate") lane = Geometry.Lanes.Count == 0 ? 0 : i % Geometry.Lanes.Count;
                        else lane = Math.Max(0, Geometry.LaneIndex(grp.Lane));
                        _schedule.Add(new SpawnOrder { Tick = t, Group = g, Index = i, Enemy = grp.Enemy, Level = Math.Max(1, grp.Level), Lane = lane });
                        if (t > lastSpawn) lastSpawn = t;
                    }
                }
            }
            _schedule.Sort((a, b) =>
            {
                int c = a.Tick.CompareTo(b.Tick);
                if (c != 0) return c;
                c = a.Group.CompareTo(b.Group);
                return c != 0 ? c : a.Index.CompareTo(b.Index);
            });
            int limit = stage != null && stage.TimeLimitS.HasValue
                ? (stage.TimeLimitS.Value > 600 ? Lu.MaxWaveTicks : Lu.SecondsToTicks(stage.TimeLimitS.Value))
                : lastSpawn + 120 * Lu.TicksPerSecond;
            if (limit > Lu.MaxWaveTicks) limit = Lu.MaxWaveTicks;
            if (limit < 1) limit = 1;
            LastTick = limit - 1;
        }

        // ------------------------------------------------------------------ tick loop (10-game-rules §16)

        /// <summary>Run exactly one tick.</summary>
        public void Step()
        {
            if (Phase != SimPhase.Running || _disposed) return;
            int t = Tick;
            Version++;
            if (!_started)
            {
                _started = true;
                // on_wave_start: tick 0, slot order, items in equip order (20-lua-api §4)
                foreach (var u in _units) RunItemHooks(u, "on_wave_start", EntityRef.None, 0);
            }

            // 1. spawns due at t (group order, index in group), then summons queued last tick
            if (!Endless)
                while (_scheduleNext < _schedule.Count && _schedule[_scheduleNext].Tick <= t)
                    SpawnFromOrder(_schedule[_scheduleNext++]);
            if (_summonQueue.Count > 0)
            {
                var q = new List<SpawnOrder>(_summonQueue);
                _summonQueue.Clear();
                foreach (var o in q) SpawnFromOrder(o);
            }

            // 2. periodic dot/hot + expiry; revive timers; cooldown decrement
            foreach (var u in _units) TickUnitStatuses(u);
            foreach (var e in _enemies) TickEnemyStatuses(e);
            foreach (var u in _units)
            {
                if (u.Down)
                {
                    u.DownTimer--;
                    if (u.DownTimer <= 0) Revive(u);
                }
                if (u.CdRemaining > 0) u.CdRemaining--;
            }

            // 3. deferred Lua callbacks due at t; then item timers (on_timer every timer_sec from tick 0)
            Host.RunDeferred(t);
            foreach (var u in _units)
            {
                if (!u.Alive) continue;
                for (int i = 0; i < u.Items.Count; i++)
                {
                    var it = u.Items[i];
                    if (it.TimerSec <= 0) continue;
                    int period = it.TimerSec * Lu.TicksPerSecond;
                    if (t > 0 && t % period == 0) RunItemHook(u, i, "on_timer", EntityRef.None, 0);
                }
            }

            // 4. units in slot order: skill then basic attack
            foreach (var u in _units) UnitAct(u);

            // 5. enemies in spawn_id order
            for (int i = 0; i < _enemies.Count; i++) EnemyAct(_enemies[i]);

            // 6. resolve deaths (+ on_kill / on_down hooks)
            ResolveDeaths();

            // 7. leaks, then loss / win / time limit
            ResolveLeaksAndEnd();

            // 8. checkpoint every 20 ticks, and once more on the end tick
            if (t % Lu.TicksPerSecond == Lu.TicksPerSecond - 1 || Phase != SimPhase.Running) Checkpoint();

            if (Phase != SimPhase.Running) Finish();
            Tick = t + 1;
        }

        private void SpawnFromOrder(SpawnOrder o)
        {
            if (!Rules.Enemies.TryGetValue(o.Enemy ?? "", out var arch)) return; // validated by the loader
            var e = NewEnemy(o.Enemy, arch, o.Level);
            if (o.FromSummon)
            {
                e.Lane = o.Lane; e.Flying = o.Flying; e.Stationary = o.Stationary; e.Progress = o.Progress;
                e.FromX = o.FromX; e.FromY = o.FromY; e.FlyTotal = o.FlyTotal; e.X = o.X; e.Y = o.Y;
            }
            else if (o.Lane < 0)
            {
                e.Flying = true; e.Lane = -1;
                e.FromX = Geometry.EntranceX; e.FromY = Geometry.EntranceY;
                e.FlyTotal = (int)IntMath.Isqrt(IntMath.Dist2(e.FromX, e.FromY, Geometry.TempleX, Geometry.TempleY));
                e.X = e.FromX; e.Y = e.FromY;
            }
            else
            {
                e.Lane = o.Lane;
                if (o.Lane < Geometry.Lanes.Count) UpdateWalkerPosition(e);
                else { e.X = Geometry.EntranceX; e.Y = Geometry.EntranceY; }
            }
            AddEnemy(e);
        }

        private EnemyState NewEnemy(string type, EnemyArchetype arch, int level)
        {
            var sc = Rules.LevelScaling;
            int l = Math.Max(1, level);
            var e = new EnemyState
            {
                SpawnId = _nextSpawnId++,
                Type = type,
                ArchetypeIndex = _archetypeIds.BinarySearch(type, StringComparer.Ordinal),
                Archetype = arch,
                Level = l,
                MaxHp = Math.Max(1, (int)((long)arch.Hp * (100 + sc.HpPct * (l - 1)) / 100)),
                Atk = Math.Max(0, (int)((long)arch.Atk * (100 + sc.AtkPct * (l - 1)) / 100)),
                IntervalTicks = Math.Max(1, Lu.SecondsToTicks(arch.IntervalS)),
                SpecialEveryTicks = arch.Special != null ? Lu.SecondsToTicks(arch.Special.EveryS) : 0,
            };
            e.Hp = e.MaxHp;
            return e;
        }

        private void AddEnemy(EnemyState e)
        {
            _enemies.Add(e); // spawn ids are increasing, so the list stays sorted by spawn_id
            Spawned++;
            Emit(new SimEvent { Kind = SimEventKind.Spawn, Target = EntityRef.Enemy(e.SpawnId), EnemyType = e.Type, X = e.X, Y = e.Y, Boss = e.IsBoss });
        }

        /// <summary>Test API: put an enemy on the board. lane = null → stationary at (x, y); else walks that lane
        /// from its start (flyers fly from the entrance).</summary>
        public EnemyState SpawnEnemy(string type, int level, int x, int y, string lane, int? hpOverride)
        {
            if (!Rules.Enemies.TryGetValue(type ?? "", out var arch)) throw new ArgumentException("unknown enemy type: " + type);
            var e = NewEnemy(type, arch, level);
            if (hpOverride.HasValue && hpOverride.Value > 0) { e.MaxHp = hpOverride.Value; e.Hp = hpOverride.Value; }
            if (lane == null)
            {
                e.Lane = -1; e.Stationary = true; e.X = x; e.Y = y;
            }
            else if (arch.Flying)
            {
                e.Flying = true; e.Lane = -1;
                e.FromX = Geometry.EntranceX; e.FromY = Geometry.EntranceY;
                e.FlyTotal = (int)IntMath.Isqrt(IntMath.Dist2(e.FromX, e.FromY, Geometry.TempleX, Geometry.TempleY));
                e.X = e.FromX; e.Y = e.FromY;
            }
            else
            {
                int li = Geometry.LaneIndex(lane);
                if (li < 0) throw new ArgumentException("unknown lane: " + lane);
                e.Lane = li;
                UpdateWalkerPosition(e);
            }
            AddEnemy(e);
            Version++;
            return e;
        }

        private void UpdateWalkerPosition(EnemyState e)
        {
            if (e.Flying)
            {
                if (e.FlyTotal <= 0) { e.X = Geometry.TempleX; e.Y = Geometry.TempleY; return; }
                long f = Math.Min(e.Progress, e.FlyTotal);
                e.X = (int)(e.FromX + ((long)Geometry.TempleX - e.FromX) * f / e.FlyTotal);
                e.Y = (int)(e.FromY + ((long)Geometry.TempleY - e.FromY) * f / e.FlyTotal);
                return;
            }
            if (e.Stationary || e.Lane < 0 || e.Lane >= Geometry.Lanes.Count) return;
            Geometry.Lanes[e.Lane].PositionAt(e.Progress, out int x, out int y);
            e.X = x; e.Y = y;
        }

        private int LaneLength(EnemyState e)
        {
            if (e.Flying) return e.FlyTotal;
            if (e.Stationary || e.Lane < 0 || e.Lane >= Geometry.Lanes.Count) return int.MaxValue;
            return Geometry.Lanes[e.Lane].Length;
        }

        // ---- step 2 helpers

        private void TickUnitStatuses(UnitState u)
        {
            if (u.Statuses.Count == 0) return;
            int t = Tick;
            // hot fires at applied+20k while active, including its expiry tick (a 3 s hot heals 3 times)
            for (int i = 0; i < u.Statuses.Count; i++)
            {
                var s = u.Statuses[i];
                if (s.Key != StatusKey.Hot) continue;
                int dt = t - s.AppliedAt;
                if (dt > 0 && dt % Lu.TicksPerSecond == 0 && t <= s.ExpiresAt && u.Alive)
                    HealInternal(s.Source, u, s.Value);
            }
            RemoveExpired(u.Statuses, EntityRef.Unit(u.Slot), t);
        }

        private void TickEnemyStatuses(EnemyState e)
        {
            if (e.Statuses.Count == 0) return;
            int t = Tick;
            for (int i = 0; i < e.Statuses.Count; i++)
            {
                var s = e.Statuses[i];
                if (s.Key != StatusKey.Dot) continue;
                int dt = t - s.AppliedAt;
                if (dt > 0 && dt % Lu.TicksPerSecond == 0 && t <= s.ExpiresAt && e.Alive)
                    DamageEnemyRaw(s.Source, e, s.Value);
            }
            RemoveExpired(e.Statuses, EntityRef.Enemy(e.SpawnId), t);
        }

        private void RemoveExpired(List<StatusInstance> list, EntityRef owner, int t)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                if (s.ExpiresAt > t) continue;
                list.RemoveAt(i--);
                if (!HasKey(list, s.Key))
                    Emit(new SimEvent { Kind = SimEventKind.StatusOff, Target = owner, Status = StatusKeys.Name(s.Key) });
            }
        }

        private static bool HasKey(List<StatusInstance> list, StatusKey k)
        {
            foreach (var s in list) if (s.Key == k) return true;
            return false;
        }

        private void Revive(UnitState u)
        {
            u.Down = false;
            u.DownTimer = 0;
            u.Hp = u.MaxHp;
            u.CdRemaining = u.CooldownTicks;
            u.AttackTimer = 0;
            Emit(new SimEvent { Kind = SimEventKind.Revive, Target = EntityRef.Unit(u.Slot), Unit = u.Id, X = u.X, Y = u.Y });
            RunItemHooks(u, "on_revive", EntityRef.None, 0, allowDown: true);
        }

        // ---- step 4

        private void UnitAct(UnitState u)
        {
            if (!u.Alive) return;
            bool stunned = IsStunned(u.Statuses);
            if (!stunned && u.CdRemaining == 0 && Host.HasSkill(u.Slot) && TriggerSatisfied(u))
                CastSkillNow(u);
            if (!u.Alive) return;
            if (u.AttackTimer > 0) u.AttackTimer--;
            if (stunned || u.AttackTimer > 0) return;
            var target = FirstEnemy(SelectorNames.MostAdvanced, u.X, u.Y, EffectiveRange(u));
            if (target == null) return;
            u.AttackTimer = EffectiveInterval(u);
            var tref = EntityRef.Enemy(target.SpawnId);
            Emit(new SimEvent { Kind = SimEventKind.Attack, Source = EntityRef.Unit(u.Slot), Target = tref });
            DealDamage(EntityRef.Unit(u.Slot), tref, 100);
            RunItemHooks(u, "on_attack", tref, 0);
        }

        /// <summary>Fire the skill: skill_cast event, cast(me), cooldown, on_skill hooks.</summary>
        private void CastSkillNow(UnitState u)
        {
            var ev = new SimEvent { Kind = SimEventKind.SkillCast, Source = EntityRef.Unit(u.Slot), Unit = u.Id, Text = u.Spec.Skill?.Name };
            Emit(ev);
            CurrentCast = ev;
            u.Stats.Casts++;
            try { Host.CastSkill(u.Slot); }
            finally { CurrentCast = null; }
            u.CdRemaining = u.CooldownTicks;
            RunItemHooks(u, "on_skill", EntityRef.None, 0);
        }

        /// <summary>Test API: fire the skill now, ignoring cooldown and trigger (W:cast). Returns false if it cannot fire.</summary>
        public bool ForceCast(int slot)
        {
            var u = UnitBySlot(slot);
            if (u == null || !u.Alive || !Host.HasSkill(slot)) return false;
            CastSkillNow(u);
            Version++;
            return true;
        }

        /// <summary>Test API: run one item hook of the holder for every equipped item that defines it (W:fire).</summary>
        public int FireItemHook(int slot, string hook, EntityRef arg, int amount)
        {
            var u = UnitBySlot(slot);
            if (u == null) return 0;
            int n = 0;
            for (int i = 0; i < u.Items.Count; i++)
                if (Host.HasItemHook(slot, i, hook)) { Host.RunItemHook(slot, i, hook, arg, amount); n++; }
            Version++;
            return n;
        }

        private bool TriggerSatisfied(UnitState u)
        {
            var tr = u.Spec.Skill?.Trigger ?? new TriggerSpec();
            int range = tr.Range.HasValue ? Lu.CellsToLu(tr.Range.Value) : EffectiveRange(u);
            switch (tr.Kind ?? TriggerKinds.EnemyInRange)
            {
                case TriggerKinds.EnemyInRange:
                    return CountEnemiesInRange(u.X, u.Y, range, false) >= 1;
                case TriggerKinds.EnemiesAtLeast:
                    return CountEnemiesInRange(u.X, u.Y, range, false) >= Math.Max(1, tr.Count ?? 1);
                case TriggerKinds.BossInRange:
                    return CountEnemiesInRange(u.X, u.Y, range, true) >= 1;
                case TriggerKinds.AllyHurt:
                {
                    int pct = tr.Pct ?? 50;
                    foreach (var a in _units)
                    {
                        if (!a.Alive) continue;
                        if ((long)a.Hp * 100 >= (long)pct * a.MaxHp) continue;
                        if (Geo.CircleTouches(u.X, u.Y, range, a.X, a.Y, Rules.UnitHitRadius)) return true;
                    }
                    return false;
                }
                case TriggerKinds.Always:
                    return true;
                default:
                    return Host.TryEvaluateTrigger(u.Slot, tr, out bool sat) && sat;
            }
        }

        private int CountEnemiesInRange(int x, int y, int range, bool bossOnly)
        {
            int n = 0;
            foreach (var e in _enemies)
            {
                if (!e.Alive || (bossOnly && !e.IsBoss)) continue;
                if (Geo.CircleTouches(x, y, range, e.X, e.Y, e.Archetype.HitRadius)) n++;
            }
            return n;
        }

        // ---- step 5

        private void EnemyAct(EnemyState e)
        {
            if (!e.Alive) return;
            bool stunned = IsStunned(e.Statuses);
            // special abilities: the timer runs even while stunned; firing needs "not stunned"
            if (e.SpecialEveryTicks > 0)
            {
                e.SpecialTimer++;
                if (e.SpecialTimer >= e.SpecialEveryTicks)
                {
                    e.SpecialTimer = 0;
                    if (!stunned) RunEnemySpecial(e);
                }
            }
            if (stunned) return;
            var target = EnemyTarget(e);
            if (e.AttackTimer > 0) e.AttackTimer--;
            if (target != null && e.Atk > 0 && e.AttackTimer == 0)
            {
                e.AttackTimer = e.IntervalTicks;
                EnemyAttack(e, target);
            }
            if (e.Stationary) return;
            if (target != null && e.Archetype.Stops) return;
            int slow = MaxValue(e.Statuses, StatusKey.Slow);
            int v = e.Archetype.Speed * (100 - slow) / 100;
            if (v <= 0) return;
            e.MoveAcc += v;
            int step = e.MoveAcc / Lu.TicksPerSecond;
            e.MoveAcc %= Lu.TicksPerSecond;
            long np = (long)e.Progress + step;
            int len = LaneLength(e);
            e.Progress = (int)Math.Min(np, len);
            UpdateWalkerPosition(e);
        }

        /// <summary>Enemy target: the taunter (alive, in range; not for bosses; only while
        /// <see cref="RulesConfig.TargetOverrideEffects"/> — a deviation from 仕様 3.6, ratified by the user 2026-11-23) else the nearest living
        /// unit within range (+ unit hit radius); ties → lower slot.</summary>
        private UnitState EnemyTarget(EnemyState e)
        {
            int range = e.Archetype.Range;
            int hr = Rules.UnitHitRadius;
            if (!e.IsBoss && Rules.TargetOverrideEffects)
            {
                foreach (var s in e.Statuses)
                {
                    if (s.Key != StatusKey.Taunt || !s.Source.IsUnit) continue;
                    var tu = UnitBySlot(s.Source.Id);
                    if (tu != null && tu.Alive && Geo.CircleTouches(e.X, e.Y, range, tu.X, tu.Y, hr)) return tu;
                }
            }
            UnitState best = null;
            long bestD = long.MaxValue;
            foreach (var u in _units)
            {
                if (!u.Alive) continue;
                if (!Geo.CircleTouches(e.X, e.Y, range, u.X, u.Y, hr)) continue;
                long d = IntMath.Dist2(e.X, e.Y, u.X, u.Y);
                if (d < bestD) { bestD = d; best = u; }
            }
            return best;
        }

        private void EnemyAttack(EnemyState e, UnitState target)
        {
            var src = EntityRef.Enemy(e.SpawnId);
            int weaken = MaxValue(e.Statuses, StatusKey.Weaken);
            int dmg = Math.Max(1, e.Atk * (100 - weaken) / 100);
            if (e.Archetype.Splash > 0)
            {
                int r = e.Archetype.Splash;
                Emit(new SimEvent { Kind = SimEventKind.Attack, Source = src, Target = EntityRef.Unit(target.Slot), Shape = new ShapeInfo { Kind = "circle", X = target.X, Y = target.Y, R = r } });
                foreach (var u in _units)
                {
                    if (!u.Alive) continue;
                    if (!Geo.CircleTouches(target.X, target.Y, r, u.X, u.Y, Rules.UnitHitRadius)) continue;
                    DamageUnit(src, u, dmg, u == target ? src : EntityRef.None);
                }
            }
            else
            {
                Emit(new SimEvent { Kind = SimEventKind.Attack, Source = src, Target = EntityRef.Unit(target.Slot) });
                DamageUnit(src, target, dmg, src);
            }
        }

        private void RunEnemySpecial(EnemyState e)
        {
            var sp = e.Archetype.Special;
            var src = EntityRef.Enemy(e.SpawnId);
            switch (sp.Kind)
            {
                case EnemySpecial.StunPulse:
                {
                    int r = sp.Radius ?? 1500;
                    int ticks = Lu.SecondsToTicks(sp.Sec ?? 1.5m);
                    Emit(new SimEvent { Kind = SimEventKind.Effect, Source = src, Effect = "stun_pulse", Shape = new ShapeInfo { Kind = "circle", X = e.X, Y = e.Y, R = r } });
                    foreach (var u in _units)
                        if (u.Alive && Geo.CircleTouches(e.X, e.Y, r, u.X, u.Y, Rules.UnitHitRadius))
                            AddStatus(src, EntityRef.Unit(u.Slot), StatusKey.Stun, ticks, 0);
                    break;
                }
                case EnemySpecial.HealPulse:
                {
                    int r = sp.Radius ?? 2000;
                    int amount = sp.Amount ?? 15;
                    Emit(new SimEvent { Kind = SimEventKind.Effect, Source = src, Effect = "heal_pulse", Shape = new ShapeInfo { Kind = "circle", X = e.X, Y = e.Y, R = r } });
                    foreach (var o in _enemies)
                    {
                        if (!o.Alive || !Geo.CircleTouches(e.X, e.Y, r, o.X, o.Y, o.Archetype.HitRadius)) continue;
                        int h = Math.Min(amount, o.MaxHp - o.Hp);
                        if (h <= 0) continue;
                        o.Hp += h;
                        Emit(new SimEvent { Kind = SimEventKind.Heal, Source = src, Target = EntityRef.Enemy(o.SpawnId), Amount = h });
                    }
                    break;
                }
                case EnemySpecial.Summon:
                {
                    int count = sp.Count ?? 4;
                    if (string.IsNullOrEmpty(sp.Enemy) || !Rules.Enemies.ContainsKey(sp.Enemy)) break;
                    Emit(new SimEvent { Kind = SimEventKind.Summon, Source = src, EnemyType = sp.Enemy, Amount = count, X = e.X, Y = e.Y });
                    for (int i = 0; i < count; i++)
                        _summonQueue.Add(new SpawnOrder
                        {
                            Enemy = sp.Enemy, Level = e.Level, Lane = e.Lane, FromSummon = true, Progress = e.Progress,
                            Flying = e.Flying, Stationary = e.Stationary,
                            X = e.X, Y = e.Y, FromX = e.FromX, FromY = e.FromY, FlyTotal = e.FlyTotal,
                        });
                    break;
                }
            }
        }

        // ---- step 6

        private void ResolveDeaths()
        {
            List<EnemyState> dead = null;
            for (int i = 0; i < _enemies.Count; i++)
            {
                var e = _enemies[i];
                if (e.Hp > 0) continue;
                e.Hp = 0;
                e.Dead = true;
                (dead ?? (dead = new List<EnemyState>())).Add(e);
                _enemies.RemoveAt(i--);
                Killed++;
                var killer = e.LastDamageSlot >= 0 ? EntityRef.Unit(e.LastDamageSlot) : EntityRef.None;
                if (killer.IsUnit) _units[killer.Id].Stats.Kills++;
                Emit(new SimEvent
                {
                    Kind = SimEventKind.Kill, Source = killer, Target = EntityRef.Enemy(e.SpawnId), EnemyType = e.Type, X = e.X, Y = e.Y,
                    Boss = e.IsBoss, Unit = killer.IsUnit ? _units[killer.Id].Id : null,
                });
            }
            List<UnitState> downed = null;
            foreach (var u in _units)
            {
                if (u.Down || u.Hp > 0) continue;
                u.Hp = 0;
                u.Down = true;
                u.DownTimer = Math.Max(1, _reviveTicks);
                u.AttackTimer = 0;
                u.Stats.Downs++;
                var owner = EntityRef.Unit(u.Slot);
                var gone = new List<StatusKey>();
                foreach (var s in u.Statuses) if (!gone.Contains(s.Key)) gone.Add(s.Key);
                u.Statuses.Clear();
                foreach (var k in gone) Emit(new SimEvent { Kind = SimEventKind.StatusOff, Target = owner, Status = StatusKeys.Name(k) });
                Emit(new SimEvent { Kind = SimEventKind.Down, Target = owner, Unit = u.Id, Duration = u.DownTimer, X = u.X, Y = u.Y });
                (downed ?? (downed = new List<UnitState>())).Add(u);
            }
            if (dead == null && downed == null) return;
            // item hooks in slot order: on_kill (per enemy, spawn order) then on_down
            foreach (var u in _units)
            {
                if (dead != null && u.Alive)
                    foreach (var e in dead)
                        if (e.LastDamageSlot == u.Slot) RunItemHooks(u, "on_kill", EntityRef.Enemy(e.SpawnId), 0, false, e);
                if (downed != null && downed.Contains(u)) RunItemHooks(u, "on_down", EntityRef.None, 0, true);
            }
        }

        // ---- step 7

        private void ResolveLeaksAndEnd()
        {
            for (int i = 0; i < _enemies.Count; i++)
            {
                var e = _enemies[i];
                if (e.Stationary || e.Progress < LaneLength(e)) continue;
                LeakEnemy(e);
                _enemies.RemoveAt(i--);
            }
            if (Endless) return;
            if (TempleHp <= 0) { End(SimPhase.Lost); return; }
            bool spawnsDone = _scheduleNext >= _schedule.Count && _summonQueue.Count == 0;
            if (spawnsDone && _enemies.Count == 0) { End(SimPhase.Won); return; }
            if (Tick >= LastTick)
            {
                foreach (var e in _enemies) LeakEnemy(e);
                _enemies.Clear();
                End(TempleHp > 0 ? SimPhase.Won : SimPhase.Lost);
            }
        }

        private void LeakEnemy(EnemyState e)
        {
            int leak = e.Archetype.Leak;
            TempleHp -= leak;
            Leaked++;
            e.Dead = true;
            Emit(new SimEvent { Kind = SimEventKind.Leak, Source = EntityRef.Enemy(e.SpawnId), Target = EntityRef.Temple, Amount = leak, EnemyType = e.Type, Boss = e.IsBoss });
        }

        private void End(SimPhase phase)
        {
            Phase = phase;
            Emit(new SimEvent { Kind = SimEventKind.WaveEnd, Text = phase == SimPhase.Won ? WaveResult.Win : WaveResult.Loss, Amount = TempleHp });
        }

        // ------------------------------------------------------------------ hooks

        private void RunItemHooks(UnitState u, string hook, EntityRef arg, int amount, bool allowDown = false, EnemyState deadEnemy = null)
        {
            if (u.Items.Count == 0) return;
            if (!allowDown && !u.Alive) return;
            var prev = _deadEnemyForHook;
            _deadEnemyForHook = deadEnemy;
            try
            {
                for (int i = 0; i < u.Items.Count; i++) RunItemHook(u, i, hook, arg, amount);
            }
            finally { _deadEnemyForHook = prev; }
        }

        private void RunItemHook(UnitState u, int index, string hook, EntityRef arg, int amount)
        {
            if (Host.HasItemHook(u.Slot, index, hook)) Host.RunItemHook(u.Slot, index, hook, arg, amount);
        }

        // ------------------------------------------------------------------ events, errors

        /// <summary>Record an event at the current tick.</summary>
        public void Emit(SimEvent e)
        {
            e.Tick = Tick;
            _pending.Add(e);
            switch (e.Kind)
            {
                case SimEventKind.LuaLog:
                case SimEventKind.LuaWarn:
                case SimEventKind.LuaError:
                case SimEventKind.Down:
                case SimEventKind.Revive:
                case SimEventKind.Leak:
                    _allLogEvents.Add(e);
                    break;
                case SimEventKind.Kill:
                    if (e.Boss) _allLogEvents.Add(e);
                    break;
            }
        }

        public IReadOnlyList<SimEvent> DrainEvents()
        {
            var l = new List<SimEvent>(_pending);
            _pending.Clear();
            return l;
        }

        /// <summary>Library: a script failed (load error, runtime error, limit). Records lua_error; a skill script error marks the skill stopped.</summary>
        public void ReportScriptError(int slot, string script, string hook, string message)
        {
            var u = UnitBySlot(slot);
            string msg = TruncateChars(message ?? "", 200);
            if (u != null)
            {
                u.Stats.LuaErrors++;
                if (script != null && script.StartsWith("skill:", StringComparison.Ordinal)) u.SkillStopped = true;
            }
            Emit(new SimEvent { Kind = SimEventKind.LuaError, Source = u != null ? EntityRef.Unit(slot) : EntityRef.None, Unit = u?.Id, Script = script, Hook = hook, Text = msg });
            Version++;
        }

        /// <summary>Library: an out-of-range value was clamped (lua_warn).</summary>
        public void ReportScriptWarning(int slot, string script, string hook, string message)
        {
            var u = UnitBySlot(slot);
            Emit(new SimEvent { Kind = SimEventKind.LuaWarn, Source = u != null ? EntityRef.Unit(slot) : EntityRef.None, Unit = u?.Id, Script = script, Hook = hook, Text = TruncateChars(message ?? "", 200) });
        }

        /// <summary>me:log(text) — a lua_log line (truncated to rules.lua.log_chars characters).</summary>
        public void LogText(EntityRef unit, string text, string script, string hook)
        {
            var u = unit.IsUnit ? UnitBySlot(unit.Id) : null;
            Emit(new SimEvent { Kind = SimEventKind.LuaLog, Source = unit, Unit = u?.Id, Script = script, Hook = hook, Text = TruncateChars(text ?? "", Rules.Lua.LogChars) });
        }

        /// <summary>Truncate to <paramref name="max"/> Unicode code points (surrogate pairs kept whole).</summary>
        public static string TruncateChars(string s, int max)
        {
            int count = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (count == max) return s.Substring(0, i);
                if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
                count++;
            }
            return s;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Host.Dispose();
        }
    }

    /// <summary>Built-in trigger kinds (10-game-rules §6).</summary>
    public static class TriggerKinds
    {
        public const string EnemyInRange = "enemy_in_range";
        public const string EnemiesAtLeast = "enemies_at_least";
        public const string BossInRange = "boss_in_range";
        public const string AllyHurt = "ally_hurt";
        public const string Always = "always";
        public static readonly string[] All = { EnemyInRange, EnemiesAtLeast, BossInRange, AllyHurt, Always };
    }
}
