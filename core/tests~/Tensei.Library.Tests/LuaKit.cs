using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Tensei.Core;

namespace Tensei.Library.Tests
{
    /// <summary>Stage/bundle builders for the library tests (mirrors Tensei.Core.Tests.Kit).</summary>
    public static class LK
    {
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
            var st = new StageSpec { Id = id, Act = 1, Index = 1, Name = "テスト", Theme = "plains" };
            char lid = 'A';
            foreach (var wps in lanes)
            {
                var cells = new List<int[]> { new[] { wps[0][0], wps[0][1] } };
                for (int i = 1; i < wps.Length; i++)
                {
                    int c = cells[cells.Count - 1][0], r = cells[cells.Count - 1][1];
                    while (c != wps[i][0] || r != wps[i][1]) { c += Math.Sign(wps[i][0] - c); r += Math.Sign(wps[i][1] - r); cells.Add(new[] { c, r }); }
                }
                foreach (var cell in cells) if (grid[cell[1], cell[0]] != 'T') grid[cell[1], cell[0]] = '=';
                grid[cells[0][1], cells[0][0]] = 'E';
                st.Map.Lanes.Add(new LaneSpec { Id = lid.ToString(), Cells = cells });
                lid++;
            }
            for (int r = 0; r < 18; r++) { var sb = new StringBuilder(); for (int c = 0; c < 18; c++) sb.Append(grid[r, c]); st.Map.Rows.Add(sb.ToString()); }
            return st;
        }

        /// <summary>Straight lane along row 8 (E at col 0, temple cols 14–15).</summary>
        public static StageSpec Straight() => Stage("l-straight", 14, 8, new[] { new[] { 0, 8 }, new[] { 14, 8 } });

        /// <summary>Lane with a long straight along row 4 and a U-turn ("round corner") around (12, 4)–(12, 10).</summary>
        public static StageSpec Corner() => Stage("l-corner", 3, 12, new[] { new[] { 0, 4 }, new[] { 12, 4 }, new[] { 12, 10 }, new[] { 4, 10 }, new[] { 4, 12 } });

        public static UnitSpec Unit(string id, string lua, int hp = 5, int atk = 5, int range = 5, int speed = 5, int cooldownTicks = 120,
                                    string trigger = "enemy_in_range", Dictionary<string, decimal> ps = null, params string[] items)
        {
            return new UnitSpec
            {
                Id = id, Nickname = id, Name = id, Revision = "t", Stats = new StatBlock(hp, atk, range, speed), Equipped = items.ToList(),
                Skill = new SkillSpec { Name = id + "の技", CooldownTicks = cooldownTicks, Trigger = new TriggerSpec { Kind = trigger }, Params = ps ?? new Dictionary<string, decimal>(), Lua = lua ?? "" },
            };
        }

        public static ItemSpec Item(string id, string lua, params string[] hooks) =>
            new ItemSpec { Id = id, AuthorNickname = id, Name = id + "の品", Hooks = hooks.ToList(), Lua = lua, TimerSec = hooks.Contains("on_timer") ? 2 : 0 };

        public static Placement At(string unit, decimal col, decimal row, int facing = 0) =>
            new Placement { Unit = unit, X = Units.CellsToLu(col), Y = Units.CellsToLu(row), Facing = facing };

        public static SpawnGroup Group(string enemy, int count, decimal at = 0, decimal interval = 1, string lane = "A", int level = 1) =>
            new SpawnGroup { Enemy = enemy, Count = count, AtS = at, IntervalS = interval, Lane = lane, Level = level };

        public static SimBundle Bundle(StageSpec st, IEnumerable<(UnitSpec, Placement)> units, IEnumerable<ItemSpec> items = null, params SpawnGroup[] groups)
        {
            var b = new SimBundle { Mode = "test", Stage = st, LibraryHash = LibraryInfo.Hash, CoreCommit = "test" };
            foreach (var (u, p) in units.OrderBy(x => x.Item1.Id, StringComparer.Ordinal)) { b.Units.Add(u); b.Placements.Add(p); }
            if (items != null) foreach (var i in items.OrderBy(x => x.Id, StringComparer.Ordinal)) b.Items.Add(i);
            foreach (var g in groups) st.Groups.Add(g);
            return b;
        }

        /// <summary>A world with one unit and Lua host, endless (tests drive it).</summary>
        public static (Simulation sim, SimWorld w) Solo(string lua, Dictionary<string, decimal> ps = null, int atk = 5, decimal col = 5.5m, decimal row = 6.5m, int facing = 0, StageSpec st = null, ItemSpec item = null)
        {
            var u = Unit("me", lua, atk: atk, ps: ps, items: item != null ? new[] { item.Id } : new string[0]);
            var b = Bundle(st ?? Straight(), new[] { (u, At("me", col, row, facing)) }, item != null ? new[] { item } : null);
            var sim = new Simulation(b, new LuaScriptHost());
            sim.World.Endless = true;
            return (sim, sim.World);
        }

        public static List<SimEvent> Drain(Simulation s) => s.DrainEvents().ToList();

        public static List<SimEvent> Run(Simulation s, int ticks)
        {
            var l = new List<SimEvent>();
            for (int i = 0; i < ticks && s.Phase == SimPhase.Running; i++) { s.Step(); l.AddRange(s.DrainEvents()); }
            return l;
        }

        public static Dictionary<string, decimal> P(params (string k, decimal v)[] kv) => kv.ToDictionary(x => x.k, x => x.v);
    }
}
