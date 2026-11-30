using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server;

/// <summary>
/// Command line (`dotnet Tensei.Server.dll &lt;command&gt;`):
///   admin set-password            read the teacher password from stdin (never from argv)
///   seed-dev --codes-out FILE [--demo-content]   25 provisional fictional students (dev only); codes → FILE (0600)
///   migrate                       create/upgrade the database
///   avatar check FILE | import ID FILE [--third-party] [--public-consent] | remove ID | report ID
///   avatar vroid-login | vroid-code URL_OR_CODE | vroid-fetch ID MODEL_ID [--third-party] [--public-consent]   (REQ-0014)
/// </summary>
public static class Cli
{
    public static bool IsCommand(string a) => a is "admin" or "seed-dev" or "migrate" or "dev-private" or "test-run" or "avatar" or "prism-unit";

    public static async Task<int> RunAsync(string[] args)
    {
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        b.Configuration.AddEnvironmentVariables();
        TenseiApp.AddServices(b.Services, b.Configuration);
        await using var sp = b.Services.BuildServiceProvider();
        sp.GetRequiredService<Db>().Migrate();
        switch (args[0])
        {
            case "test-run" when args.Length > 1 && long.TryParse(args[1], out var runId):
                sp.GetRequiredService<TestEnv.TestEnvService>().Execute(runId);   // isolated child of the test-env worker
                return 0;
            case "migrate":
                Console.WriteLine("database ok");
                return 0;
            case "admin" when args.Length > 1 && args[1] == "set-password":
            {
                var pw = Console.In.ReadLine()?.Trim() ?? "";
                sp.GetRequiredService<TeacherService>().SetPassword(pw, "先生");
                Console.WriteLine("teacher password set");
                return 0;
            }
            case "seed-dev":
                return SeedDev(sp, args);
            case "avatar" when args.Length > 1:
                return await Avatars.AvatarCli.RunAsync(sp, args);
            case "prism-unit":
                return Prism.PrismUnitCli.Run(sp, args);
            case "dev-private":
            {
                var i = Array.IndexOf(args, "--out");
                if (i < 0 || i + 1 >= args.Length) { Console.Error.WriteLine("--out DIR required"); return 2; }
                DemoContent.WritePrivate(Paths.Expand(args[i + 1]), sp.GetRequiredService<TenseiOptions>().Season);
                Console.WriteLine("provisional dev private repo written");
                return 0;
            }
            default:
                Console.Error.WriteLine("usage: admin set-password | seed-dev --codes-out FILE [--demo-content] | migrate");
                return 2;
        }
    }

    /// <summary>Provisional fictional class (D12) until Track D's 25-student fixture is merged. Nicknames only.</summary>
    public static readonly (string Id, string Nick, string Reading)[] ProvisionalClass =
    [
        ("aoi", "アオイ", "あおい"), ("ami", "アミ", "あみ"), ("emi", "エミ", "えみ"), ("haru", "ハル", "はる"), ("hina", "ヒナ", "ひな"),
        ("jun", "ジュン", "じゅん"), ("kai", "カイ", "かい"), ("ken", "ケン", "けん"), ("kou", "コウ", "こう"), ("mao", "マオ", "まお"),
        ("mei", "メイ", "めい"), ("mina", "ミナ", "みな"), ("nana", "ナナ", "なな"), ("noa", "ノア", "のあ"), ("ren", "レン", "れん"),
        ("rina", "リナ", "りな"), ("riku", "リク", "りく"), ("ryo", "リョウ", "りょう"), ("saki", "サキ", "さき"), ("sho", "ショウ", "しょう"),
        ("sora", "ソラ", "そら"), ("taku", "タク", "たく"), ("toma", "トーマ", "とーま"), ("yui", "ユイ", "ゆい"), ("yuto", "ユウト", "ゆうと"),
    ];

    static int SeedDev(IServiceProvider sp, string[] args)
    {
        var o = sp.GetRequiredService<TenseiOptions>();
        if (!o.DevMode) { Console.Error.WriteLine("seed-dev requires Tensei__DevMode=true"); return 2; }
        var outIdx = Array.IndexOf(args, "--codes-out");
        if (outIdx < 0 || outIdx + 1 >= args.Length) { Console.Error.WriteLine("--codes-out FILE required"); return 2; }
        var outFile = Paths.Expand(args[outIdx + 1]);
        var students = sp.GetRequiredService<StudentService>();
        var lines = new StringBuilder("# class_tensei dev instance — provisional fictional students: id<TAB>nickname<TAB>login code\n");
        var i = 0;
        foreach (var (id, nick, reading) in ProvisionalClass)
        {
            string code;
            if (students.Get(id) == null)
                code = students.Create(new StudentInput(id, nick, reading, i, true, true, $"{(char)('A' + i / 5)}-{i % 5 + 1}", 1.0 + i % 5 * 1.2, 1.0 + i / 5 * 1.0), "seed-dev");
            else code = students.RegenerateCode(id, "seed-dev");
            lines.Append(id).Append('\t').Append(nick).Append('\t').Append(LoginCodes.Format(code)).Append('\n');
            i++;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
        File.WriteAllText(outFile, lines.ToString());
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(outFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        if (args.Contains("--demo-content")) DemoContent.Seed(sp);
        Console.WriteLine($"seeded {ProvisionalClass.Length} students; codes written to the codes file");
        return 0;
    }
}

/// <summary>Provisional demo units/items for the dev instance (clearly marked; replaced by Track D's fixture through ingest).</summary>
public static class DemoContent
{
    /// <summary>
    /// PROVISIONAL dev-only private repo (30-content-format §5) until Track D's stage pipeline produces the real one:
    /// 15 simple valid stages and the balance tables with the design defaults (10-game-rules §20). Never used in production.
    /// </summary>
    public static void WritePrivate(string dir, string season)
    {
        Directory.CreateDirectory(Path.Combine(dir, "balance"));
        File.WriteAllText(Path.Combine(dir, "README.md"), "PROVISIONAL dev private repo generated by `Tensei.Server dev-private` (REQ-0006). Replace with the stage pipeline output (REQ-0008).\n");
        File.WriteAllText(Path.Combine(dir, "balance", "cooldown_seconds.yaml"), "levels: [2, 4, 6, 8, 10, 12, 14, 16, 18, 20]\n");
        File.WriteAllText(Path.Combine(dir, "balance", "price_gold.yaml"), "levels: [40, 70, 100, 140, 190, 250, 320, 400, 490, 600]\n");
        var sd = Path.Combine(dir, "stages", season);
        Directory.CreateDirectory(sd);
        string[] names = ["始まりの草原", "小川の橋", "霧の街道", "古い砦", "門番の関", "砂の道", "星見の丘", "雪の峠", "影の森", "黒竜の巣", "風の谷", "灰の街", "魔の回廊", "月の祭壇", "魔王の城"];
        string[] themes = ["plains", "plains", "forest", "forest", "castle", "desert", "plains", "snow", "forest", "void", "plains", "desert", "castle", "snow", "void"];
        for (var n = 0; n < 15; n++)
        {
            var id = Services.StageProvider.Order[n];
            File.WriteAllText(Path.Combine(sd, id + ".yaml"), StageYaml(id, names[n], themes[n], 4 + n % 9, n));
        }
    }

    /// <summary>A valid 18×18 stage: entrance at the top (column ec), lane down to row 7, across to column 8, down to the temple (rows 14–15).</summary>
    public static string StageYaml(string id, string name, string theme, int ec, int n)
    {
        var lane = new List<(int C, int R)>();
        for (var r = 0; r <= 7; r++) lane.Add((ec, r));
        var step = ec < 8 ? 1 : -1;
        for (var c = ec + step; ec != 8 && c != 8 + step; c += step) lane.Add((c, 7));
        for (var r = 8; r <= 14; r++) lane.Add((8, r));
        var grid = new char[18, 18];
        for (var r = 0; r < 18; r++)
            for (var c = 0; c < 18; c++)
                grid[r, c] = r is 0 or 17 || c is 0 or 17 || ((r <= 1 || r >= 16) && (c <= 1 || c >= 16)) ? '~' : '.';
        foreach (var (c, r) in lane) grid[r, c] = '=';
        grid[0, ec] = 'E';
        foreach (var (c, r) in new[] { (8, 14), (9, 14), (8, 15), (9, 15) }) grid[r, c] = 'T';
        if (grid[4, 3] == '.') grid[4, 3] = '#';
        if (grid[11, 13] == '.') grid[11, 13] = '#';
        var rows = Enumerable.Range(0, 18).Select(r => "    - \"" + new string(Enumerable.Range(0, 18).Select(c => grid[r, c]).ToArray()) + "\"");
        var cells = string.Join(",", lane.Select(p => $"[{p.C},{p.R}]"));
        var act = id[0] - '0'; var idx = id[2] - '0';
        var groups = idx == 5
            ? $"  - {{ at_s: 2.0, enemy: grunt, count: {6 + n}, interval_s: 1.2, lane: A, level: {act} }}\n  - {{ at_s: 25.0, enemy: {(act == 1 ? "boss_gate" : act == 2 ? "boss_dragon" : "boss_lord")}, count: 1, interval_s: 1.0, lane: A, level: 1 }}\n"
            : $"  - {{ at_s: 2.0, enemy: grunt, count: {6 + n}, interval_s: 1.5, lane: A, level: {act} }}\n  - {{ at_s: 20.0, enemy: {(n % 2 == 0 ? "archer" : "brute")}, count: {2 + n / 3}, interval_s: 2.0, lane: A, level: {act} }}\n";
        return $"schema: 1\nid: \"{id}\"\nact: {act}\nindex: {idx}\nwall: {(idx == 5 ? "true" : "false")}\nname: {name}\ntheme: {theme}\n" +
               $"map:\n  rows:\n{string.Join("\n", rows)}\n  lanes:\n    - id: A\n      cells: [{cells}]\ngroups:\n{groups}";
    }

    static readonly string[] Shapes = ["self_circle", "circle", "line", "cone"];
    static readonly string[] ItemNames = ["疾風の靴", "鉄の盾", "賢者の指輪", "炎の剣", "癒しの首飾り", "鷹の目", "守りのお守り", "雷の腕輪"];

    public static void Seed(IServiceProvider sp)
    {
        var db = sp.GetRequiredService<Db>();
        var clock = sp.GetRequiredService<IClock>();
        var now = Jst.Iso(clock.Now);
        var n = 0;
        foreach (var (id, nick, _) in Cli.ProvisionalClass)
        {
            if (db.Q(c => c.ExecuteScalar<long>("SELECT COUNT(*) FROM revisions WHERE student_id=@id", new { id })) > 0) { n++; continue; }
            int[][] patterns = [[4, 7, 5, 4], [8, 3, 3, 6], [3, 5, 8, 4], [5, 5, 5, 5], [6, 6, 2, 6]];
            var st = patterns[n % patterns.Length];
            var shape = Shapes[n % Shapes.Length];
            var unit = JsonNode.Parse($$"""
                {"schema": 1, "name": "{{nick}}の{{(n % 3 == 0 ? "魔導士" : n % 3 == 1 ? "騎士" : "弓使い")}}",
                 "stats": {"hp": {{st[0]}}, "atk": {{st[1]}}, "range": {{st[2]}}, "speed": {{st[3]}}},
                 "skill": {"name": "{{(n % 2 == 0 ? "氷の輪" : "光の矢")}}", "trigger": {"kind": "enemy_in_range"},
                   "params": {"radius": {"type": "cells", "value": 2}, "power": {"type": "power", "value": {{100 + n * 5}} } },
                   "preview": {"shape": "{{shape}}", "radius": 2} } }
                """)!.AsObject();
            var lua = "function cast(me)\n  local foes = me:area(\"self_circle\", { radius = P.radius })\n  me:damage(foes, { power = P.power })\nend\n";
            var card = "# {{unit.name}}\n体力 {{value.hp}}・攻撃 {{value.atk}}・射程 {{value.range}}・速さ {{value.speed}}\n## スキル「{{skill.name}}」 {{cooldown}}\n自分のまわり{{P.radius}}マスの敵に攻撃力の{{P.power}}%のダメージを与える。\n";
            var item = JsonNode.Parse($$"""
                {"schema": 1, "name": "{{ItemNames[n % ItemNames.Length]}}{{(n >= ItemNames.Length ? "・改" + (n / ItemNames.Length) : "")}}",
                 "stats": {"{{Stats.Keys[n % 4]}}": 2, "{{Stats.Keys[(n + 1) % 4]}}": -1}, "hooks": [], "params": { } }
                """)!.AsObject();
            var icard = "# {{item.name}}\n{{price}}\n作：{{author}}\n";
            var sha = $"demo{n:D36}";
            db.Q(c => c.Execute("""
                INSERT INTO revisions(student_id,kind,commit_sha,tree_id,status,ingested_at,approved_at,spec_json) VALUES(@id,'unit',@sha,@t1,'approved',@now,@now,@u);
                INSERT INTO revisions(student_id,kind,commit_sha,tree_id,status,ingested_at,approved_at,spec_json) VALUES(@id,'item',@sha,@t2,'approved',@now,@now,@i);
                INSERT OR REPLACE INTO levels(student_id,measure,level,provisional,set_at) VALUES(@id,'cooldown',@cl,1,@now);
                INSERT OR REPLACE INTO levels(student_id,measure,level,provisional,set_at) VALUES(@id,'price',@pl,1,@now);
                """, new
            {
                id, sha, now, t1 = $"demo-unit-{id}", t2 = $"demo-item-{id}",
                u = ContentSpec.ToSpecJson(unit, lua, card), i = ContentSpec.ToSpecJson(item, "", icard),
                cl = 3 + n % 6, pl = 1 + n % 5,
            }));
            n++;
        }
    }
}
