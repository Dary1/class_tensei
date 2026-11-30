using Tensei.Core;

namespace Tensei.StageGen;

/// <summary>Placement strategies of the reference rosters (70-stage-pipeline §6). One cell per unit, unit at the cell
/// centre, facing the nearest lane cell (line units: along the straight they stand in line with).</summary>
public static class PlacementStrategies
{
    public static List<Placement> Place(string strategy, MapCandidate m, Roster roster, Pcg32? rng)
    {
        var res = PlaceRaw(strategy, m, roster, rng);
        if (roster.Pinned.Count == 0 || strategy == "random_valid") return res;
        // absent students' pieces stay where they stood on day 1; whoever the heuristic put there takes their spot instead
        foreach (var (unit, pin) in roster.Pinned.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            int i = res.FindIndex(p => p.Unit == unit);
            if (i < 0) continue;
            int j = res.FindIndex(p => p.Unit != unit && p.X / 1000 == pin.X / 1000 && p.Y / 1000 == pin.Y / 1000);
            if (j >= 0) res[j] = new Placement { Unit = res[j].Unit, X = res[i].X, Y = res[i].Y, Facing = res[i].Facing };
            res[i] = new Placement { Unit = unit, X = pin.X, Y = pin.Y, Facing = pin.Facing };
        }
        return res;
    }

    static List<Placement> PlaceRaw(string strategy, MapCandidate m, Roster roster, Pcg32? rng)
    {
        var lane = m.LaneCells();
        var laneList = m.Lanes[0];
        var cand = m.Buildable().Where(c => m.DistToLane(c, lane) <= 3.0).ToList();
        var used = new HashSet<Cell>();
        var res = new List<Placement>();
        var units = roster.Units.ToList();
        int RangeCells(UnitSpec u) => 1 + u.Stats.Range / 4;  // ≈ (1000 + 250·p)/1000, rounded down

        // lane progress index (0 = entrance) of every lane cell, over all lanes (min)
        var progress = new Dictionary<Cell, int>();
        foreach (var l in m.Lanes)
            for (int i = 0; i < l.Count; i++)
                progress[l[i]] = Math.Min(progress.GetValueOrDefault(l[i], int.MaxValue), i);
        int len = laneList.Count;

        double Coverage(Cell c, int range, bool lateWeight)
        {
            double s = 0;
            foreach (var (lc, i) in progress)
            {
                int dc = lc.C - c.C, dr = lc.R - c.R;
                if (dc * dc + dr * dr <= range * range) s += lateWeight ? 1 + (double)i / len : 1;
            }
            return s;
        }
        double Crowd(Cell c) => used.Count(u => Math.Abs(u.C - c.C) <= 1 && Math.Abs(u.R - c.R) <= 1);

        Cell PickBest(Func<Cell, double> score)
        {
            Cell best = default;
            double bs = double.MinValue;
            foreach (var c in cand)
            {
                if (used.Contains(c)) continue;
                double s = score(c);
                if (s > bs || (s == bs && (c.R < best.R || (c.R == best.R && c.C < best.C)))) { bs = s; best = c; }
            }
            return best;
        }

        void Add(UnitSpec u, Cell c, int? facing = null)
        {
            used.Add(c);
            res.Add(new Placement { Unit = u.Id, X = c.C * 1000 + 500, Y = c.R * 1000 + 500, Facing = facing ?? FacingTo(c, lane) });
        }

        string RoleOf(UnitSpec u) => roster.Roles.GetValueOrDefault(u.Id, "dps");
        var order = units.OrderBy(u => RoleOf(u) switch { "tank" => 0, "line" => 1, "dps" => 2, _ => 3 })
                         .ThenBy(u => u.Id, StringComparer.Ordinal).ToList();

        switch (strategy)
        {
            case "greedy_coverage":
            case "front_tank":
            {
                double front = strategy == "front_tank" ? 0.25 : 0.55;
                foreach (var u in order)
                {
                    int rc = RangeCells(u);
                    var role = RoleOf(u);
                    if (role == "tank")
                    {
                        Add(u, PickBest(c => -m.DistToLane(c, lane) * 10 - Math.Abs(NearestProgress(c, progress) - front * len) * 0.5 - Crowd(c)));
                    }
                    else if (role == "line" && LineSpot(m, laneList, used, cand) is { } spot)
                    {
                        used.Add(spot.Cell);
                        res.Add(new Placement { Unit = u.Id, X = spot.Cell.C * 1000 + 500, Y = spot.Cell.R * 1000 + 500, Facing = spot.Facing });
                    }
                    else if (role == "support")
                    {
                        var tanks = res.Take(Math.Max(1, res.Count)).Select(p => new Cell(p.X / 1000, p.Y / 1000)).ToList();
                        Add(u, PickBest(c => Coverage(c, rc, true) * 0.3 - tanks.Min(t => Math.Abs(t.C - c.C) + Math.Abs(t.R - c.R)) - Crowd(c) * 2));
                    }
                    else Add(u, PickBest(c => Coverage(c, rc, true) - Crowd(c) * 3));
                }
                break;
            }
            case "corner_cluster":
                foreach (var u in order) Add(u, PickBest(c => Coverage(c, 2, false) - Crowd(c) * 0.5));
                break;
            case "spread_even":
            {
                var byProg = cand.OrderBy(c => NearestProgress(c, progress)).ThenBy(c => c.R).ThenBy(c => c.C).ToList();
                for (int i = 0; i < order.Count && byProg.Count > 0; i++)
                {
                    int k = (int)((long)i * byProg.Count / order.Count);
                    while (used.Contains(byProg[k])) k = (k + 1) % byProg.Count;
                    Add(order[i], byProg[k]);
                }
                break;
            }
            case "perturbed_greedy":
            case "perturbed_front":
            {
                // REQ-0015: a thoughtful class arrives near a heuristic layout, not exactly at it: 4 units moved by ≤ 2 cells.
                var basePl = Place(strategy == "perturbed_greedy" ? "greedy_coverage" : "front_tank", m, roster, null);
                var taken = basePl.Select(p => new Cell(p.X / 1000, p.Y / 1000)).ToHashSet();
                var candSet = cand.ToHashSet();
                var moved = new HashSet<int>();
                for (int k = 0; k < 4 && moved.Count < basePl.Count; k++)
                {
                    int i;
                    do i = rng!.Range(0, basePl.Count); while (moved.Contains(i));
                    moved.Add(i);
                    var at = new Cell(basePl[i].X / 1000, basePl[i].Y / 1000);
                    var near = new List<Cell>();
                    for (int dr = -2; dr <= 2; dr++)
                        for (int dc = -2; dc <= 2; dc++)
                        {
                            var c = new Cell(at.C + dc, at.R + dr);
                            if ((dr != 0 || dc != 0) && candSet.Contains(c) && !taken.Contains(c)) near.Add(c);
                        }
                    if (near.Count == 0) continue;
                    var to = near[rng!.Range(0, near.Count)];
                    taken.Remove(at);
                    taken.Add(to);
                    basePl[i] = new Placement { Unit = basePl[i].Unit, X = to.C * 1000 + 500, Y = to.R * 1000 + 500, Facing = FacingTo(to, lane) };
                }
                return basePl;
            }
            case "random_valid":
                foreach (var u in units)
                {
                    Cell c;
                    do c = cand[rng!.Range(0, cand.Count)]; while (used.Contains(c));
                    Add(u, c);
                }
                break;
            default: throw new ArgumentException(strategy);
        }
        return res;
    }

    static int NearestProgress(Cell c, Dictionary<Cell, int> progress)
    {
        int best = 0, bd = int.MaxValue;
        foreach (var (lc, i) in progress)
        {
            int d = (lc.C - c.C) * (lc.C - c.C) + (lc.R - c.R) * (lc.R - c.R);
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    /// <summary>A free cell in line with a straight run of ≥ 4 lane cells, facing along it (spec 3.3 直線スキル).</summary>
    static (Cell Cell, int Facing)? LineSpot(MapCandidate m, List<Cell> lane, HashSet<Cell> used, List<Cell> cand)
    {
        var set = cand.ToHashSet();
        for (int i = 0; i + 4 < lane.Count; i++)
        {
            int dc = lane[i + 1].C - lane[i].C, dr = lane[i + 1].R - lane[i].R;
            bool straight = true;
            for (int k = 1; k < 4; k++)
                if (lane[i + k + 1].C - lane[i + k].C != dc || lane[i + k + 1].R - lane[i + k].R != dr) { straight = false; break; }
            if (!straight) continue;
            // stand behind the start of the run (where enemies come from the other end), facing along it
            var spot = new Cell(lane[i].C - dc, lane[i].R - dr);
            if (set.Contains(spot) && !used.Contains(spot))
                return (spot, dc == 1 ? 90 : dc == -1 ? 270 : dr == 1 ? 180 : 0);
            var end = new Cell(lane[i + 4].C + dc, lane[i + 4].R + dr);
            if (set.Contains(end) && !used.Contains(end))
                return (end, dc == 1 ? 270 : dc == -1 ? 90 : dr == 1 ? 0 : 180);
        }
        return null;
    }

    /// <summary>Facing (0 = up, clockwise) toward the nearest lane cell, in 90° steps (integer, deterministic).</summary>
    static int FacingTo(Cell c, HashSet<Cell> lane)
    {
        Cell best = c;
        int bd = int.MaxValue;
        foreach (var l in lane.OrderBy(l => l.R).ThenBy(l => l.C))
        {
            int d = (l.C - c.C) * (l.C - c.C) + (l.R - c.R) * (l.R - c.R);
            if (d < bd) { bd = d; best = l; }
        }
        int dx = best.C - c.C, dy = best.R - c.R;
        if (Math.Abs(dx) >= Math.Abs(dy)) return dx >= 0 ? 90 : 270;
        return dy >= 0 ? 180 : 0;
    }
}
