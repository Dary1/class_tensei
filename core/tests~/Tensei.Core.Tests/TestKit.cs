using System;
using System.Collections.Generic;
using System.Text;

namespace Tensei.Core.Tests
{
    /// <summary>Builders for stages and bundles used by the core tests (and the golden generator).</summary>
    public static class Kit
    {
        /// <summary>
        /// Builds an 18×18 stage: keep-out ring, a lane through the given waypoints (cells, 4-connected
        /// orthogonal segments), E at the first waypoint (must be on the ring), a 2×2 temple whose top-left is
        /// <paramref name="templeCol"/>,<paramref name="templeRow"/>; the last waypoint must be a temple cell.
        /// Extra lanes may be given as further waypoint lists sharing the entrance.
        /// </summary>
        public static StageSpec Stage(string id, int templeCol, int templeRow, params int[][][] lanes)
        {
            var grid = new char[18, 18];
            for (int r = 0; r < 18; r++)
                for (int c = 0; c < 18; c++)
                {
                    bool ring = r == 0 || c == 0 || r == 17 || c == 17;
                    bool corner = (c <= 1 || c >= 16) && (r <= 1 || r >= 16);
                    grid[r, c] = ring || corner ? '~' : '.';
                }
            for (int r = templeRow; r < templeRow + 2; r++)
                for (int c = templeCol; c < templeCol + 2; c++) grid[r, c] = 'T';
            var stage = new StageSpec { Id = id, Act = 1, Index = 1, Name = "テスト", Theme = "plains" };
            char laneId = 'A';
            foreach (var wps in lanes)
            {
                var cells = Path(wps);
                foreach (var cell in cells)
                {
                    char cur = grid[cell[1], cell[0]];
                    if (cur != 'T') grid[cell[1], cell[0]] = '=';
                }
                grid[cells[0][1], cells[0][0]] = 'E';
                stage.Map.Lanes.Add(new LaneSpec { Id = laneId.ToString(), Cells = cells });
                laneId++;
            }
            for (int r = 0; r < 18; r++)
            {
                var sb = new StringBuilder();
                for (int c = 0; c < 18; c++) sb.Append(grid[r, c]);
                stage.Map.Rows.Add(sb.ToString());
            }
            return stage;
        }

        public static List<int[]> Path(int[][] waypoints)
        {
            var cells = new List<int[]> { new[] { waypoints[0][0], waypoints[0][1] } };
            for (int i = 1; i < waypoints.Length; i++)
            {
                int c = cells[cells.Count - 1][0], r = cells[cells.Count - 1][1];
                int tc = waypoints[i][0], tr = waypoints[i][1];
                if (c != tc && r != tr) throw new ArgumentException("waypoints must be orthogonal");
                while (c != tc || r != tr)
                {
                    c += Math.Sign(tc - c);
                    r += Math.Sign(tr - r);
                    cells.Add(new[] { c, r });
                }
            }
            return cells;
        }

        /// <summary>Straight lane along row 8 from E (0,8) to the temple at cols 14–15, rows 8–9 (15 cells, 14000 lu).</summary>
        public static StageSpec Straight(string id = "t-straight")
            => Stage(id, 14, 8, new[] { new[] { 0, 8 }, new[] { 14, 8 } });

        /// <summary>
        /// Snake lane of 42 cells (41000 lu) like stage 1-1 of 10-game-rules §19: E(2,0) down to row 12, right to col 6,
        /// up to row 2, right to col 10, down to row 11, right to the temple at (12..13, 11..12).
        /// </summary>
        public static StageSpec Snake(string id = "t-snake")
            => Stage(id, 12, 11, new[] { new[] { 2, 0 }, new[] { 2, 12 }, new[] { 6, 12 }, new[] { 6, 2 }, new[] { 10, 2 }, new[] { 10, 11 }, new[] { 12, 11 } });

        /// <summary>Fork: lane A straight along row 8, lane B detours via row 4.</summary>
        public static StageSpec Fork(string id = "t-fork")
            => Stage(id, 14, 8,
                new[] { new[] { 0, 8 }, new[] { 14, 8 } },
                new[] { new[] { 0, 8 }, new[] { 3, 8 }, new[] { 3, 4 }, new[] { 12, 4 }, new[] { 12, 8 }, new[] { 14, 8 } });

        public static UnitSpec Unit(string id, int hp = 5, int atk = 5, int range = 5, int speed = 5, int cooldownTicks = 120, params string[] items)
        {
            return new UnitSpec
            {
                Id = id, Nickname = id, Name = id + "の兵", Revision = "test",
                Stats = new StatBlock(hp, atk, range, speed),
                Equipped = new List<string>(items),
                Skill = new SkillSpec { Name = "skill", CooldownTicks = cooldownTicks, Trigger = new TriggerSpec { Kind = "enemy_in_range" } },
            };
        }

        public static Placement At(string unit, decimal colCells, decimal rowCells, int facing = 0)
            => new Placement { Unit = unit, X = Units.CellsToLu(colCells), Y = Units.CellsToLu(rowCells), Facing = facing };

        public static SpawnGroup Group(string enemy, int count, decimal atS = 0, decimal intervalS = 1, string lane = "A", int level = 1)
            => new SpawnGroup { Enemy = enemy, Count = count, AtS = atS, IntervalS = intervalS, Lane = lane, Level = level };

        /// <summary>Bundle with units sorted by id and their placements.</summary>
        public static SimBundle Bundle(StageSpec stage, IEnumerable<(UnitSpec unit, Placement at)> units, params SpawnGroup[] groups)
        {
            var b = new SimBundle { Mode = "test", WaveId = 1, Stage = stage, CoreCommit = "test", LibraryHash = "0000000000000000" };
            var list = new List<(UnitSpec, Placement)>(units);
            list.Sort((a, c) => string.CompareOrdinal(a.Item1.Id, c.Item1.Id));
            foreach (var (u, p) in list) { b.Units.Add(u); b.Placements.Add(p); }
            foreach (var g in groups) stage.Groups.Add(g);
            return b;
        }

        public static Simulation Sim(SimBundle b, IScriptHost host = null) => new Simulation(b, host ?? NullScriptHost.Instance);

        public static void Run(Simulation s, int ticks)
        {
            for (int i = 0; i < ticks && s.Phase == SimPhase.Running; i++) s.Step();
        }

        public static List<SimEvent> RunCollect(Simulation s, int ticks)
        {
            var all = new List<SimEvent>();
            for (int i = 0; i < ticks && s.Phase == SimPhase.Running; i++) { s.Step(); all.AddRange(s.DrainEvents()); }
            return all;
        }
    }

    /// <summary>
    /// A C# script host for core tests: skills and item hooks are delegates acting through SimWorld primitives.
    /// Lets the core rules (cooldown, triggers, hooks, tick order) be tested before / independently of Lua.
    /// </summary>
    public sealed class DelegateHost : IScriptHost
    {
        public SimWorld World;
        public readonly Dictionary<string, Action<SimWorld, UnitState>> Skills = new Dictionary<string, Action<SimWorld, UnitState>>();
        /// <summary>key = item id + "/" + hook.</summary>
        public readonly Dictionary<string, Action<SimWorld, UnitState, EntityRef, int>> Hooks = new Dictionary<string, Action<SimWorld, UnitState, EntityRef, int>>();
        public readonly List<string> Calls = new List<string>();
        private readonly List<(int tick, long seq, Action action)> _deferred = new List<(int, long, Action)>();
        private long _seq;

        public void Attach(SimWorld world) { World = world; }
        public bool HasSkill(int slot) => Skills.ContainsKey(World.Units[slot].Id);
        public void CastSkill(int slot)
        {
            var u = World.Units[slot];
            Calls.Add(World.Tick + ":cast:" + u.Id);
            Skills[u.Id](World, u);
        }
        public bool HasItemHook(int slot, int equipIndex, string hook) => Hooks.ContainsKey(World.Units[slot].Items[equipIndex].Id + "/" + hook);
        public void RunItemHook(int slot, int equipIndex, string hook, EntityRef arg, int amount)
        {
            var u = World.Units[slot];
            var key = u.Items[equipIndex].Id + "/" + hook;
            Calls.Add(World.Tick + ":" + hook + ":" + u.Id + ":" + arg + ":" + amount);
            Hooks[key](World, u, arg, amount);
        }
        public void After(int ticks, Action a) => _deferred.Add((World.Tick + ticks, ++_seq, a));
        public void RunDeferred(int tick)
        {
            var due = _deferred.FindAll(d => d.tick == tick);
            due.Sort((a, b) => a.seq.CompareTo(b.seq));
            _deferred.RemoveAll(d => d.tick == tick);
            foreach (var d in due) { Calls.Add(tick + ":deferred"); d.action(); }
        }
        public bool TryEvaluateTrigger(int slot, TriggerSpec trigger, out bool satisfied)
        {
            satisfied = trigger.Kind == "test_always";
            return trigger.Kind == "test_always";
        }
        public void Dispose() { }
    }
}
