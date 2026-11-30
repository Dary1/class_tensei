using System;

namespace Tensei.Core
{
    /// <summary>
    /// Units and conversions (10-game-rules §1, §3). The sim works in integer lu (1 cell = 1000 lu = 120 board px)
    /// and integer ticks (20 per second). Conversions from non-integer inputs happen once, at the boundary.
    /// </summary>
    public static class Units
    {
        public const int LuPerCell = 1000;
        public const int BoardCells = 18;
        public const int BoardLu = BoardCells * LuPerCell;
        public const int PxPerCell = 120;
        public const int TicksPerSecond = 20;
        /// <summary>Hard cap of a wave: 600 s.</summary>
        public const int MaxWaveTicks = 600 * TicksPerSecond;

        /// <summary>Board px → lu: RoundHalfAwayFromZero(px × 25 / 3). Server-side boundary conversion of scan results.</summary>
        public static int PxToLu(double px)
        {
            return (int)Math.Round(px * 25.0 / 3.0, MidpointRounding.AwayFromZero);
        }

        /// <summary>lu → board px (display only).</summary>
        public static decimal LuToPx(int lu) => lu * 0.12m;

        /// <summary>Cells (マス, may be fractional) → lu, rounded half away from zero.</summary>
        public static int CellsToLu(decimal cells)
        {
            if (cells > 1000000m) return int.MaxValue;
            if (cells < -1000000m) return int.MinValue;
            return IntMath.RoundToInt(cells * LuPerCell);
        }

        /// <summary>lu → cells as decimal with 3 decimals (exact).</summary>
        public static decimal LuToCells(int lu) => lu / (decimal)LuPerCell;

        /// <summary>Seconds → ticks: RoundHalfAwayFromZero(sec × 20); minimum 1 for positive durations, 0 for 0.</summary>
        public static int SecondsToTicks(decimal seconds)
        {
            if (seconds <= 0m) return 0;
            if (seconds > 100000000m) return int.MaxValue;
            int t = IntMath.RoundToInt(seconds * TicksPerSecond);
            return t < 1 ? 1 : t;
        }

        /// <summary>Ticks → seconds (exact decimal).</summary>
        public static decimal TicksToSeconds(int ticks) => ticks / (decimal)TicksPerSecond;

        /// <summary>Grid cell of a sim point (integer division; callers keep x, y within [0, BoardLu)).</summary>
        public static int CellOf(int lu) => lu / LuPerCell;

        /// <summary>Centre of a cell in lu.</summary>
        public static int CellCentre(int cell) => cell * LuPerCell + LuPerCell / 2;
    }

    /// <summary>Integer helpers used by the sim (10-game-rules §17).</summary>
    public static class IntMath
    {
        /// <summary>floor(sqrt(v)) for v ≥ 0 (0 for negative input).</summary>
        public static long Isqrt(long v)
        {
            if (v <= 0) return 0;
            if (v < 4) return 1;
            // Integer Newton iteration from an over-estimate (pure integer, platform independent).
            int bits = 0;
            for (long t = v; t > 0; t >>= 1) bits++;
            long x = 1L << ((bits + 1) / 2);
            while (true)
            {
                long y = (x + v / x) >> 1;
                if (y >= x) return x;
                x = y;
            }
        }

        /// <summary>Decimal → int, rounding half away from zero (exact; decimal is base-10).</summary>
        public static int RoundToInt(decimal v)
        {
            // saturate instead of throwing: a hostile/buggy bundle value must never crash the sim
            if (v >= int.MaxValue) return int.MaxValue;
            if (v <= int.MinValue) return int.MinValue;
            return (int)Math.Round(v, 0, MidpointRounding.AwayFromZero);
        }

        public static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);
        public static long Clamp(long v, long min, long max) => v < min ? min : (v > max ? max : v);

        /// <summary>Squared distance between two points in lu (long arithmetic).</summary>
        public static long Dist2(int x1, int y1, int x2, int y2)
        {
            long dx = (long)x1 - x2, dy = (long)y1 - y2;
            return dx * dx + dy * dy;
        }
    }
}
