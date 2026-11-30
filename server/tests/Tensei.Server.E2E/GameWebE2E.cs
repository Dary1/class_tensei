using Microsoft.Playwright;
using Tensei.Server.Infra;
using Tensei.Server.Services;
using Xunit;

namespace Tensei.Server.E2E;

/// <summary>Browser end-to-end on a phone viewport: login, shop purchase/equip, lock from scan to result, every page screenshotted.</summary>
[Collection("e2e")]
[Trait("Category", "E2E")]
public sealed class GameWebE2E(E2EServer s)
{
    [Fact]
    public async Task A_login_with_code_and_home()
    {
        var p = await s.PhoneAsync();
        await p.GotoAsync("/");
        Assert.EndsWith("/login", p.Url);
        await E2EServer.ShotAsync(p, "01-login");
        await p.FillAsync("#code", "AAAA-AAAA");
        await p.ClickAsync("button[type=submit]");
        Assert.Contains("コードが正しくありません", await p.InnerTextAsync("main"));
        await p.FillAsync("#code", s.Codes["aoi"].ToLowerInvariant().Replace("-", ""));   // lower case, no hyphen works
        await p.ClickAsync("button[type=submit]");
        await E2EServer.UntilUrlAsync(p, u => u == s.BaseUrl + "/");
        Assert.Contains("わたしのユニット", await p.InnerTextAsync("main"));
        await E2EServer.ShotAsync(p, "02-home-before-game");
        await p.Context.CloseAsync();
    }

    [Fact]
    public async Task B_shop_purchase_and_equip_on_a_phone()
    {
        var p = await s.LoginAsync("ami");
        await p.ClickAsync("nav.tabs >> text=ショップ");
        for (var i = 0; i < 100 && !p.Url.EndsWith("/shop"); i++) await Task.Delay(100);
        await p.Locator("h1", new() { HasText = "ショップ" }).WaitForAsync();
        await E2EServer.ShotAsync(p, "03-shop");
        var card = p.Locator("section.card", new() { HasText = "aoiの靴" });
        await card.Locator("button", new() { HasText = "買う" }).ClickAsync();
        Assert.Contains("購入しました", await p.InnerTextAsync(".flash"));
        Assert.Equal(1, await p.Locator("section.card", new() { HasText = "aoiの靴" }).Locator(".pill.win").CountAsync());
        await E2EServer.ShotAsync(p, "04-shop-bought");
        await p.ClickAsync("nav.tabs >> text=装備");
        await p.SelectOptionAsync("#slot1", "aoi");
        await p.Locator("form", new() { Has = p.Locator("#slot1") }).Locator("button").ClickAsync();
        Assert.Contains("装備を変更しました", await p.InnerTextAsync(".flash"));
        await E2EServer.ShotAsync(p, "05-equip");
        await p.ClickAsync("nav.tabs >> text=ホーム");
        Assert.Contains("aoiの靴", await p.InnerTextAsync("main"));
        await p.Context.CloseAsync();
    }

    [Fact]
    public async Task C_equipment_is_locked_from_scan_until_the_result_and_every_page_renders()
    {
        await s.AdminAsync("game/start");
        var p = await s.LoginAsync("emi");
        await p.GotoAsync("/shop");
        Assert.True(await p.Locator("section.card", new() { HasText = "amiの靴" }).Locator("button", new() { HasText = "買う" }).IsEnabledAsync());
        s.Cabinet.Options.NeverFinishWave = true;
        await s.SetClockAsync(new DateTimeOffset(2027, 4, 12, 12, 0, 0, Jst.Offset));
        await s.AdminAsync("step");
        var day = (await s.StateAsync())["today"]!;
        Assert.Equal("scanning", day["status"]!.GetValue<string>());
        await p.ReloadAsync();
        Assert.Contains(ShopService.LockedMessage, await p.InnerTextAsync("main"));
        Assert.False(await p.Locator("section.card", new() { HasText = "amiの靴" }).Locator("button", new() { HasText = "買う" }).IsEnabledAsync());
        await E2EServer.ShotAsync(p, "06-shop-locked");
        await p.GotoAsync("/equip");
        Assert.True(await p.Locator("#slot1").IsDisabledAsync());
        await p.GotoAsync("/");
        Assert.Contains("ウェーブ中", await p.InnerTextAsync("main"));
        await E2EServer.ShotAsync(p, "07-home-wave");
        // the wave plays (cabinet never reports) → published after end_tick/20 + 60 s of fake time
        for (var i = 0; i < 40; i++)
        {
            await s.AdminAsync("step");
            if ((await s.StateAsync())["today"]!["status"]!.GetValue<string>() == "published") break;
            await s.Sim.PostAsync("/api/admin/clock", System.Net.Http.Json.JsonContent.Create(new { advance_s = 30 }));
        }
        Assert.Equal("published", (await s.StateAsync())["today"]!["status"]!.GetValue<string>());
        s.Cabinet.Options.NeverFinishWave = false;
        await p.GotoAsync("/shop");
        Assert.DoesNotContain(ShopService.LockedMessage, await p.InnerTextAsync("main"));
        Assert.True(await p.Locator("section.card", new() { HasText = "amiの靴" }).Locator("button", new() { HasText = "買う" }).IsEnabledAsync());
        // every student page after a published wave
        var pages = new (string Url, string Name)[] { ("/", "08-home"), ("/unit", "09-unit"), ("/records", "10-records"), ("/logs", "11-logs"),
            ("/waves", "12-waves"), ("/waves/1", "13-wave-detail"), ("/items/aoi", "14-item"), ("/preview", "15-preview"), ("/equip", "16-equip") };
        foreach (var (url, name) in pages)
        {
            var r = await p.GotoAsync(url);
            Assert.True(r!.Ok, url);
            Assert.False(await HasHorizontalScroll(p), url + " scrolls horizontally on a phone");
            await E2EServer.ShotAsync(p, name);
        }
        await p.Context.CloseAsync();
    }

    [Fact]
    public async Task D_teacher_pages_on_a_phone()
    {
        var t = await s.TeacherAsync();
        var pages = new[] { ("/admin", "20-admin"), ("/admin/game", "21-admin-game"), ("/admin/students", "22-admin-students"), ("/admin/content", "23-admin-content"),
            ("/admin/schedule", "24-admin-schedule"), ("/admin/announcements", "25-admin-announcements"), ("/admin/vision", "26-admin-vision"), ("/admin/audit", "27-admin-audit") };
        foreach (var (url, name) in pages)
        {
            var r = await t.GotoAsync(url);
            Assert.True(r!.Ok, url);
            await E2EServer.ShotAsync(t, name);
        }
        // issue a code and print the slip page
        await t.GotoAsync("/admin/students?editId=aoi");
        await t.Locator("tr", new() { Has = t.Locator("td", new() { HasTextString = "aoi" }) }).First.Locator("form", new() { HasText = "コード再発行" }).Locator("button").ClickAsync();
        await E2EServer.UntilUrlAsync(t, u => u.Contains("/admin/students/codes"));
        var newCode = (await t.InnerTextAsync(".slip .code")).Trim();
        Assert.Matches(@"^[2-9A-Z]{4}-[2-9A-Z]{4}$", newCode);
        s.Codes["aoi"] = newCode;
        await E2EServer.ShotAsync(t, "28-admin-code-slip");
        await t.Context.CloseAsync();
    }

    static async Task<bool> HasHorizontalScroll(IPage p) =>
        await p.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > window.innerWidth + 1");
}
