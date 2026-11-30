namespace Tensei.Server.Voting;

/// <summary>
/// Vote normalisation and aggregation (40-server §6.3, §6.4; resolves spec 3.11 「投票の集計方法」 with the median).
/// Values are kept in thousandths (integers) so the result is exact and deterministic.
/// </summary>
public static class VoteMath
{
    public const int AnchorLow = 2, AnchorMid = 5, AnchorHigh = 8;

    /// <summary>Breakpoints of f_v through (1,1), (a_low,2), (a_mid,5), (a_high,8), (10,10). Equal x merged keeping the anchor;
    /// null (identity) when a rating is missing or the x sequence is not strictly increasing.</summary>
    public static List<(int X, int Y)>? Breakpoints(int? aLow, int? aMid, int? aHigh)
    {
        if (aLow is null || aMid is null || aHigh is null) return null;
        var pts = new List<(int X, int Y, bool Anchor)> { (1, 1, false), (aLow.Value, AnchorLow, true), (aMid.Value, AnchorMid, true), (aHigh.Value, AnchorHigh, true), (10, 10, false) };
        if (pts.Any(p => p.X is < 1 or > 10)) return null;
        var merged = new List<(int X, int Y, bool Anchor)>();
        foreach (var p in pts)
        {
            if (merged.Count > 0 && merged[^1].X == p.X)
            {
                if (merged[^1].Anchor && p.Anchor) return null;          // two anchors at the same x: not monotonic
                if (p.Anchor) merged[^1] = p;                          // keep the anchor
                continue;
            }
            merged.Add(p);
        }
        for (var i = 1; i < merged.Count; i++) if (merged[i].X <= merged[i - 1].X) return null;
        return merged.Select(p => (p.X, p.Y)).ToList();
    }

    /// <summary>f_v(raw) in thousandths (identity → raw×1000). Linear interpolation, rounded half up.</summary>
    public static int Normalize(int raw, List<(int X, int Y)>? bp)
    {
        if (raw is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(raw));
        if (bp == null) return raw * 1000;
        for (var i = 1; i < bp.Count; i++)
        {
            var (x0, y0) = bp[i - 1]; var (x1, y1) = bp[i];
            if (raw < x0 || raw > x1) continue;
            // y0 + (raw - x0)(y1 - y0)/(x1 - x0), in thousandths, round half up
            var num = (long)(raw - x0) * (y1 - y0) * 1000;
            var den = x1 - x0;
            return (int)(y0 * 1000 + DivRoundHalfUp(num, den));
        }
        // raw outside the first/last breakpoint (cannot happen: (1,·) … (10,·) always present unless merged with an anchor at 1 or 10)
        return raw <= bp[0].X ? bp[0].Y * 1000 : bp[^1].Y * 1000;
    }

    static long DivRoundHalfUp(long num, long den) => num >= 0 ? (2 * num + den) / (2 * den) : -((2 * -num + den) / (2 * den));

    /// <summary>Median (mean of the two middle values for an even count), rounded half up to a level, clamped 1…10.
    /// Null when below quorum min(5, eligible).</summary>
    public static int? Result(IReadOnlyList<int> normalizedThousandths, int eligible)
    {
        var quorum = Math.Min(5, eligible);
        if (normalizedThousandths.Count == 0 || normalizedThousandths.Count < quorum) return null;
        var v = normalizedThousandths.Order().ToList();
        var n = v.Count;
        long twiceMedian = n % 2 == 1 ? 2L * v[n / 2] : (long)v[n / 2 - 1] + v[n / 2];   // in thousandths ×2
        var level = (int)((twiceMedian + 1000) / 2000);                                     // round half up: floor(m/1000 + 0.5)
        return Math.Clamp(level, 1, 10);
    }

    /// <summary>Approval: yes ≥ no among voters who answered (40-server §6.4).</summary>
    public static bool Approved(int yes, int no) => yes >= no;
}
