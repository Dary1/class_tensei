using System.Net;
using Microsoft.Playwright;
using Xunit;

namespace Tensei.Server.E2E;

/// <summary>REQ-0018 browser E2E of the teacher's prism print page (desktop width): live sheet count, bad input,
/// ticking units, background job with progress, PDF preview/download; refused without the teacher login.</summary>
[Collection("e2e")]
[Trait("Category", "E2E")]
public sealed class PrismE2E(E2EServer s)
{
    [Fact]
    public async Task P_teacher_prints_pieces_by_id()
    {
        var t = await s.TeacherAsync(1280);
        await t.GotoAsync("/admin/prism");
        Assert.Contains("駒（キャラ角柱）の印刷", await t.InnerTextAsync("main"));
        // bad input: Japanese errors, live and on submit; nothing is generated
        await t.FillAsync("#ids", "0, 3-1, ゾロ");
        await t.Locator("#plan-live.err").WaitForAsync(new() { Timeout = 20000 });
        Assert.Contains("小さい番号から", await t.InnerTextAsync("#plan-live"));
        await t.ClickAsync("button:has-text('PDFを作る')");
        await E2EServer.UntilUrlAsync(t, u => u.Contains("/admin/prism"));
        Assert.Contains("読めません", await t.InnerTextAsync(".flash.err"));
        await E2EServer.ShotAsync(t, "60-prism-bad-input");
        // ids typed + one unit ticked in the list -> the sheet count before generating
        await t.FillAsync("#ids", "0,2-3");
        await t.CheckAsync("#pick-ami");
        await t.Locator("#plan-live.ok").WaitForAsync(new() { Timeout = 20000 });
        var live = await t.InnerTextAsync("#plan-live");
        Assert.Contains("4個", live);
        Assert.Contains("A4 2枚", live);
        await E2EServer.ShotAsync(t, "61-prism-selection");
        await t.ClickAsync("button:has-text('PDFを作る')");
        await E2EServer.UntilUrlAsync(t, u => u.Contains("/admin/prism/jobs/"));
        var jobUrl = t.Url;
        for (var i = 0; i < 240 && await t.Locator("#pdf-download").CountAsync() == 0; i++)
        {
            Assert.DoesNotContain("作れませんでした", await t.InnerTextAsync("main"));
            await Task.Delay(500);
            if (i % 4 == 3) await t.ReloadAsync();
        }
        await E2EServer.ShotAsync(t, "62-prism-done");
        var href = await t.GetAttributeAsync("#pdf-download", "href");
        var pdf = await t.APIRequest.GetAsync(s.BaseUrl + href);
        Assert.Equal(200, pdf.Status);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString((await pdf.BodyAsync())[..4]));
        Assert.Contains("attachment", pdf.Headers["content-disposition"]);
        var preview = await t.APIRequest.GetAsync(s.BaseUrl + await t.GetAttributeAsync("#pdf-preview", "href"));
        Assert.Equal("application/pdf", preview.Headers["content-type"]);
        // the same URLs without the teacher login are refused
        using var anon = new HttpClient { BaseAddress = new Uri(s.BaseUrl) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(href)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/admin/prism/plan?ids=0")).StatusCode);
        var a = await (await s.Browser.NewContextAsync(new() { BaseURL = s.BaseUrl })).NewPageAsync();
        await a.GotoAsync(jobUrl);
        Assert.DoesNotContain("/admin/prism/jobs/", a.Url);   // sent to the login page
        await a.Context.CloseAsync();
        await t.Context.CloseAsync();
    }

    [Fact]
    public async Task Q_private_avatar_piece_is_listed_thumbnailed_and_printed()
    {
        // REQ-0019: an extra piece outside the roster with a private VRM (synthetic, placeholder renderer)
        s.App.Services.GetRequiredService<Tensei.Server.Prism.PrismUnitStore>().Add("vrm_test", 25, "テスト（VRM）", null, "e2e");
        Assert.True(s.App.Services.GetRequiredService<Tensei.Server.Avatars.AvatarStore>().ImportExtra("vrm_test", Tensei.Server.Tests.SyntheticVrm.Vrm10(), "x.vrm").Stored);
        var t = await s.TeacherAsync(1280);
        await t.GotoAsync("/admin/prism");
        var row = t.Locator("tr[data-kind=extra]", new() { HasTextString = "vrm_test" });
        Assert.Contains("追加の駒・VRM（非公開）", await row.InnerTextAsync());
        var loaded = false;
        for (var i = 0; i < 120 && !loaded; i++)
        {
            await Task.Delay(500);
            if (i % 4 == 3) await t.ReloadAsync();
            loaded = await row.Locator("img.thumb").EvaluateAsync<bool>("img => img.complete && img.naturalWidth > 0");
        }
        Assert.True(loaded, "thumbnail of the private piece appears");
        await t.FillAsync("#ids", "25,0,1");
        await t.Locator("#plan-live.ok").WaitForAsync(new() { Timeout = 20000 });
        Assert.Contains("3個", await t.InnerTextAsync("#plan-live"));
        await E2EServer.ShotAsync(t, "63-prism-private-piece");
        await t.ClickAsync("button:has-text('PDFを作る')");
        await E2EServer.UntilUrlAsync(t, u => u.Contains("/admin/prism/jobs/"));
        for (var i = 0; i < 240 && await t.Locator("#pdf-download").CountAsync() == 0; i++)
        {
            await Task.Delay(500);
            if (i % 4 == 3) await t.ReloadAsync();
        }
        var href = (await t.GetAttributeAsync("#pdf-download", "href"))!;
        var pdf = await t.APIRequest.GetAsync(s.BaseUrl + href);
        Assert.Equal(200, pdf.Status);
        Assert.Contains("no-store", pdf.Headers["cache-control"]);
        Assert.Contains("private", pdf.Headers["cache-control"]);
        var face = await t.APIRequest.GetAsync(s.BaseUrl + "/admin/prism/face/vrm_test.png");
        Assert.Equal(200, face.Status);
        Assert.Contains("no-store", face.Headers["cache-control"]);
        // without the teacher login every derived URL is refused
        using var anon = new HttpClient { BaseAddress = new Uri(s.BaseUrl) };
        foreach (var u in new[] { href, href.Replace("?download=1", ""), "/admin/prism/face/vrm_test.png" })
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await anon.GetAsync(u)).StatusCode);
        await t.Context.CloseAsync();
    }
}
