using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Tensei.Server.Services;
using Xunit;

namespace Tensei.Server.Tests;

/// <summary>Student and teacher pages through the real HTTP pipeline.</summary>
[Trait("Category", "Integration")]
public class WebTests
{
    [Fact]
    public async Task Every_student_and_teacher_page_renders_in_japanese()
    {
        var (h, cab, ids) = await DayLoopHelpers.PlayedDayAsync();
        await using var _c = cab; using var _h = h;
        var s = await h.LoginAsync(ids[0]);
        var waveId = h.Today()!.WaveId!.Value;
        foreach (var p in new[] { "/", "/unit", "/shop", "/equip", "/records", "/logs", "/waves", $"/waves/{waveId}", $"/items/{ids[1]}", "/preview", "/vote", "/test" })
        {
            var r = await s.GetAsync(p);
            Assert.True(r.StatusCode == HttpStatusCode.OK, p + " " + r.StatusCode);
            var html = await r.Content.ReadAsStringAsync();
            Assert.Contains("lang=\"ja\"", html);
            Assert.Contains("name=\"viewport\"", html);
        }
        var t = await h.LoginTeacherAsync();
        foreach (var p in new[] { "/admin", "/admin/students", "/admin/content", "/admin/game", "/admin/schedule", "/admin/announcements", "/admin/vision", "/admin/audit", "/admin/sessions", "/admin/ending" })
            Assert.True((await t.GetAsync(p)).StatusCode == HttpStatusCode.OK, p);
    }

    [Fact]
    public async Task Paused_schedule_shows_the_paused_state_not_a_next_wave_time()
    {
        // REQ-0017 (audit minor 3): the dev instance said 「次のウェーブ：…12:00」 while the daily schedule was paused.
        var (h, cab, ids) = await DayLoopHelpers.PlayedDayAsync();
        await using var _c = cab; using var _h = h;
        var game = h.Get<Tensei.Server.Game.GameService>();
        Assert.NotNull(game.NextWaveAt());
        var t = await h.LoginTeacherAsync();
        Assert.Contains("毎日のウェーブを一時停止しました", h.Get<Tensei.Server.Game.AdminActions>().SetPaused(true, "test"));
        Assert.Null(game.NextWaveAt());
        Assert.Null(h.Get<Tensei.Server.Cabinet.CabinetFeed>().BoardMap()!["next_wave_at"]);
        Assert.Equal("paused", (string?)h.Get<Tensei.Server.Cabinet.CabinetFeed>().BoardMap()!["game_state"]);
        var s = await h.LoginAsync(ids[0]);
        var home = await s.GetStringAsync("/");
        Assert.Contains("一時停止中", home);
        Assert.DoesNotContain("次のウェーブ：<b>", home);
        var admin = await t.GetStringAsync("/admin");
        Assert.Contains("一時停止中", admin);
        Assert.DoesNotMatch(@"次のウェーブ：\d", admin);
        h.Get<Tensei.Server.Game.AdminActions>().SetPaused(false, "test");
        Assert.NotNull(game.NextWaveAt());
        Assert.Contains("次のウェーブ：<b>", await s.GetStringAsync("/"));
    }

    [Fact]
    public async Task Shop_purchase_and_equip_through_forms()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(3);
        TestWorld.ApproveContent(h.Db, ids[1], priceLevel: 2);   // 70 G
        TestWorld.ApproveContent(h.Db, ids[2], priceLevel: 3);   // 100 G
        var c = await h.LoginAsync(ids[0]);
        var shop = await c.GetStringAsync("/shop");
        Assert.Contains("70 G", shop);
        Assert.Contains("作：" + Cli.ProvisionalClass[1].Nick, shop);
        var r = await ServerHarness.PostFormAsync(c, $"/shop?handler=Buy&itemId={ids[1]}", [], "/shop");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("購入しました", await r.Content.ReadAsStringAsync());
        Assert.Equal(30, h.Get<ShopService>().Balance(ids[0]));
        var r2 = await ServerHarness.PostFormAsync(c, $"/shop?handler=Buy&itemId={ids[2]}", [], "/shop");
        Assert.Equal(HttpStatusCode.Conflict, r2.StatusCode);
        Assert.Contains("ゴールドが足りません", await r2.Content.ReadAsStringAsync());
        var r3 = await ServerHarness.PostFormAsync(c, $"/shop?handler=Buy&itemId={ids[1]}", [], "/shop");
        Assert.Contains("もう持っています", await r3.Content.ReadAsStringAsync());
        var e = await ServerHarness.PostFormAsync(c, "/equip?handler=Set", new() { ["slot"] = "2", ["itemId"] = ids[1] }, "/equip");
        Assert.Contains("装備を変更しました", await e.Content.ReadAsStringAsync());
        Assert.Equal(ids[1], h.Get<ShopService>().Equipment(ids[0])[2]);
        var e2 = await ServerHarness.PostFormAsync(c, "/equip?handler=Set", new() { ["slot"] = "1", ["itemId"] = ids[1] }, "/equip");
        Assert.Contains("ほかのスロットで装備中です", await e2.Content.ReadAsStringAsync());
        var e3 = await ServerHarness.PostFormAsync(c, "/equip?handler=Set", new() { ["slot"] = "1", ["itemId"] = ids[2] }, "/equip");
        Assert.Contains("持っていないアイテムです", await e3.Content.ReadAsStringAsync());
        var e4 = await ServerHarness.PostFormAsync(c, "/equip?handler=Set", new() { ["slot"] = "4", ["itemId"] = ids[1] }, "/equip");
        Assert.Contains("スロットが正しくありません", await e4.Content.ReadAsStringAsync());
        Assert.Contains("70", await c.GetStringAsync("/records"));
    }

    [Fact]
    public async Task Concurrent_purchases_never_make_the_balance_negative()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(6);
        foreach (var id in ids.Skip(1)) TestWorld.ApproveContent(h.Db, id, priceLevel: 2);   // 70 G each, balance 100
        var shop = h.Get<ShopService>();
        var tasks = ids.Skip(1).Select(item => Task.Run(() => { try { shop.Buy(ids[0], item); return true; } catch (ShopException) { return false; } })).ToArray();
        var ok = (await Task.WhenAll(tasks)).Count(x => x);
        Assert.Equal(1, ok);
        Assert.Equal(30, shop.Balance(ids[0]));
    }

    [Fact]
    public async Task Teacher_creates_a_student_and_prints_the_code_slip_once()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var t = await h.LoginTeacherAsync();
        var r = await ServerHarness.PostFormAsync(t, "/admin/students?handler=Save", new()
        {
            ["id"] = "mina", ["nickname"] = "ミナ", ["reading"] = "みな", ["markerId"] = "7", ["namePublic"] = "true", ["avatarConsent"] = "true",
        }, "/admin/students");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var slip = await t.GetStringAsync(r.Headers.Location!.OriginalString);
        var code = Regex.Match(slip, @"class=""code"">([2-9A-Z]{4}-[2-9A-Z]{4})<").Groups[1].Value;
        Assert.NotEmpty(code);
        Assert.Equal(100, h.Get<ShopService>().Balance("mina"));            // start gold
        var s = h.Anonymous();
        Assert.Equal(HttpStatusCode.Redirect, (await ServerHarness.PostFormAsync(s, "/login", new() { ["code"] = code.ToLowerInvariant() })).StatusCode);
        Assert.Contains("ミナ", await s.GetStringAsync("/"));
        // the slip link expires after 15 minutes
        h.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.DoesNotContain(code, await t.GetStringAsync(r.Headers.Location!.OriginalString));
        // duplicate marker is rejected with a Japanese message
        var dup = await ServerHarness.PostFormAsync(t, "/admin/students?handler=Save", new() { ["id"] = "ken", ["nickname"] = "ケン", ["markerId"] = "7" }, "/admin/students");
        Assert.Contains("マーカーID 7 は mina が使っています", await dup.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Name_public_off_shows_the_unit_name_instead_of_the_nickname()
    {
        var (h, cab, ids) = await DayLoopHelpers.PlayedDayAsync();
        await using var _c = cab; using var _h = h;
        var st = h.Get<StudentService>().Get(ids[1])!;
        h.Get<StudentService>().Update(new StudentInput(st.Id, st.Nickname, null, (int)st.MarkerId, false, false, null, null, null), "test");
        var roster = h.Get<Cabinet.CabinetFeed>().Roster()["units"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == ids[1])!;
        Assert.Equal(ids[1] + "の騎士", roster["display_name"]!.GetValue<string>());
        var shop = await (await h.LoginAsync(ids[0])).GetStringAsync("/shop");
        Assert.DoesNotContain("作：" + st.Nickname, shop);
    }

    [Fact]
    public async Task Ingest_from_the_class_repo_creates_submitted_revisions()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var repo = Path.Combine(h.Root, "classrepo");
        Git(h.Root, "init", "-q", "-b", "main", repo);
        var d = Path.Combine(repo, "content", "students", "mina");
        Directory.CreateDirectory(Path.Combine(d, "unit")); Directory.CreateDirectory(Path.Combine(d, "item"));
        File.WriteAllText(Path.Combine(d, "unit", "unit.yaml"), "schema: 1\nname: 氷の魔導士ミナ\nstats: { hp: 4, atk: 7, range: 5, speed: 4 }\nskill:\n  name: 氷の輪\n  trigger: { kind: enemies_at_least, count: 3, range: 2 }\n  params:\n    radius: { type: cells, value: 2 }\n");
        File.WriteAllText(Path.Combine(d, "unit", "skill.lua"), "function cast(me)\nend\n");
        File.WriteAllText(Path.Combine(d, "unit", "card.md"), "# {{unit.name}}\n半径{{P.radius}}マス {{cooldown}}\n");
        File.WriteAllText(Path.Combine(d, "item", "item.yaml"), "schema: 1\nname: 疾風の靴\nstats: { speed: 3, hp: 2 }\n");
        File.WriteAllText(Path.Combine(d, "item", "card.md"), "# {{item.name}} 作：{{author}}\n");
        Git(repo, "add", "-A"); Git(repo, "-c", "user.email=t@t", "-c", "user.name=t", "commit", "-q", "-m", "c1");
        var r = await h.Get<IngestService>().RunAsync("test");
        Assert.Equal(1, r.Added);
        Assert.Equal(1, r.Invalid);                       // item: positive sum 5 > 4
        var again = await h.Get<IngestService>().RunAsync("test");
        Assert.Equal(0, again.Added + again.Invalid);     // unchanged trees are not re-ingested
        var pending = h.Get<Catalog>().Pending("mina", "unit")!;
        Assert.Equal("氷の魔導士ミナ", pending.Name);
        Assert.Contains("半径2マス 未投票", h.Get<Catalog>().RenderCardText(pending, "ミナ"));
        Assert.True(h.Get<Catalog>().FieldedUnit("mina").IsDefault);   // not approved yet → default unit (spec 2.3)
    }

    static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }
}
