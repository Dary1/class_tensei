using Tensei.Content;
using Tensei.Core;

namespace Tensei.StageGen;

/// <summary>Validators V1–V8 (70-stage-pipeline §4). Each returns a short reason code or null.</summary>
public static class Validators
{
    public static int BuildableNear(MapCandidate m, HashSet<Cell> lane, double radius)
    {
        int n = 0;
        foreach (var c in m.Buildable())
            if (m.DistToLane(c, lane) <= radius) n++;
        return n;
    }

    /// <summary>V1 schema + loader rules (shared with the core), via the canonical writer round trip.</summary>
    public static string? V1Schema(StageSpec s, RulesConfig rules)
    {
        var yaml = StageYaml.Write(s);
        var parsed = StageYaml.Parse(yaml, s.Id + ".yaml");
        if (!parsed.Ok) return "V1:" + parsed.Errors[0].Code;
        var errs = StageYaml.Validate(parsed.Value, rules, StageKind.Production, s.Id + ".yaml");
        return errs.Count == 0 ? null : "V1:" + errs[0].Code;
    }

    /// <summary>V2 geometry: lanes 4-connected from E to T, no revisits, every '=' on a lane, temple not on the ring.</summary>
    public static string? V2Geometry(MapCandidate m)
    {
        foreach (var l in m.Lanes)
        {
            if (l[0] != m.Entrance) return "V2:lane_start";
            if (m.G[l[^1].R, l[^1].C] != 'T') return "V2:lane_end";
            if (l.Distinct().Count() != l.Count) return "V2:revisit";
            for (int i = 1; i < l.Count; i++)
                if (Math.Abs(l[i].C - l[i - 1].C) + Math.Abs(l[i].R - l[i - 1].R) != 1) return "V2:not_connected";
        }
        var lane = m.LaneCells();
        for (int r = 0; r < MapCandidate.N; r++)
            for (int c = 0; c < MapCandidate.N; c++)
                if (m.G[r, c] == '=' && !lane.Contains(new Cell(c, r))) return "V2:orphan_road";
        return null;
    }

    /// <summary>V3 vision safety: nothing buildable inside the keep-out (ring + 2×2 corner blocks with fiducials).</summary>
    public static string? V3Vision(MapCandidate m)
    {
        for (int r = 0; r < MapCandidate.N; r++)
            for (int c = 0; c < MapCandidate.N; c++)
                if (MapCandidate.KeepOut(c, r) && m.G[r, c] is '.' or '#') return "V3:buildable_in_keepout";
        return null;
    }

    /// <summary>V4 playability: ≥ 60 buildable cells within 3 cells of lanes; no lane stretch of > 8 cells without a
    /// buildable cell within 2 cells.</summary>
    public static string? V4Playability(MapCandidate m)
    {
        var lane = m.LaneCells();
        if (BuildableNear(m, lane, 3.0) < 60) return "V4:few_buildable";
        var build = m.Buildable().ToList();
        foreach (var l in m.Lanes)
        {
            int run = 0;
            foreach (var x in l)
            {
                bool near = build.Any(b => (b.C - x.C) * (b.C - x.C) + (b.R - x.R) * (b.R - x.R) <= 4);
                run = near ? 0 : run + 1;
                if (run > 8) return "V4:uncovered_stretch";
            }
        }
        return null;
    }

    /// <summary>V8 diversity: lane-cell Jaccard with every accepted stage &lt; 0.5; entrance side differs from previous.</summary>
    public static string? V8Diversity(MapCandidate m, IEnumerable<MapCandidate> accepted, int prevSide)
    {
        if (m.EntranceSide == prevSide) return "V8:same_entrance_side";
        foreach (var a in accepted)
            if (MapGen.Jaccard(m.LaneCells(), a.LaneCells()) >= 0.5) return "V8:similar_lanes";
        return null;
    }
}
