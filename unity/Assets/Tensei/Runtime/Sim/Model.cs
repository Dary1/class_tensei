using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Tensei.Cabinet.Sim
{
    /// <summary>Board geometry constants (10-game-rules §1, 50-unity-client §3).</summary>
    public static class Geo
    {
        public const int ScreenW = 3840, ScreenH = 2160, BoardPx = 2160, PaneX = 2160, PaneW = 1680;
        public const int Cells = 18, CellPx = 120, LuPerCell = 1000, BoardLu = 18000, TicksPerSecond = 20;
        public static float LuToWorldX(long lu) => lu / 1000f;
        public static float LuToWorldY(long lu) => -lu / 1000f;
    }

    public sealed class LaneInfo
    {
        public string Id;
        public int[] Cols, Rows;           // cells in order E → T
        public int Count => Cols.Length;
        public long LengthLu => (Count - 1) * 1000L;
    }

    /// <summary>Stage map as shown on the board (from board_map or a bundle's stage; never contains groups).</summary>
    public sealed class MapInfo
    {
        public string Id = "", Name = "", Theme = "forest";
        public int Act, Index;
        public bool Wall;
        public string[] Rows = new string[18];
        public readonly List<LaneInfo> Lanes = new List<LaneInfo>();

        public char Cell(int col, int row) => (row < 0 || row >= 18 || col < 0 || col >= 18) ? '~' : Rows[row][col];

        public bool FindEntrance(out int col, out int row)
        {
            for (row = 0; row < 18; row++) for (col = 0; col < 18; col++) if (Rows[row][col] == 'E') return true;
            col = row = -1; return false;
        }

        /// <summary>Top-left cell of the 2×2 temple block.</summary>
        public bool FindTemple(out int col, out int row)
        {
            for (row = 0; row < 18; row++) for (col = 0; col < 18; col++) if (Rows[row][col] == 'T') return true;
            col = row = -1; return false;
        }

        public static MapInfo FromStageJson(JObject stage)
        {
            var m = new MapInfo
            {
                Id = (string)stage["id"] ?? "",
                Name = (string)stage["name"] ?? "",
                Theme = (string)stage["theme"] ?? "forest",
                Act = (int?)stage["act"] ?? 0,
                Index = (int?)stage["index"] ?? 0,
                Wall = (bool?)stage["wall"] ?? false,
            };
            var map = (JObject)stage["map"] ?? throw new FormatException("stage.map missing");
            var rows = (JArray)map["rows"];
            if (rows == null || rows.Count != 18) throw new FormatException("stage.map.rows must have 18 rows");
            for (int r = 0; r < 18; r++)
            {
                string s = (string)rows[r];
                if (s == null || s.Length != 18) throw new FormatException($"stage.map.rows[{r}] must have 18 chars");
                m.Rows[r] = s;
            }
            if (map["lanes"] is JArray lanes)
            {
                foreach (JObject l in lanes)
                {
                    var cells = (JArray)l["cells"];
                    var li = new LaneInfo { Id = (string)l["id"] ?? "A", Cols = new int[cells.Count], Rows = new int[cells.Count] };
                    for (int k = 0; k < cells.Count; k++) { li.Cols[k] = (int)cells[k][0]; li.Rows[k] = (int)cells[k][1]; }
                    m.Lanes.Add(li);
                }
            }
            return m;
        }
    }

    [Flags]
    public enum StatusMask
    {
        None = 0, Slow = 1, Stun = 2, Shield = 4, Dot = 8, Hot = 16, Buff = 32, Weaken = 64, Mark = 128, Taunt = 256,
    }

    public static class StatusKeys
    {
        public static StatusMask FromKey(string key)
        {
            switch (key)
            {
                case "slow": return StatusMask.Slow;
                case "stun": return StatusMask.Stun;
                case "shield": return StatusMask.Shield;
                case "dot": return StatusMask.Dot;
                case "hot": return StatusMask.Hot;
                case "buff": return StatusMask.Buff;
                case "weaken": return StatusMask.Weaken;
                case "mark": return StatusMask.Mark;
                case "taunt": return StatusMask.Taunt;
                default: return StatusMask.None;
            }
        }
    }

    public struct UnitState
    {
        public int Slot;
        public long X, Y;
        public int Facing;
        public int Hp, MaxHp, Shield;
        public bool Down;
        public int DownTicks, ReviveTicks;     // remaining / total
        public int Cd, CdTotal;                // remaining / total
        public StatusMask Status;
        public bool Misplaced, SkillStopped;
        public long ScanX, ScanY;              // scanned (pre-snap) point when misplaced
        public int Range;                      // basic-attack range in lu
    }

    public struct EnemyState
    {
        public int SpawnId;
        public int Kind;                       // index into BoardFrame.Kinds
        public long X, Y;
        public int Hp, MaxHp;
        public StatusMask Status;
        public bool Alive;
    }

    public sealed class EnemyKind
    {
        public string Id, Ja;
        public int HitRadius = 250;
        public bool Boss, Flying, Ranged;
    }

    /// <summary>Renderer-side snapshot of one tick. Fixed capacity, reused (no per-tick allocation).</summary>
    public sealed class BoardFrame
    {
        public const int MaxUnits = 50, MaxEnemies = 512;
        public int Tick;
        public int TempleHp, TempleMax;
        public int UnitCount, EnemyCount;
        public int Spawned, Killed, Leaked, EnemiesPending;
        public readonly UnitState[] Units = new UnitState[MaxUnits];
        public readonly EnemyState[] Enemies = new EnemyState[MaxEnemies];
        public List<EnemyKind> Kinds;          // shared, set once per wave

        public void CopyFrom(BoardFrame o)
        {
            Tick = o.Tick; TempleHp = o.TempleHp; TempleMax = o.TempleMax;
            UnitCount = o.UnitCount; EnemyCount = o.EnemyCount;
            Spawned = o.Spawned; Killed = o.Killed; Leaked = o.Leaked; EnemiesPending = o.EnemiesPending;
            Array.Copy(o.Units, Units, o.UnitCount);
            Array.Copy(o.Enemies, Enemies, o.EnemyCount);
            Kinds = o.Kinds;
        }

        public int FindEnemy(int spawnId)
        {
            for (int k = 0; k < EnemyCount; k++) if (Enemies[k].SpawnId == spawnId) return k;
            return -1;
        }
    }

    public enum EvKind
    {
        Spawn, Attack, SkillCast, Effect, Damage, Heal, Shield, StatusOn, StatusOff, Down, Revive, Kill, Leak,
        Summon, LuaLog, LuaWarn, LuaError, WaveEnd, EnemyAttack, Other
    }

    public enum ShapeKind { None, Circle, Line, Cone }

    /// <summary>Renderer-side event (subset of SimEvent, 10-game-rules §18). Struct, pooled in lists.</summary>
    public struct CabinetEvent
    {
        public EvKind Kind;
        public int Tick;
        public int UnitSlot;          // acting / affected unit slot, -1 if none
        public int EnemyId;           // acting / affected enemy spawn id, -1 if none
        public int TargetSlot, TargetEnemy;
        public int Amount;
        public ShapeKind Shape;
        public long Sx, Sy, Sr, Slen, Sw; // shape centre/radius/length/width (lu)
        public int Sdir, Sangle;          // degrees (facing convention)
        public string Text;               // lua_log text, status key
        public string Outcome;            // wave_end
    }

    public static class EvKinds
    {
        public static EvKind Parse(string s)
        {
            switch (s)
            {
                case "spawn": return EvKind.Spawn;
                case "attack": return EvKind.Attack;
                case "skill_cast": return EvKind.SkillCast;
                case "effect": return EvKind.Effect;
                case "damage": return EvKind.Damage;
                case "heal": return EvKind.Heal;
                case "shield": return EvKind.Shield;
                case "status_on": return EvKind.StatusOn;
                case "status_off": return EvKind.StatusOff;
                case "down": return EvKind.Down;
                case "revive": return EvKind.Revive;
                case "kill": return EvKind.Kill;
                case "leak": return EvKind.Leak;
                case "summon": return EvKind.Summon;
                case "lua_log": return EvKind.LuaLog;
                case "lua_warn": return EvKind.LuaWarn;
                case "lua_error": return EvKind.LuaError;
                case "wave_end": return EvKind.WaveEnd;
                case "enemy_attack": return EvKind.EnemyAttack;
                default: return EvKind.Other;
            }
        }
    }

    public enum SimOutcome { Running, Won, Lost }

    /// <summary>What the playback needs from a simulation: the shared core (Tensei.Core.Simulation via
    /// <c>CoreWaveSim</c>), the stand-in <see cref="StubWaveSim"/> until the core lands, or server-made fallback
    /// frames (<see cref="FramesWaveSim"/>).</summary>
    public interface IWaveSim : IDisposable
    {
        int Tick { get; }                 // next tick to run
        SimOutcome Outcome { get; }
        string CheckpointHash { get; }    // last checkpoint ("%016x"), null for fallback frames
        bool HasHashes { get; }
        void Step();
        void Fill(BoardFrame f);
        void DrainEvents(List<CabinetEvent> into);
    }

    /// <summary>Per-unit display info shared by board and pane (from the bundle and the roster message).</summary>
    public sealed class UnitInfo
    {
        public string Id, DisplayName, UnitName, SkillName, FaceUrl, AvatarUrl;
        public int MarkerId = -1;
        public int Slot;
        public JObject Preview;           // {"shape": "self_circle", "radius": 2, ...}
        public readonly List<(string id, string name, string author)> Equipped = new List<(string, string, string)>();
    }
}
