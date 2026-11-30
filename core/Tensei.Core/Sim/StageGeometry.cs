using System;
using System.Collections.Generic;

namespace Tensei.Core
{
    /// <summary>Map codes (10-game-rules §2).</summary>
    public static class MapCodes
    {
        public const char Grass = '.';
        public const char Blocked = '#';
        public const char KeepOut = '~';
        public const char Path = '=';
        public const char Entrance = 'E';
        public const char Temple = 'T';
    }

    /// <summary>Precomputed geometry of a stage: cells, lanes as lu polylines, temple centre, entrance.</summary>
    public sealed class StageGeometry
    {
        public const int N = Units.BoardCells;
        private readonly char[,] _cells = new char[N, N]; // [row, col]

        public IReadOnlyList<LaneGeometry> Lanes => _lanes;
        private readonly List<LaneGeometry> _lanes = new List<LaneGeometry>();

        public int TempleX { get; }
        public int TempleY { get; }
        public int EntranceX { get; }
        public int EntranceY { get; }
        public bool HasTemple { get; }
        public bool HasEntrance { get; }

        public StageGeometry(StageSpec stage)
        {
            var rows = stage?.Map?.Rows ?? new List<string>();
            int tSumX = 0, tSumY = 0, tCount = 0;
            for (int r = 0; r < N; r++)
            {
                string row = r < rows.Count ? rows[r] ?? "" : "";
                for (int c = 0; c < N; c++)
                {
                    char ch = c < row.Length ? row[c] : MapCodes.Blocked;
                    _cells[r, c] = ch;
                    if (ch == MapCodes.Temple) { tSumX += Units.CellCentre(c); tSumY += Units.CellCentre(r); tCount++; }
                    if (ch == MapCodes.Entrance && !HasEntrance) { EntranceX = Units.CellCentre(c); EntranceY = Units.CellCentre(r); HasEntrance = true; }
                }
            }
            if (tCount > 0) { HasTemple = true; TempleX = tSumX / tCount; TempleY = tSumY / tCount; }
            if (stage?.Map?.Lanes != null)
                foreach (var l in stage.Map.Lanes) _lanes.Add(new LaneGeometry(l));
        }

        /// <summary>Cell code at (col,row); '~' outside the board.</summary>
        public char At(int col, int row)
        {
            if (col < 0 || row < 0 || col >= N || row >= N) return MapCodes.KeepOut;
            return _cells[row, col];
        }

        public bool IsBuildable(int col, int row) => At(col, row) == MapCodes.Grass;

        /// <summary>Lane index by id ("A".."C"); -1 if absent.</summary>
        public int LaneIndex(string id)
        {
            for (int i = 0; i < _lanes.Count; i++) if (_lanes[i].Id == id) return i;
            return -1;
        }

        /// <summary>
        /// Placement snapping (10-game-rules §2): if the cell under the point is not '.', or the point is off-board,
        /// move to the centre of the nearest '.' cell (min squared distance; ties → smaller row, then smaller col).
        /// Returns true when the point was moved (misplaced).
        /// </summary>
        public bool Snap(int x, int y, out int sx, out int sy)
        {
            bool on = x >= 0 && y >= 0 && x < Units.BoardLu && y < Units.BoardLu;
            if (on && IsBuildable(Units.CellOf(x), Units.CellOf(y))) { sx = x; sy = y; return false; }
            long best = long.MaxValue; int bc = -1, br = -1;
            for (int r = 0; r < N; r++)
                for (int c = 0; c < N; c++)
                {
                    if (!IsBuildable(c, r)) continue;
                    long d = IntMath.Dist2(x, y, Units.CellCentre(c), Units.CellCentre(r));
                    if (d < best) { best = d; bc = c; br = r; } // row-major scan: first hit wins ties (smaller row, then col)
                }
            if (bc < 0) { sx = x; sy = y; return true; }
            sx = Units.CellCentre(bc); sy = Units.CellCentre(br);
            return true;
        }
    }

    /// <summary>A lane as an orthogonal polyline of cell centres (lu).</summary>
    public sealed class LaneGeometry
    {
        public string Id { get; }
        private readonly int[] _xs, _ys;
        /// <summary>(cells − 1) × 1000 lu.</summary>
        public int Length { get; }
        public int CellCount => _xs.Length;

        public LaneGeometry(LaneSpec spec)
        {
            Id = spec.Id;
            int n = spec.Cells?.Count ?? 0;
            _xs = new int[n]; _ys = new int[n];
            for (int i = 0; i < n; i++)
            {
                _xs[i] = Units.CellCentre(spec.Cells[i][0]);
                _ys[i] = Units.CellCentre(spec.Cells[i][1]);
            }
            Length = n > 0 ? (n - 1) * Units.LuPerCell : 0;
        }

        /// <summary>Exact integer position at <paramref name="progress"/> lu along the lane.</summary>
        public void PositionAt(int progress, out int x, out int y)
        {
            if (_xs.Length == 0) { x = 0; y = 0; return; }
            if (progress <= 0) { x = _xs[0]; y = _ys[0]; return; }
            if (progress >= Length) { x = _xs[_xs.Length - 1]; y = _ys[_ys.Length - 1]; return; }
            int seg = progress / Units.LuPerCell;
            int off = progress % Units.LuPerCell;
            int x0 = _xs[seg], y0 = _ys[seg], x1 = _xs[seg + 1], y1 = _ys[seg + 1];
            x = x0 + (x1 - x0) * off / Units.LuPerCell;
            y = y0 + (y1 - y0) * off / Units.LuPerCell;
        }

        public void Start(out int x, out int y) => PositionAt(0, out x, out y);
    }

    /// <summary>FNV-1a 64 over a byte stream (10-game-rules §17).</summary>
    public struct Fnv1a64
    {
        public const ulong Offset = 14695981039346656037UL;
        public const ulong Prime = 1099511628211UL;
        public ulong Value;

        public static Fnv1a64 Start() => new Fnv1a64 { Value = Offset };

        public void Byte(byte b) { Value ^= b; Value *= Prime; }

        public void Int(int v) { unchecked { uint u = (uint)v; Byte((byte)u); Byte((byte)(u >> 8)); Byte((byte)(u >> 16)); Byte((byte)(u >> 24)); } }

        public void Long(long v) { unchecked { ulong u = (ulong)v; for (int i = 0; i < 8; i++) Byte((byte)(u >> (8 * i))); } }

        public void ULong(ulong u) { for (int i = 0; i < 8; i++) Byte((byte)(u >> (8 * i))); }

        public static string Hex(ulong v) => v.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }
}
