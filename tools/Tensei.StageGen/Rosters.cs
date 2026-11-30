using Tensei.Content;
using Tensei.Core;

namespace Tensei.StageGen;

/// <summary>A reference roster: units + the items they hold (70-stage-pipeline §6). Stages are calibrated against these
/// only — never against the class's actual roster (spec 3.9).</summary>
public sealed class Roster
{
    public string Name = "";
    public List<UnitSpec> Units = new();
    public List<ItemSpec> Items = new();
    /// <summary>Per unit: role used by placement strategies (tank / support / line / dps).</summary>
    public Dictionary<string, string> Roles = new();
    public Dictionary<string, string> Preview = new();
    /// <summary>REQ-0015: pieces that never move (absent students): kept where they stood on the first day.</summary>
    public Dictionary<string, Placement> Pinned = new();
}

public static class Rosters
{
    static UnitSpec Clone(UnitSpec u) => BundleJson.Parse(BundleJson.Write(new SimBundle { Units = { u } })).Units[0];

    public static Roster Load(string name, string contentRoot, string rosterYaml, IReadOnlyList<int> cooldownSeconds,
                              int allowancePoints)
    {
        var r = name switch
        {
            "fixture25" => Fixture(contentRoot, rosterYaml, cooldownSeconds),
            "weak25" => Synthetic("weak25", contentRoot, cooldownSeconds, weak: true),
            "balanced25" => Synthetic("balanced25", contentRoot, cooldownSeconds, weak: false),
            _ => throw new ArgumentException($"unknown roster {name}"),
        };
        r.Name = name;
        Allowance(r, allowancePoints);
        r.Units.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        r.Items.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return r;
    }

    static int Ticks(IReadOnlyList<int> table, int level) => table[level - 1] * 20;

    static string Role(StudentContent c) => RoleOf(c.Unit!.Stats, c.SkillLua ?? "");

    /// <summary>Placement role of a unit from its stats and skill script (tank / line / support / dps).</summary>
    public static string RoleOf(StatBlock stats, string lua)
    {
        if (stats.Hp >= 8 || lua.Contains("me:taunt")) return "tank";
        if (lua.Contains("\"line\"")) return "line";
        if (lua.Contains("me:heal") || lua.Contains("me:shield") || lua.Contains("me:hot") || lua.Contains("me:buff")
            || lua.Contains("me:cooldown_cut") || lua.Contains("hasten_revive")) return "support";
        return "dps";
    }

    static Roster Fixture(string contentRoot, string rosterYaml, IReadOnlyList<int> cd)
    {
        var nick = new Dictionary<string, string>();
        foreach (var line in File.ReadAllLines(rosterYaml))
        {
            var m = System.Text.RegularExpressions.Regex.Match(line, @"id:\s*([a-z0-9_]+),\s*nickname:\s*([^,]+),");
            if (m.Success) nick[m.Groups[1].Value] = m.Groups[2].Value.Trim();
        }
        var r = new Roster();
        int slot = 0;
        foreach (var dir in Directory.GetDirectories(Path.Combine(contentRoot, "students")).OrderBy(x => x, StringComparer.Ordinal))
        {
            var c = StudentFolder.Load(dir).Value;
            if (c?.Unit == null) continue;
            var id = c.Id;
            var equipped = new List<string>();
            if (c.Item != null)
            {
                r.Items.Add(SpecFactory.ToItemSpec(c, nick.GetValueOrDefault(id, id), "fixture"));
                equipped.Add(id);
            }
            // votes are unknown before the class votes: levels 5–6 (70 §5 progression allowance)
            var u = SpecFactory.ToUnitSpec(c, nick.GetValueOrDefault(id, id), "fixture", Ticks(cd, slot % 2 == 0 ? 5 : 6), equipped);
            r.Units.Add(u);
            r.Roles[id] = Role(c);
            r.Preview[id] = c.SkillLua != null && c.SkillLua.Contains("\"line\"") ? "line" : "";
            slot++;
        }
        return r;
    }

    /// <summary>Synthetic 25: the teacher's reference cards (low/mid/high skills) with tank/dps/support stat profiles,
    /// or 25 default units 「見習い」 for weak25.</summary>
    static Roster Synthetic(string name, string contentRoot, IReadOnlyList<int> cd, bool weak)
    {
        var r = new Roster();
        var cards = weak
            ? new[] { StudentFolder.Load(Path.Combine(contentRoot, "default_unit")).Value! }
            : new[] { "skill_low", "skill_mid", "skill_high" }.Select(s => StudentFolder.Load(Path.Combine(contentRoot, "reference_cards", s)).Value!).ToArray();
        var profiles = new (int H, int A, int R, int S, string Role)[]
        {
            (9, 3, 3, 5, "tank"), (4, 7, 6, 3, "dps"), (5, 5, 5, 5, "dps"), (3, 8, 7, 2, "dps"), (6, 4, 6, 4, "support"),
        };
        for (int i = 0; i < 25; i++)
        {
            var c = cards[i % cards.Length];
            var id = $"{(weak ? "w" : "b")}{i + 1:00}";
            c.Id = id;
            var u = Clone(SpecFactory.ToUnitSpec(c, id, "reference", Ticks(cd, i % 2 == 0 ? 5 : 6), new List<string>()));
            u.Id = id;
            var p = weak ? (5, 5, 5, 5, "dps") : profiles[i % profiles.Length];
            u.Stats = new StatBlock(p.Item1, p.Item2, p.Item3, p.Item4);
            r.Units.Add(u);
            r.Roles[id] = p.Item5;
            r.Preview[id] = "";
        }
        return r;
    }

    /// <summary>Progression allowance (70 §5): extra stat points through up to two pseudo-items (item caps ±3, Σ+ ≤ 4).</summary>
    static void Allowance(Roster r, int points)
    {
        if (points <= 0) return;
        int a = Math.Min(points, 4), b = Math.Min(points - a, 4);
        foreach (var role in new[] { "tank", "dps", "support", "line" })
        {
            for (int k = 0; k < 2; k++)
            {
                int pts = k == 0 ? a : b;
                if (pts <= 0) continue;
                var s = role == "tank" ? Split(pts, hp: true) : role == "support" ? new StatBlock(Math.Min(3, pts / 2 + pts % 2), 0, Math.Min(3, pts / 2), 0)
                        : Split(pts, hp: false);
                r.Items.Add(new ItemSpec { Id = $"zz_allow_{role}_{k}", AuthorNickname = "-", Name = "成長分", Revision = "allowance", Stats = s });
            }
        }
        foreach (var u in r.Units)
        {
            var role = r.Roles.GetValueOrDefault(u.Id, "dps");
            for (int k = 0; k < 2; k++)
                if (r.Items.Any(i => i.Id == $"zz_allow_{role}_{k}")) u.Equipped.Add($"zz_allow_{role}_{k}");
        }
    }

    static StatBlock Split(int pts, bool hp) => hp
        ? new StatBlock(Math.Min(3, pts), Math.Max(0, Math.Min(3, pts - 3)), 0, 0)
        : new StatBlock(0, Math.Min(3, pts), 0, Math.Max(0, Math.Min(3, pts - 3)));

    /// <summary>Allowance points at stage n: min(max, floor(cumulative win gold of stages 1…n−1 / gold_per_point)).</summary>
    public static int AllowancePoints(int stageNo, int goldPerPoint, int maxPoints)
    {
        int gold = 0;
        for (int k = 1; k < stageNo; k++) gold += 100 + 20 * (k - 1);
        return Math.Min(maxPoints, gold / goldPerPoint);
    }
}
