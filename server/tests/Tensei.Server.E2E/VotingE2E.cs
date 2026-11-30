using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Playwright;
using Tensei.Server.Data;
using Xunit;

namespace Tensei.Server.E2E;

/// <summary>
/// A whole voting lesson on 25 phones: reference-card calibration (normalisation), the author who cannot vote, median,
/// teacher-forced revote, provisional apply, the 「調整パッチ回」 and a re-presentation with an approved rework.
/// </summary>
[Collection("e2e")]
[Trait("Category", "E2E")]
public sealed class VotingE2E(E2EServer s)
{
    static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException(p.StandardError.ReadToEnd());
    }

    void ReferenceCards()
    {
        var repo = Path.Combine(s.Root, "classrepo");
        if (!Directory.Exists(repo)) Git(s.Root, "init", "-q", "-b", "main", repo);
        var levels = new Dictionary<string, int> { ["low"] = 2, ["mid"] = 5, ["high"] = 8 };
        foreach (var (anchor, lv) in levels)
        {
            var u = Path.Combine(repo, "content", "reference_cards", "skill_" + anchor);
            Directory.CreateDirectory(u);
            File.WriteAllText(Path.Combine(u, "unit.yaml"), $"schema: 1\nname: 基準{anchor}\nstats: {{ hp: 5, atk: 5, range: 5, speed: 5 }}\nskill:\n  name: 基準スキル{anchor}\n  params: {{}}\n");
            File.WriteAllText(Path.Combine(u, "card.md"), "# {{unit.name}}\n## スキル「{{skill.name}}」\n" + (anchor == "low" ? "目の前の敵1体に少しダメージ。" : anchor == "mid" ? "まわりの敵にダメージ。" : "全部の敵に大ダメージと長いスタン。") + "\n");
            File.WriteAllText(Path.Combine(u, "anchor.yaml"), $"level: {lv}\n");
            var i = Path.Combine(repo, "content", "reference_cards", "item_" + anchor);
            Directory.CreateDirectory(i);
            File.WriteAllText(Path.Combine(i, "item.yaml"), $"schema: 1\nname: 基準の品{anchor}\nstats: {{ atk: 1 }}\n");
            File.WriteAllText(Path.Combine(i, "card.md"), "# {{item.name}}\n作：{{author}}\n");
            File.WriteAllText(Path.Combine(i, "anchor.yaml"), $"level: {lv}\n");
        }
        Git(repo, "add", "-A"); Git(repo, "-c", "user.email=t@t", "-c", "user.name=t", "commit", "-q", "--allow-empty", "-m", "reference cards");
    }

    long Pending(string sid, string name)
    {
        var spec = """{"yaml":{"schema":1,"name":"@N","stats":{"hp":6,"atk":6,"range":4,"speed":4},"skill":{"name":"新しい技","params":{"power":{"type":"power","value":180}}}},"lua":"function cast(me) end","card":"# {{unit.name}}\n## スキル「{{skill.name}}」 {{cooldown}}\n攻撃力の{{P.power}}%のダメージ。"}""".Replace("@N", name);
        return s.App.Services.GetRequiredService<Db>().Q(c => c.ExecuteScalar<long>("""
            INSERT INTO revisions(student_id,kind,commit_sha,tree_id,status,ingested_at,spec_json) VALUES(@sid,'unit','e2e0000000000000000000000000000000000000',@t,'submitted','2027-04-12T09:00:00+09:00',@spec);
            SELECT last_insert_rowid();
            """, new { sid, t = Guid.NewGuid().ToString("N"), spec }));
    }

    async Task<IPage> OpenVoteAsync(string id)
    {
        var p = await s.LoginAsync(id);
        await p.GotoAsync("/vote");
        return p;
    }

    static async Task TapLevelAsync(IPage p, int level)
    {
        await p.Locator($"#v-levels button[data-level='{level}']").ClickAsync();
        await p.Locator($"#v-levels button.sel[data-level='{level}']").WaitForAsync();
    }

    async Task TeacherActAsync(IPage t, string itemText, string action)
    {
        var card = t.Locator("section.card", new() { HasText = itemText }).First;
        await t.RunAndWaitForResponseAsync(() => card.Locator($"button[value='{action}']").ClickAsync(), r => r.Request.Method == "POST");
        await t.Locator("main h1").WaitForAsync();
    }

    [Fact]
    public async Task Whole_voting_lesson_on_25_phones()
    {
        ReferenceCards();
        (await s.Sim.PostAsync("/api/admin/ingest", null)).EnsureSuccessStatusCode();
        var subject = "mei";
        Pending(subject, "メイの新しい騎士");
        var t = await s.TeacherAsync(820);
        t.Dialog += (_, d) => d.AcceptAsync();
        await t.GotoAsync("/admin/sessions");
        await t.SelectOptionAsync("select[name=kind]", "presentation");
        await t.ClickAsync("form >> text=作成");
        await E2EServer.UntilUrlAsync(t, u => u.Contains("/admin/sessions/") && char.IsDigit(u[^1]));
        var sessionUrl = t.Url;
        await TeacherActAsync(t, "メイ", "open");
        await E2EServer.ShotAsync(t, "40-admin-session-open");

        // 25 phones join; 13 "harsh" voters calibrate the reference cards as 4 / 7 / 9, the rest skip
        var ids = s.Codes.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList();
        var phones = new Dictionary<string, IPage>();
        foreach (var id in ids) phones[id] = await OpenVoteAsync(id);
        var voters = ids.Where(x => x != subject).ToList();
        var harsh = voters.Take(13).ToHashSet();
        foreach (var id in voters)
        {
            var p = phones[id];
            await p.Locator("#v-cal").WaitForAsync();
            if (harsh.Contains(id))
            {
                var cards = p.Locator("#v-cal-cards > .card");
                Assert.Equal(3, await cards.CountAsync());
                int[] lv = [4, 7, 9];
                for (var k = 0; k < 3; k++)
                {
                    await cards.Nth(k).Locator($"button[data-level='{lv[k]}']").ClickAsync();
                    await p.WaitForTimeoutAsync(150);
                }
                if (id == voters[0]) await E2EServer.ShotAsync(p, "41-vote-calibration");
            }
            else await p.ClickAsync("#v-cal-skip");
        }
        // the author sees the card but cannot vote
        var author = phones[subject];
        await author.Locator("#v-author").WaitForAsync(new() { State = WaitForSelectorState.Visible });
        Assert.True(await author.Locator("#v-form").IsHiddenAsync());
        await E2EServer.ShotAsync(author, "42-vote-author");
        // harsh voters tap 7, the others 5; everyone approves
        foreach (var id in voters)
        {
            var p = phones[id];
            await p.Locator("#v-item").WaitForAsync(new() { State = WaitForSelectorState.Visible });
            await TapLevelAsync(p, harsh.Contains(id) ? 7 : 5);
            await p.Locator("#v-approve-box button.yes").ClickAsync();
            await p.Locator("#v-approve-box button.yes.sel").WaitForAsync();
        }
        await E2EServer.ShotAsync(phones[voters[0]], "43-vote-voted");
        await t.ReloadAsync();
        Assert.Contains("票 24 / 24 人", await t.InnerTextAsync("main"));
        await TeacherActAsync(t, "メイ", "close");
        Assert.Contains("Lv.5", await t.InnerTextAsync("main"));     // raw median 7, normalised median 5
        await E2EServer.ShotAsync(t, "44-admin-session-closed");
        await phones[voters[1]].Locator("#v-items li", new() { HasText = "Lv.5" }).WaitForAsync();
        // teacher-forced revote: everyone taps 3 → harsh 3 ≈ 1.67, normal 3 → median 1.67 → Lv.2
        await TeacherActAsync(t, "メイ", "revote");
        foreach (var id in voters)
        {
            var p = phones[id];
            await p.Locator("#v-count", new() { HasText = "再投票 2回目" }).WaitForAsync();
            await TapLevelAsync(p, 3);
            await p.Locator("#v-approve-box button.yes").ClickAsync();
            await p.Locator("#v-approve-box button.yes.sel").WaitForAsync();
        }
        await TeacherActAsync(t, "メイ", "close");
        Assert.Contains("Lv.2", await t.InnerTextAsync("main"));
        await t.RunAndWaitForResponseAsync(() => t.ClickAsync("button[value=apply]"), r => r.Request.Method == "POST");
        await t.Locator(".flash").WaitForAsync();
        Assert.Contains("適用しました", await t.InnerTextAsync(".flash"));
        await author.GotoAsync("/unit");
        Assert.Contains("メイの新しい騎士", await author.InnerTextAsync("main"));
        Assert.Contains("Lv.2（仮）", await author.InnerTextAsync("main"));
        await E2EServer.ShotAsync(author, "45-unit-provisional");

        // 調整パッチ回: the class re-votes after real play; values become final
        await t.GotoAsync("/admin/sessions");
        await t.SelectOptionAsync("select[name=kind]", "patch");
        await t.ClickAsync("form >> text=作成");
        await E2EServer.UntilUrlAsync(t, u => u.Contains("/admin/sessions/") && char.IsDigit(u[^1]));
        var patchId = long.Parse(t.Url.Split('/')[^1]);
        var items = (await s.Sim.GetFromJsonAsync<JsonObject>($"/api/admin/sessions/{patchId}"))!["items"]!.AsArray();
        var meiItem = items.First(i => i!["item"]!["subjectId"]!.GetValue<string>() == subject && i["item"]!["measure"]!.GetValue<string>() == "cooldown")!["item"]!["id"]!.GetValue<long>();
        (await s.Sim.PostAsync($"/api/admin/sessions/{patchId}/items/{meiItem}/open", null)).EnsureSuccessStatusCode();
        foreach (var id in voters.Take(10))
        {
            await phones[id].Locator("#v-title", new() { HasText = "調整パッチ回" }).WaitForAsync();
            await phones[id].Locator("#v-item").WaitForAsync(new() { State = WaitForSelectorState.Visible });
            await TapLevelAsync(phones[id], 8);   // calibration is per session: none here → identity
        }
        await E2EServer.ShotAsync(phones[voters[20]], "46-vote-patch");
        (await s.Sim.PostAsync($"/api/admin/sessions/{patchId}/items/{meiItem}/close", null)).EnsureSuccessStatusCode();
        foreach (var it in items.Select(i => i!["item"]!["id"]!.GetValue<long>()).Where(x => x != meiItem))
        {
            (await s.Sim.PostAsync($"/api/admin/sessions/{patchId}/items/{it}/open", null)).EnsureSuccessStatusCode();
            (await s.Sim.PostAsync($"/api/admin/sessions/{patchId}/items/{it}/close", null)).EnsureSuccessStatusCode();
        }
        (await s.Sim.PostAsync($"/api/admin/sessions/{patchId}/apply", null)).EnsureSuccessStatusCode();
        await author.ReloadAsync();
        Assert.Contains("Lv.8", await author.InnerTextAsync("main"));
        Assert.DoesNotContain("Lv.8（仮）", await author.InnerTextAsync("main"));

        // 再発表: 3 losses opened a request; one rework is approved by the class
        var db = s.App.Services.GetRequiredService<Db>();
        db.Q(c => c.Execute("INSERT INTO represent_requests(stage_id,opened_at) VALUES('1-2','2027-04-14T12:05:00+09:00'); UPDATE game SET consecutive_losses=3;"));
        var rework = Pending("ren", "レンの生まれ変わり");
        await t.GotoAsync("/admin/sessions");
        await t.SelectOptionAsync("select[name=kind]", "represent");
        await t.ClickAsync("form >> text=作成");
        await E2EServer.UntilUrlAsync(t, u => u.Contains("/admin/sessions/") && char.IsDigit(u[^1]));
        var repId = long.Parse(t.Url.Split('/')[^1]);
        var ritems = (await s.Sim.GetFromJsonAsync<JsonObject>($"/api/admin/sessions/{repId}"))!["items"]!.AsArray();
        var renItem = ritems.First(i => i!["item"]!["revisionId"]?.GetValue<long>() == rework)!["item"]!["id"]!.GetValue<long>();
        (await s.Sim.PostAsync($"/api/admin/sessions/{repId}/items/{renItem}/open", null)).EnsureSuccessStatusCode();
        foreach (var id in voters.Where(x => x != "ren").Take(12))
        {
            var p = phones[id];
            await p.Locator("#v-subject", new() { HasText = "レン" }).WaitForAsync();
            await TapLevelAsync(p, 6);
            await p.Locator("#v-approve-box button.yes").ClickAsync();
            await p.Locator("#v-approve-box button.yes.sel").WaitForAsync();
        }
        await E2EServer.ShotAsync(phones[voters[2]], "47-vote-represent");
        (await s.Sim.PostAsync($"/api/admin/sessions/{repId}/items/{renItem}/close", null)).EnsureSuccessStatusCode();
        foreach (var it in ritems.Select(i => i!["item"]!["id"]!.GetValue<long>()).Where(x => x != renItem))
        {
            (await s.Sim.PostAsync($"/api/admin/sessions/{repId}/items/{it}/open", null)).EnsureSuccessStatusCode();
            (await s.Sim.PostAsync($"/api/admin/sessions/{repId}/items/{it}/close", null)).EnsureSuccessStatusCode();
        }
        (await s.Sim.PostAsync($"/api/admin/sessions/{repId}/apply", null)).EnsureSuccessStatusCode();
        await phones["ren"].GotoAsync("/unit");
        Assert.Contains("レンの生まれ変わり", await phones["ren"].InnerTextAsync("main"));
        Assert.Equal(0, (await s.StateAsync())["game"]!["consecutiveLosses"]!.GetValue<int>());
        await t.GotoAsync("/admin/ending");
        await E2EServer.ShotAsync(t, "48-admin-ending");
        foreach (var p in phones.Values) await p.Context.CloseAsync();
        await t.Context.CloseAsync();
    }

    [Fact]
    public async Task Test_page_renders_on_a_phone()
    {
        var p = await s.LoginAsync("kai");
        await p.GotoAsync("/test");
        Assert.Contains("テスト", await p.InnerTextAsync("main"));
        await E2EServer.ShotAsync(p, "17-test");
        await p.Context.CloseAsync();
    }
}
