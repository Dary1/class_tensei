using Tensei.Content;
using Tensei.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Tensei.StageGen;

/// <summary>Class-state file (REQ-0015, private `pipeline/class_state.yaml`): the voted levels of the class the season is
/// validated against. Before the semester it models the fixture class (D12) with the levels a class typically votes;
/// mid-term the teacher exports the real class's approved levels (`tools/balance/export_class_state.py`).</summary>
public sealed class ClassState
{
    public int Schema { get; set; } = 1;
    public string Source { get; set; } = "fixture-model";
    public Dictionary<string, int> CooldownLevels { get; set; } = new() { ["default"] = 5 };
    public Dictionary<string, int> PriceLevels { get; set; } = new() { ["default"] = 5 };
    /// <summary>Gold per student already earned (mid-term export); null → computed from the win schedule.</summary>
    public int? GoldNow { get; set; }
    /// <summary>Students who equip without thinking (the first three items they own, alphabetical) — a real class has some.</summary>
    public List<string> Careless { get; set; } = new();
    /// <summary>Students who never shop (always absent): their unit fights without items.</summary>
    public List<string> NoShopping { get; set; } = new();
    /// <summary>Stage the class is on when exported (mid-term); stages before it are history.</summary>
    public string? CurrentStage { get; set; }
    public static ClassState Load(string? path)
    {
        if (path == null || !File.Exists(path)) return new ClassState();
        var d = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).IgnoreUnmatchedProperties().Build();
        return d.Deserialize<ClassState>(File.ReadAllText(path)) ?? new ClassState();
    }
    public int Cd(string id) => CooldownLevels.TryGetValue(id, out var v) ? v : CooldownLevels.GetValueOrDefault("default", 5);
    public int Price(string id) => PriceLevels.TryGetValue(id, out var v) ? v : PriceLevels.GetValueOrDefault("default", 5);
}

/// <summary>The ACTUAL class content at the economy state reachable on a given day (REQ-0015 V9): the students' approved
/// units with their voted cooldown levels, and the items each student can have bought with the gold earned so far.
/// Replaces the pseudo-item "progression allowance" (70 §5/S7), which granted every unit +4…+6 pure, role-matched stat
/// points plus its own item for free — about twice the basic-attack DPS real trade-off items give (REQ-0015 analysis).</summary>
public sealed class ClassModel
{
    public readonly List<UnitSpec> Units = new();
    public readonly List<ItemSpec> Catalogue = new();
    public readonly Dictionary<string, string> Roles = new();
    public readonly Dictionary<string, int> PriceGold = new();
    public ClassState State = new();

    public static ClassModel Load(string contentRoot, string rosterYaml, IReadOnlyList<int> cooldownSeconds, IReadOnlyList<int> priceTable, ClassState st)
    {
        var nick = new Dictionary<string, string>();
        foreach (var line in File.ReadAllLines(rosterYaml))
        {
            var m = System.Text.RegularExpressions.Regex.Match(line, @"id:\s*([a-z0-9_]+),\s*nickname:\s*([^,]+),");
            if (m.Success) nick[m.Groups[1].Value] = m.Groups[2].Value.Trim();
        }
        var cm = new ClassModel { State = st };
        foreach (var dir in Directory.GetDirectories(Path.Combine(contentRoot, "students")).OrderBy(x => x, StringComparer.Ordinal))
        {
            var c = StudentFolder.Load(dir).Value;
            if (c?.Unit == null) continue;
            var lvl = Math.Clamp(st.Cd(c.Id), 1, 10);
            cm.Units.Add(SpecFactory.ToUnitSpec(c, nick.GetValueOrDefault(c.Id, c.Id), "class", cooldownSeconds[lvl - 1] * 20, new List<string>()));
            cm.Roles[c.Id] = Rosters.RoleOf(c.Unit.Stats, c.SkillLua ?? "");
            if (c.Item != null)
            {
                cm.Catalogue.Add(SpecFactory.ToItemSpec(c, nick.GetValueOrDefault(c.Id, c.Id), "class"));
                cm.PriceGold[c.Id] = priceTable[Math.Clamp(st.Price(c.Id), 1, 10) - 1];
            }
        }
        cm.Units.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        cm.Catalogue.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return cm;
    }

    /// <summary>Gold one student has earned before the first attempt of stage n after `losses` lost waves in total
    /// (10-game-rules §13: start 100, win 100 + 20(k−1), loss floor(0.3·win/10)·10).</summary>
    public static int GoldBefore(int stageNo, int lossesOnThisStage)
    {
        int g = 100;
        for (int k = 1; k < stageNo; k++) g += Win(k);
        g += lossesOnThisStage * Loss(stageNo);
        return g;
    }
    public static int Win(int k) => 100 + 20 * (k - 1);
    public static int Loss(int k) => Win(k) * 3 / 100 * 10;

    /// <summary>How well an item's stat deltas fit a role (a thoughtful student's choice; hooks are not scored).</summary>
    public static double Fit(string role, StatBlock s) => role switch
    {
        "tank" => 3.0 * s.Hp + 0.5 * s.Atk + 0.5 * s.Range + 0.5 * s.Speed,
        "support" => 1.0 * s.Hp + 1.5 * s.Atk + 2.0 * s.Range + 1.0 * s.Speed,
        _ => 0.3 * s.Hp + 3.0 * s.Atk + 1.0 * s.Range + 2.5 * s.Speed,
    };

    /// <summary>Roster at the given gold. `thoughtful`: each student buys, within its gold, the items that fit its role best
    /// (positive fit only, best first) and equips the best three. Careless: buys the cheapest items in catalogue order and
    /// equips the first three it owns (alphabetical, as the REQ-0012 driver did).</summary>
    public Roster At(int gold, bool thoughtful, string name)
    {
        var r = new Roster { Name = name };
        var json = BundleJson.Write(new SimBundle { Units = Units, Items = Catalogue });
        var copy = BundleJson.Parse(json);
        r.Units = copy.Units;
        var used = new HashSet<string>();
        foreach (var u in r.Units)
        {
            var role = Roles.GetValueOrDefault(u.Id, "dps");
            r.Roles[u.Id] = role;
            r.Preview[u.Id] = "";
            if (State.NoShopping.Contains(u.Id)) { u.Equipped = new List<string>(); continue; }
            bool think = thoughtful && !State.Careless.Contains(u.Id);
            IEnumerable<ItemSpec> order = think
                ? Catalogue.Where(i => Fit(role, i.Stats) > 0).OrderByDescending(i => Fit(role, i.Stats)).ThenBy(i => i.Id, StringComparer.Ordinal)
                : Catalogue.OrderBy(i => PriceGold[i.Id]).ThenBy(i => i.Id, StringComparer.Ordinal);
            int left = gold;
            var owned = new List<string>();
            foreach (var it in order)
            {
                if (owned.Count == 3) break;
                if (PriceGold[it.Id] > left) continue;
                left -= PriceGold[it.Id];
                owned.Add(it.Id);
            }
            u.Equipped = think ? owned : owned.OrderBy(x => x, StringComparer.Ordinal).ToList();
            foreach (var e in u.Equipped) used.Add(e);
        }
        r.Items = copy.Items.Where(i => used.Contains(i.Id)).ToList();
        return r;
    }
}
