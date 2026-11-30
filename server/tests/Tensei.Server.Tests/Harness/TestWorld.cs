using System.Text;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Tests;

/// <summary>Files a server needs on disk: private repo (stages + hidden tables), cabinet/sim tokens. All under a temp dir.</summary>
public static class TestWorld
{
    /// <summary>Hidden cooldown table used in tests — deliberately odd values so a leak is detectable by a grep.</summary>
    public static readonly double[] HiddenCooldown = [3.35, 5.45, 7.55, 9.65, 12.75, 15.85, 19.95, 24.15, 30.25, 41.35];
    public static readonly int[] Prices = [40, 70, 100, 140, 190, 250, 320, 400, 490, 600];

    /// <summary>REQ-0018: tools/prism/prism.sh of this checkout.</summary>
    public static string PrismToolPath()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var f = Path.Combine(d.FullName, "tools", "prism", "prism.sh");
            if (File.Exists(f)) return f;
        }
        return "tools/prism/prism.sh";
    }

    public static string CreateStateTree(string root)
    {
        var priv = Path.Combine(root, "private");
        Directory.CreateDirectory(Path.Combine(priv, "balance"));
        File.WriteAllText(Path.Combine(priv, "balance", "cooldown_seconds.yaml"), "levels: [" + string.Join(", ", HiddenCooldown.Select(d => d.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]\n");
        File.WriteAllText(Path.Combine(priv, "balance", "price_gold.yaml"), "levels: [" + string.Join(", ", Prices) + "]\n");
        var dir = Path.Combine(priv, "stages", "s1");
        Directory.CreateDirectory(dir);
        foreach (var id in StageProvider.Order) File.WriteAllText(Path.Combine(dir, id + ".yaml"), StageYaml(id));
        File.WriteAllText(Path.Combine(root, "cabinet_token"), "cabinet-test-token-0123456789");
        File.WriteAllText(Path.Combine(root, "sim_token"), "sim-test-token-0123456789");
        File.WriteAllText(Path.Combine(root, "webhook_secret"), "webhook-secret-0123456789");
        return priv;
    }

    /// <summary>A valid 18×18 stage (10-game-rules §2): entrance top, straight lane down column 8, temple at rows 14–15.</summary>
    public static string StageYaml(string id)
    {
        var rows = new List<string>();
        for (var r = 0; r < 18; r++)
        {
            var sb = new StringBuilder();
            for (var c = 0; c < 18; c++)
            {
                var ring = r is 0 or 17 || c is 0 or 17 || ((r <= 1 || r >= 16) && (c <= 1 || c >= 16));
                char ch = ring ? '~' : '.';
                if (c == 8 && r <= 13) ch = r == 0 ? 'E' : '=';
                if (r is 14 or 15 && c is 8 or 9) ch = 'T';
                if (r == 5 && c is 3 or 4) ch = '#';
                sb.Append(ch);
            }
            rows.Add(sb.ToString());
        }
        var lane = string.Join(",", Enumerable.Range(0, 15).Select(r => $"[8,{r}]"));
        var act = id[0] - '0'; var idx = id[2] - '0';
        return $"""
            schema: 1
            id: "{id}"
            act: {act}
            index: {idx}
            wall: {(idx == 5 ? "true" : "false")}
            name: テストステージ{id}
            theme: plains
            map:
              rows:
            {string.Join("\n", rows.Select(r => $"    - \"{r}\""))}
              lanes:
                - id: A
                  cells: [{lane}]
            groups:
              - {"{"} at_s: 2.0, enemy: grunt, count: 5, interval_s: 1.5, lane: A, level: 1 {"}"}
            """;
    }

    /// <summary>Inserts an approved unit + item for a student, with levels (bypasses voting; for shop/bundle tests).</summary>
    public static void ApproveContent(Db db, string sid, int cooldownLevel = 4, int priceLevel = 2, bool provisional = false, string? itemName = null)
    {
        var unit = """{"yaml":{"schema":1,"name":"@SIDの騎士","stats":{"hp":5,"atk":5,"range":5,"speed":5},"skill":{"name":"斬撃","trigger":{"kind":"enemy_in_range"},"params":{"power":{"type":"power","value":150}},"preview":{"shape":"self_circle","radius":2}}},"lua":"function cast(me) me:damage(me:find(\"most_advanced\"), {power = P.power}) end","card":"# {{unit.name}}\n## スキル「{{skill.name}}」 {{cooldown}}\n攻撃力の{{P.power}}%のダメージ。"}""".Replace("@SID", sid);
        var item = """{"yaml":{"schema":1,"name":"@NAME","stats":{"speed":2,"hp":-1},"hooks":[],"params":{}},"lua":"","card":"# {{item.name}}\n{{price}}\n作：{{author}}"}""".Replace("@NAME", itemName ?? sid + "の靴");
        db.Q(c => c.Execute("""
            INSERT INTO revisions(student_id,kind,commit_sha,tree_id,status,ingested_at,approved_at,spec_json) VALUES(@sid,'unit','c0ffee0000000000000000000000000000000000',@t1,'approved','2027-04-01T00:00:00+09:00','2027-04-01T00:00:00+09:00',@unit);
            INSERT INTO revisions(student_id,kind,commit_sha,tree_id,status,ingested_at,approved_at,spec_json) VALUES(@sid,'item','c0ffee0000000000000000000000000000000000',@t2,'approved','2027-04-01T00:00:00+09:00','2027-04-01T00:00:00+09:00',@item);
            INSERT OR REPLACE INTO levels(student_id,measure,level,provisional,set_at) VALUES(@sid,'cooldown',@cl,@p,'2027-04-01T00:00:00+09:00');
            INSERT OR REPLACE INTO levels(student_id,measure,level,provisional,set_at) VALUES(@sid,'price',@pl,@p,'2027-04-01T00:00:00+09:00');
            """, new { sid, t1 = "unit-" + sid + Guid.NewGuid().ToString("N")[..6], t2 = "item-" + sid + Guid.NewGuid().ToString("N")[..6], unit, item, cl = cooldownLevel, pl = priceLevel, p = provisional ? 1 : 0 }));
    }

    public static readonly string[] Ids = Cli.ProvisionalClass.Select(c => c.Id).ToArray();
}
