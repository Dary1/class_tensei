#if TENSEI_CORE
using System;
using System.Collections.Generic;
using Tensei.Core;

namespace Tensei.Cabinet.Sim
{
    /// <summary>
    /// Adapter from the shared deterministic core (<c>Tensei.Core.Simulation</c>, I7) to the renderer's view model.
    /// The same source tree runs on the server (CoreCLR) and here (Unity Mono); verification compares the hashes.
    /// The script-host fallback mirrors the server's CoreWaveEngine exactly (Lua host missing → no scripts), so both
    /// sides compute the same hash in that transitional state.
    /// </summary>
    public sealed class CoreWaveSim : IWaveSim
    {
        readonly Simulation _sim;
        readonly List<EnemyKind> _kinds = new List<EnemyKind>();
        readonly Dictionary<string, int> _kindIndex = new Dictionary<string, int>();

        public static string LibraryHash
        {
            get { try { return Tensei.Library.LibraryInfo.Hash; } catch (Exception) { return "0000000000000000"; } }
        }

        public static string CoreCommit => UnityEngine.Application.version;

        public CoreWaveSim(string bundleJson)
        {
            var bundle = BundleJson.Parse(bundleJson);
            try { _sim = new Simulation(bundle); }
            catch (Exception e) when (e is NotImplementedException || e is InvalidOperationException)
            {
                UnityEngine.Debug.LogWarning("[tensei] Lua host unavailable, running without scripts: " + e.GetType().Name);
                _sim = new Simulation(bundle, NullScriptHost.Instance);
            }
        }

        public int Tick => _sim.Tick;
        public SimOutcome Outcome => _sim.Phase == SimPhase.Running ? SimOutcome.Running : _sim.Phase == SimPhase.Won ? SimOutcome.Won : SimOutcome.Lost;
        public string CheckpointHash => _sim.CheckpointHash;
        /// <summary>Digest of the log and error texts once the wave has ended (REQ-0031); "" before.</summary>
        public string TextDigest => _sim.Result != null ? _sim.Result.TextDigest() : "";
        public bool HasHashes => true;
        public void Step() => _sim.Step();

        static StatusMask Mask(IReadOnlyList<StatusView> s)
        {
            var m = StatusMask.None;
            for (int k = 0; k < s.Count; k++) m |= (StatusMask)(1 << (int)s[k].Key);
            return m;
        }

        int KindOf(EnemyView e)
        {
            if (_kindIndex.TryGetValue(e.Type, out int i)) return i;
            _kinds.Add(new EnemyKind { Id = e.Type, Ja = e.Ja, HitRadius = e.HitRadius, Boss = e.IsBoss, Flying = e.Flying });
            _kindIndex[e.Type] = _kinds.Count - 1;
            return _kinds.Count - 1;
        }

        public void Fill(BoardFrame f)
        {
            var v = _sim.View;
            f.Tick = v.Tick; f.TempleHp = Math.Max(0, v.TempleHp); f.TempleMax = v.TempleMaxHp; f.Kinds = _kinds;
            f.Spawned = v.Spawned; f.Killed = v.Killed; f.Leaked = v.Leaked; f.EnemiesPending = v.PendingSpawns;
            f.UnitCount = Math.Min(BoardFrame.MaxUnits, v.Units.Count);
            for (int k = 0; k < f.UnitCount; k++)
            {
                var u = v.Units[k];
                f.Units[k] = new UnitState
                {
                    Slot = u.Slot, X = u.X, Y = u.Y, Facing = u.Facing, Hp = u.Hp, MaxHp = u.MaxHp, Shield = u.Shield,
                    Down = u.Down, DownTicks = u.DownTicksLeft, ReviveTicks = Math.Max(u.DownTicksLeft, 240),
                    Cd = u.CdRemaining, CdTotal = u.CooldownTicks, Status = Mask(u.Statuses), Misplaced = u.Misplaced,
                    SkillStopped = u.SkillStopped, ScanX = u.ScannedX, ScanY = u.ScannedY, Range = u.RangeLu,
                };
            }
            f.EnemyCount = Math.Min(BoardFrame.MaxEnemies, v.Enemies.Count);
            for (int k = 0; k < f.EnemyCount; k++)
            {
                var e = v.Enemies[k];
                f.Enemies[k] = new EnemyState
                {
                    SpawnId = e.SpawnId, Kind = KindOf(e), X = e.X, Y = e.Y, Hp = e.Hp, MaxHp = e.MaxHp,
                    Status = Mask(e.Statuses), Alive = true,
                };
            }
        }

        public void DrainEvents(List<CabinetEvent> into)
        {
            var evs = _sim.DrainEvents();
            for (int k = 0; k < evs.Count; k++) into.Add(Convert(evs[k]));
        }

        static CabinetEvent Convert(SimEvent e)
        {
            var c = new CabinetEvent
            {
                Kind = EvKinds.Parse(Name(e.Kind)), Tick = e.Tick, Amount = e.Amount, Text = e.Text ?? e.Status,
                UnitSlot = e.Source.IsUnit ? e.Source.Id : -1, EnemyId = e.Source.IsEnemy ? e.Source.Id : -1,
                TargetSlot = e.Target.IsUnit ? e.Target.Id : -1, TargetEnemy = e.Target.IsEnemy ? e.Target.Id : -1,
            };
            // enemy attacks on units arrive as `attack` with an enemy source
            if (c.Kind == EvKind.Attack && c.EnemyId >= 0) c.Kind = EvKind.EnemyAttack;
            // down/revive name the unit in Target (no source): the data-pane log showed 「？が倒れた」 (REQ-0015)
            if ((c.Kind == EvKind.Down || c.Kind == EvKind.Revive) && c.UnitSlot < 0) c.UnitSlot = c.TargetSlot;
            if (c.Kind == EvKind.Kill) { c.EnemyId = c.TargetEnemy >= 0 ? c.TargetEnemy : c.EnemyId; if (e.Boss) c.Text = "boss"; }
            if (c.Kind == EvKind.Leak && c.EnemyId < 0) c.EnemyId = c.TargetEnemy;
            if (c.Kind == EvKind.WaveEnd) c.Outcome = e.Text;
            var s = e.Shape;
            if (s != null)
            {
                c.Shape = s.Kind == "line" ? ShapeKind.Line : s.Kind == "cone" ? ShapeKind.Cone : ShapeKind.Circle;
                c.Sx = s.X; c.Sy = s.Y; c.Sr = s.R ?? 0; c.Slen = s.Len ?? 0; c.Sw = s.W ?? 0; c.Sdir = s.Dir ?? 0; c.Sangle = s.Angle ?? 0;
            }
            return c;
        }

        static string Name(SimEventKind k)
        {
            switch (k)
            {
                case SimEventKind.SkillCast: return "skill_cast";
                case SimEventKind.StatusOn: return "status_on";
                case SimEventKind.StatusOff: return "status_off";
                case SimEventKind.LuaLog: return "lua_log";
                case SimEventKind.LuaWarn: return "lua_warn";
                case SimEventKind.LuaError: return "lua_error";
                case SimEventKind.WaveEnd: return "wave_end";
                default: return k.ToString().ToLowerInvariant();
            }
        }

        public void Dispose() => _sim.Dispose();
    }
}
#endif
