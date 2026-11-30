using System.Net;
using System.Text.Json.Nodes;
using Tensei.Server.Prism;
using Xunit;

namespace Tensei.Server.Tests;

/// <summary>REQ-0018: the teacher's prism print page — auth, id input, sheet count, background job, PDF, reuse, one
/// job at a time. The real CLI of this checkout runs with the placeholder renderer (no GPU).</summary>
[Trait("Category", "Integration")]
public class PrismTests
{
    static async Task<JsonObject> WaitDone(HttpClient t, string id, int seconds = 240)
    {
        for (var i = 0; i < seconds * 4; i++)
        {
            var j = JsonNode.Parse(await t.GetStringAsync($"/admin/prism/jobs/{id}/status"))!.AsObject();
            if ((string?)j["status"] is "done" or "failed") return j;
            await Task.Delay(250);
        }
        throw new TimeoutException("prism job did not finish");
    }

    static string JobId(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var loc = r.Headers.Location!.ToString();
        Assert.StartsWith("/admin/prism/jobs/", loc);
        return loc["/admin/prism/jobs/".Length..];
    }

    [Fact]
    public async Task Everything_requires_the_teacher_login()
    {
        using var h = new ServerHarness();
        h.SeedStudents(3);
        var anon = h.Anonymous();
        Assert.Equal(HttpStatusCode.Redirect, (await anon.GetAsync("/admin/prism")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/admin/prism/plan?ids=0")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/admin/prism/jobs/0123456789ab/pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/admin/prism/jobs/0123456789ab/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/admin/prism/face/aoi.png")).StatusCode);
        var s = await h.LoginAsync("aoi");   // a student is not a teacher either
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.GetAsync("/admin/prism/plan?ids=0")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await s.GetAsync("/admin/prism")).StatusCode);
    }

    [Fact]
    public async Task Ids_are_parsed_and_the_sheet_count_is_shown_before_generating()
    {
        using var h = new ServerHarness();
        h.SeedStudents(6);
        var t = await h.LoginTeacherAsync();
        var ok = JsonNode.Parse(await t.GetStringAsync("/admin/prism/plan?ids=" + Uri.EscapeDataString("0,2-3,aoi")))!;
        Assert.True((bool)ok["ok"]!);
        Assert.Equal(3, ok["selected"]!.AsArray().Count);           // aoi = marker 0
        Assert.Equal(3, (int)ok["plan"]!["per_sheet"]!);
        Assert.Equal(1, (int)ok["plan"]!["sheets"]!);
        var all = JsonNode.Parse(await t.GetStringAsync("/admin/prism/plan?ids=all&guide=off"))!;
        Assert.Equal(2, (int)all["plan"]!["sheets"]!);
        Assert.Equal(2, (int)all["plan"]!["pages"]!);
        var bad = JsonNode.Parse(await t.GetStringAsync("/admin/prism/plan?ids=" + Uri.EscapeDataString("0,30-31,xx!,nobody")))!;
        Assert.False((bool)bad["ok"]!);
        var msgs = string.Join("\n", bad["errors"]!.AsArray().Select(e => e!.ToString()));
        Assert.Contains("30〜31", msgs);
        Assert.Contains("「xx!」は読めません", msgs);
        Assert.Contains("nobody", msgs);
        // the page shows the count (form post) and the error without starting a job
        var page = await ServerHarness.PostFormAsync(t, "/admin/prism?handler=Plan", new() { ["ids"] = "0-2", ["margin"] = "5", ["gap"] = "3", ["paper"] = "auto", ["guide"] = "on", ["share"] = "on" }, "/admin/prism");
        Assert.Contains("A4 1枚", await page.Content.ReadAsStringAsync());
        var err = await ServerHarness.PostFormAsync(t, "/admin/prism?handler=Start", new() { ["ids"] = "99", ["margin"] = "5", ["gap"] = "3", ["paper"] = "auto" }, "/admin/prism");
        Assert.Equal(HttpStatusCode.OK, err.StatusCode);
        Assert.Contains("マーカー番号 99 の生徒はいません", await err.Content.ReadAsStringAsync());
        Assert.Empty(h.Get<PrismService>().Recent());
    }

    [Fact]
    public async Task A_job_runs_in_the_background_and_returns_a_pdf_and_identical_requests_reuse_it()
    {
        using var h = new ServerHarness();
        h.SeedStudents(5);
        var t = await h.LoginTeacherAsync();
        var form = new Dictionary<string, string> { ["ids"] = "0,2", ["pick"] = "ami", ["margin"] = "5", ["gap"] = "3", ["paper"] = "auto", ["guide"] = "on", ["share"] = "on" };
        var r = await ServerHarness.PostFormAsync(t, "/admin/prism?handler=Start", form, "/admin/prism");
        var id = JobId(r);
        var page = await t.GetStringAsync("/admin/prism/jobs/" + id);   // the request returned at once; the job page polls
        Assert.Contains("駒（キャラ角柱）の印刷", page);
        var st = await WaitDone(t, id);
        Assert.Equal("done", (string?)st["status"]);
        Assert.Equal(3, st["pieces"]!.AsArray().Count);
        var pdf = await t.GetAsync($"/admin/prism/jobs/{id}/pdf");
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
        var bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Null(pdf.Content.Headers.ContentDisposition);                       // inline preview
        var dl = await t.GetAsync($"/admin/prism/jobs/{id}/pdf?download=1");
        Assert.Equal("attachment", dl.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Contains("PDFをダウンロード", await t.GetStringAsync("/admin/prism/jobs/" + id));
        // thumbnails are served to the teacher only
        Assert.Equal(HttpStatusCode.OK, (await t.GetAsync("/admin/prism/face/aoi.png")).StatusCode);
        // identical request: the finished PDF is reused
        var id2 = JobId(await ServerHarness.PostFormAsync(t, "/admin/prism?handler=Start", form, "/admin/prism"));
        var st2 = JsonNode.Parse(await t.GetStringAsync($"/admin/prism/jobs/{id2}/status"))!;
        Assert.Equal("done", (string?)st2["status"]);
        Assert.True((bool)st2["from_cache"]!);
    }

    [Fact]
    public async Task Jobs_never_run_two_at_a_time()
    {
        using var h = new ServerHarness();
        h.SeedStudents(8);
        var t = await h.LoginTeacherAsync();
        var ids = new List<string>();
        foreach (var sel in new[] { "0-2", "3-5", "6,7" })
            ids.Add(JobId(await ServerHarness.PostFormAsync(t, "/admin/prism?handler=Start",
                new() { ["ids"] = sel, ["margin"] = "5", ["gap"] = "3", ["paper"] = "auto", ["guide"] = "off", ["share"] = "on" }, "/admin/prism")));
        var maxRunning = 0;
        for (var i = 0; i < 2400; i++)
        {
            var sts = new List<string>();
            foreach (var id in ids) sts.Add((string)JsonNode.Parse(await t.GetStringAsync($"/admin/prism/jobs/{id}/status"))!["status"]!);
            maxRunning = Math.Max(maxRunning, sts.Count(s => s == "running"));
            if (sts.All(s => s is "done" or "failed")) { Assert.All(sts, s => Assert.Equal("done", s)); break; }
            await Task.Delay(100);
        }
        Assert.Equal(1, maxRunning);
    }

    [Fact]
    public void Options_are_clamped()
    {
        var o = new PrismOptions(Margin: 0.5, Gap: 99, Paper: "sideways").Clamp();
        Assert.Equal(3, o.Margin);
        Assert.Equal(15, o.Gap);
        Assert.Equal("auto", o.Paper);
        Assert.Contains("--no-share-cuts", (o with { ShareCuts = false }).Args());
    }
}
