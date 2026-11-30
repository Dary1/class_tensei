using Tensei.Core;

namespace Tensei.StageGen;

public readonly record struct Cell(int C, int R)
{
    public int Manhattan(Cell o) => Math.Abs(C - o.C) + Math.Abs(R - o.R);
}

/// <summary>A generated map (before waves): 18×18 grid codes (10-game-rules §2), lanes, entrance side.</summary>
public sealed class MapCandidate
{
    public const int N = 18;
    public char[,] G = new char[N, N];      // [row, col]
    public List<List<Cell>> Lanes = new();
    public int EntranceSide;                // 0 top, 1 right, 2 bottom, 3 left
    public Cell Entrance;
    public Cell TempleTopLeft;

    public static bool KeepOut(int c, int r) =>
        r == 0 || r == N - 1 || c == 0 || c == N - 1 || ((r <= 1 || r >= N - 2) && (c <= 1 || c >= N - 2));

    public IEnumerable<Cell> Buildable()
    {
        for (int r = 0; r < N; r++)
            for (int c = 0; c < N; c++)
                if (G[r, c] == '.') yield return new Cell(c, r);
    }

    public HashSet<Cell> LaneCells() => Lanes.SelectMany(l => l).ToHashSet();

    /// <summary>Euclidean distance (cells) from a cell centre to the nearest lane cell centre.</summary>
    public double DistToLane(Cell x, HashSet<Cell>? lane = null)
    {
        lane ??= LaneCells();
        double best = double.MaxValue;
        foreach (var l in lane)
        {
            int dc = l.C - x.C, dr = l.R - x.R;
            double d = Math.Sqrt(dc * dc + dr * dr);
            if (d < best) best = d;
        }
        return best;
    }

    public StageMap ToStageMap()
    {
        var m = new StageMap();
        for (int r = 0; r < N; r++)
        {
            var row = new char[N];
            for (int c = 0; c < N; c++) row[c] = G[r, c];
            m.Rows.Add(new string(row));
        }
        string ids = "ABC";
        for (int i = 0; i < Lanes.Count; i++)
            m.Lanes.Add(new LaneSpec { Id = ids[i].ToString(), Cells = Lanes[i].Select(x => new[] { x.C, x.R }).ToList() });
        return m;
    }
}

/// <summary>Map generator (70-stage-pipeline §3). Every rejection reason is counted for the exploration report.</summary>
public static class MapGen
{
    const int N = MapCandidate.N;

    public static MapCandidate? Generate(Pcg32 rng, int act, int index, int prevSide, Dictionary<string, int> reasons)
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            var m = TryOnce(rng, act, index, prevSide, out var why);
            if (m != null) return m;
            reasons[why] = reasons.GetValueOrDefault(why) + 1;
        }
        return null;
    }

    static MapCandidate? TryOnce(Pcg32 rng, int act, int index, int prevSide, out string why)
    {
        var m = new MapCandidate();
        for (int r = 0; r < N; r++)
            for (int c = 0; c < N; c++)
                m.G[r, c] = MapCandidate.KeepOut(c, r) ? '~' : '.';
        // Entrance on a ring side different from the previous stage's (V8), outside the corner blocks.
        int side;
        do side = rng.Range(0, 4); while (side == prevSide);
        int pos = rng.Range(3, N - 3);
        var e = side switch { 0 => new Cell(pos, 0), 1 => new Cell(N - 1, pos), 2 => new Cell(pos, N - 1), _ => new Cell(0, pos) };
        var inward = side switch { 0 => new Cell(pos, 1), 1 => new Cell(N - 2, pos), 2 => new Cell(pos, N - 2), _ => new Cell(1, pos) };
        if (MapCandidate.KeepOut(inward.C, inward.R) && !(inward.C > 0 && inward.C < N - 1 && inward.R > 0 && inward.R < N - 1))
        { why = "entrance"; return null; }
        // Temple 2×2 not on the ring, Manhattan distance from E ≥ 9.
        Cell t = default;
        bool ok = false;
        for (int k = 0; k < 40 && !ok; k++)
        {
            t = new Cell(rng.Range(3, N - 4), rng.Range(3, N - 4));
            ok = new Cell(t.C, t.R).Manhattan(e) >= 9 + 1;
        }
        if (!ok) { why = "temple_distance"; return null; }
        // Lane A: inward → random waypoints → a cell adjacent to the temple → temple cell.
        var target = TempleEntry(rng, t, out var templeCell);
        var lane = new List<Cell> { e, inward };
        int wps = rng.Range(3, 6);
        var pts = new List<Cell>();
        for (int i = 0; i < wps; i++) pts.Add(new Cell(rng.Range(2, N - 2), rng.Range(2, N - 2)));
        pts.Add(target);
        if (!Connect(rng, lane, pts, t)) { why = "lane_self_cross"; return null; }
        lane.Add(templeCell);
        int len = lane.Count;
        if (len < 35 || len > 60) { why = "lane_length"; return null; }
        if (Turns(lane) < 4) { why = "lane_turns"; return null; }
        if (LongestStraight(lane) < 5) { why = "lane_no_straight"; return null; }
        m.Entrance = e; m.EntranceSide = side; m.TempleTopLeft = t;
        m.Lanes.Add(lane);
        // Extra lanes: act 2 from index 2 (2 lanes), act 3: 2 lanes, 3 lanes from 3-4.
        int lanes = act == 1 ? 1 : act == 2 ? (index >= 2 ? 2 : 1) : (index >= 4 ? 3 : 2);
        for (int li = 1; li < lanes; li++)
        {
            var b = Branch(rng, lane, t, templeCell);
            if (b == null) { why = "fork_failed"; return null; }
            if (Math.Abs(b.Count - len) > len * 3 / 10) { why = "fork_length"; return null; }
            if (m.Lanes.Any(o => Jaccard(o, b) > 0.75)) { why = "fork_too_similar"; return null; }
            m.Lanes.Add(b);
        }
        foreach (var l in m.Lanes)
            foreach (var x in l)
                m.G[x.R, x.C] = '=';
        for (int dr = 0; dr < 2; dr++)
            for (int dc = 0; dc < 2; dc++)
                m.G[t.R + dr, t.C + dc] = 'T';
        m.G[e.R, e.C] = 'E';
        if (!HasPocket(m)) { why = "no_round_corner"; return null; }
        Obstacles(rng, m);
        why = "";
        return m;
    }

    static Cell TempleEntry(Pcg32 rng, Cell t, out Cell templeCell)
    {
        // pick one of the 8 cells around the 2×2 block (orthogonally adjacent) and the temple cell it touches
        var opts = new List<(Cell Out, Cell In)>
        {
            (new(t.C, t.R - 1), new(t.C, t.R)), (new(t.C + 1, t.R - 1), new(t.C + 1, t.R)),
            (new(t.C + 2, t.R), new(t.C + 1, t.R)), (new(t.C + 2, t.R + 1), new(t.C + 1, t.R + 1)),
            (new(t.C, t.R + 2), new(t.C, t.R + 1)), (new(t.C + 1, t.R + 2), new(t.C + 1, t.R + 1)),
            (new(t.C - 1, t.R), new(t.C, t.R)), (new(t.C - 1, t.R + 1), new(t.C, t.R + 1)),
        };
        var o = rng.Pick(opts);
        templeCell = o.In;
        return o.Out;
    }

    static bool InTemple(Cell x, Cell t) => x.C >= t.C && x.C <= t.C + 1 && x.R >= t.R && x.R <= t.R + 1;

    /// <summary>Appends L-shaped segments through the points; false on a revisit / ring / temple hit.</summary>
    static bool Connect(Pcg32 rng, List<Cell> lane, List<Cell> pts, Cell t)
    {
        var seen = lane.ToHashSet();
        foreach (var p in pts)
        {
            var cur = lane[^1];
            bool first = rng.Chance(50);
            List<Cell>? ok = null;
            foreach (var horizFirst in new[] { first, !first })     // try both L shapes before giving up
            {
                var seg = new List<Cell>();
                int c = cur.C, r = cur.R;
                void H() { while (c != p.C) { c += c < p.C ? 1 : -1; seg.Add(new Cell(c, r)); } }
                void V() { while (r != p.R) { r += r < p.R ? 1 : -1; seg.Add(new Cell(c, r)); } }
                if (horizFirst) { H(); V(); } else { V(); H(); }
                var local = new HashSet<Cell>();
                if (seg.All(x => !MapCandidate.KeepOut(x.C, x.R) && !InTemple(x, t) && !seen.Contains(x) && local.Add(x))) { ok = seg; break; }
            }
            if (ok == null) return false;
            foreach (var x in ok) { seen.Add(x); lane.Add(x); }
        }
        return true;
    }

    static List<Cell>? Branch(Pcg32 rng, List<Cell> a, Cell t, Cell templeCell)
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            int share = rng.Range(3, 6);
            var b = a.Take(share).ToList();
            var pts = new List<Cell>();
            int wps = rng.Range(2, 5);
            for (int i = 0; i < wps; i++) pts.Add(new Cell(rng.Range(2, N - 2), rng.Range(2, N - 2)));
            pts.Add(a[^2]);
            if (!Connect(rng, b, pts, t)) continue;
            b.Add(templeCell);
            if (Jaccard(a, b) > 0.75) continue;
            return b;
        }
        return null;
    }

    public static double Jaccard(IEnumerable<Cell> a, IEnumerable<Cell> b)
    {
        var sa = a.ToHashSet();
        var sb = b.ToHashSet();
        int inter = sa.Count(sb.Contains);
        int uni = sa.Count + sb.Count - inter;
        return uni == 0 ? 0 : (double)inter / uni;
    }

    public static int Turns(List<Cell> l)
    {
        int turns = 0;
        for (int i = 2; i < l.Count; i++)
        {
            int dx1 = l[i - 1].C - l[i - 2].C, dy1 = l[i - 1].R - l[i - 2].R;
            int dx2 = l[i].C - l[i - 1].C, dy2 = l[i].R - l[i - 1].R;
            if (dx1 != dx2 || dy1 != dy2) turns++;
        }
        return turns;
    }

    public static int LongestStraight(List<Cell> l)
    {
        int best = 1, run = 1;
        for (int i = 2; i < l.Count; i++)
        {
            bool same = l[i].C - l[i - 1].C == l[i - 1].C - l[i - 2].C && l[i].R - l[i - 1].R == l[i - 1].R - l[i - 2].R;
            run = same ? run + 1 : 1;
            best = Math.Max(best, run + 1);
        }
        return best;
    }

    /// <summary>"Round corner" (spec 3.3 円形自分中心範囲): a buildable cell that sees the lane pass twice within 2 cells
    /// (two lane runs whose indices are ≥ 4 apart) with ≥ 6 lane cells in that radius.</summary>
    public static bool HasPocket(MapCandidate m)
    {
        var lane = m.Lanes[0];
        foreach (var x in m.Buildable())
        {
            var idx = new List<int>();
            for (int i = 0; i < lane.Count; i++)
            {
                int dc = lane[i].C - x.C, dr = lane[i].R - x.R;
                if (dc * dc + dr * dr <= 4) idx.Add(i);
            }
            if (idx.Count < 6) continue;
            int clusters = 1;
            for (int k = 1; k < idx.Count; k++) if (idx[k] - idx[k - 1] > 3) clusters++;
            if (clusters >= 2) return true;
        }
        return false;
    }

    static void Obstacles(Pcg32 rng, MapCandidate m)
    {
        var free = m.Buildable().ToList();
        int want = free.Count * rng.Range(5, 13) / 100;
        var lane = m.LaneCells();
        int placed = 0;
        for (int tries = 0; tries < want * 4 && placed < want; tries++)
        {
            var x = free[rng.Range(0, free.Count)];
            if (m.G[x.R, x.C] != '.') continue;
            m.G[x.R, x.C] = '#';
            if (Validators.BuildableNear(m, lane, 3.0) < 60 || Validators.BuildableNear(m, lane, 1.5) < 30 || !HasPocket(m))
                m.G[x.R, x.C] = '.';      // keep the playability margins and the round corner (spec 3.3)
            else placed++;
        }
    }
}
