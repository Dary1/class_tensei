using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Tensei.Server.Avatars;
using Tensei.Server.Prism;
using Tensei.Server.Services;
using Xunit;

namespace Tensei.Server.Tests;

/// <summary>REQ-0019: private VRMs on the print page — a student's imported VRM and an extra piece outside the roster
/// (synthetic VRM, placeholder renderer): listed, thumbnail, printed with other units; every derived URL needs the
/// teacher login and is private/no-store; an unusable VRM is reported per unit, the rest prints.</summary>
[Trait("Category", "Integration")]
public class PrismPrivateTests
{
    static readonly byte[] PngTag = Encoding.ASCII.GetBytes("tensei").Concat(new byte[] { 0 }).Concat(Encoding.ASCII.GetBytes("private" + "-avatar")).ToArray();
    static readonly byte[] PdfTag = Encoding.ASCII.GetBytes("tensei-" + "private" + "-avatar");

    static bool Contains(byte[] hay, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= hay.Length; i++)
        {
            int k = 0;
            while (k < needle.Length && hay[i + k] == needle[k]) k++;
            if (k == needle.Length) return true;
        }
        return false;
    }

    static ServerHarness World(out PrismUnitStore extras)
    {
        var h = new ServerHarness();
        h.SeedStudents(3);
        var av = h.Get<AvatarStore>();
        Assert.True(av.Import("aoi", SyntheticVrm.Vrm10(), "aoi.vrm").Stored);                 // a student's private VRM
        extras = h.Get<PrismUnitStore>();
        extras.Add("vrm_test", 25, "テスト（VRM）", null, "test");                               // an extra piece
        Assert.True(av.ImportExtra("vrm_test", SyntheticVrm.Vrm10(), "x.vrm").Stored);
        return h;
    }

    static void AssertPrivateNoStore(HttpResponseMessage r, string what, bool page = false)
    {
        var cc = r.Headers.CacheControl;
        // pages with a form get "no-cache, no-store" from the antiforgery middleware: no-store is what keeps them out
        // of every cache (browser, Cloudflare); files and JSON are explicitly "private, no-store"
        Assert.True(page ? cc is { NoStore: true } : cc is { Private: true, NoStore: true }, $"{what}: Cache-Control {cc}");
    }

    static async Task WaitFace(HttpClient t, string id)
    {
        for (var i = 0; i < 600; i++)
        {
            await t.GetAsync("/admin/prism");   // triggers the thumbnail job when needed
            if ((await t.GetAsync($"/admin/prism/face/{id}.png")).StatusCode == HttpStatusCode.OK) return;
            await Task.Delay(200);
        }
        throw new TimeoutException("thumbnail not made");
    }

    static async Task<string> PrintAsync(HttpClient t, string ids)
    {
        var r = await ServerHarness.PostFormAsync(t, "/admin/prism?handler=Start",
            new() { ["ids"] = ids, ["margin"] = "5", ["gap"] = "3", ["paper"] = "auto", ["guide"] = "on", ["share"] = "on" }, "/admin/prism");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var id = r.Headers.Location!.ToString()["/admin/prism/jobs/".Length..];
        for (var i = 0; i < 1200; i++)
        {
            var st = JsonNode.Parse(await t.GetStringAsync($"/admin/prism/jobs/{id}/status"))!;
            if ((string?)st["status"] is "done") return id;
            if ((string?)st["status"] is "failed") throw new InvalidOperationException(st.ToJsonString());
            await Task.Delay(200);
        }
        throw new TimeoutException();
    }

    [Fact]
    public async Task Private_vrms_are_listed_thumbnailed_and_printed_for_the_teacher_only()
    {
        using var h = World(out _);
        var t = await h.LoginTeacherAsync();
        var page = await t.GetAsync("/admin/prism");
        AssertPrivateNoStore(page, "page", page: true);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("vrm_test", html);
        Assert.Contains("追加の駒・VRM（非公開）", html);
        Assert.Contains("VRM（非公開）", html);   // aoi
        await WaitFace(t, "vrm_test");
        await WaitFace(t, "aoi");
        var face = await t.GetAsync("/admin/prism/face/vrm_test.png");
        AssertPrivateNoStore(face, "thumbnail");
        Assert.Equal("image/png", face.Content.Headers.ContentType!.MediaType);
        Assert.True(Contains(await face.Content.ReadAsByteArrayAsync(), PngTag), "thumbnail carries the provenance tag");
        // mixed selection: the extra piece by marker, a student with a private VRM, a stand-in
        var plan = JsonNode.Parse(await t.GetStringAsync("/admin/prism/plan?ids=25,0,1"))!;
        Assert.True((bool)plan["ok"]!);
        Assert.Equal(new[] { "aoi", "ami", "vrm_test" }, plan["selected"]!.AsArray().Select(x => (string)x!["id"]!).ToArray());
        var job = await PrintAsync(t, "25,0,1");
        var pdf = await t.GetAsync($"/admin/prism/jobs/{job}/pdf");
        AssertPrivateNoStore(pdf, "pdf");
        var bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.True(Contains(bytes, PdfTag), "PDF carries the provenance tag");
        AssertPrivateNoStore(await t.GetAsync($"/admin/prism/jobs/{job}/status"), "status");
        AssertPrivateNoStore(await t.GetAsync($"/admin/prism/jobs/{job}"), "job page", page: true);
        // anonymous: nothing; a student: nothing
        var anon = h.Anonymous();
        foreach (var u in new[] { "/admin/prism/face/vrm_test.png", "/admin/prism/face/aoi.png", $"/admin/prism/jobs/{job}/pdf",
                     $"/admin/prism/jobs/{job}/pdf?download=1", $"/admin/prism/jobs/{job}/status", "/admin/prism/plan?ids=25" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(u)).StatusCode);
        foreach (var u in new[] { "/admin/prism", $"/admin/prism/jobs/{job}" })
        {
            var r = await anon.GetAsync(u);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            Assert.Contains("login", r.Headers.Location!.ToString());
        }
        var s = await h.LoginAsync("emi");
        foreach (var u in new[] { "/admin/prism/face/vrm_test.png", $"/admin/prism/jobs/{job}/pdf" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await s.GetAsync(u)).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await s.GetAsync("/admin/prism")).StatusCode);
    }

    [Fact]
    public async Task An_unusable_private_vrm_is_reported_and_the_rest_prints()
    {
        using var h = World(out _);
        var av = h.Get<AvatarStore>();
        File.WriteAllBytes(av.ExtraVrmPath("vrm_test"), Encoding.ASCII.GetBytes("not a vrm at all"));   // broken file
        File.Delete(av.VrmPath("aoi"));                                                                // missing file
        var t = await h.LoginTeacherAsync();
        var html = await t.GetStringAsync("/admin/prism");
        Assert.Contains("使用不可：VRMファイルが壊れています", html);
        Assert.Contains("使用不可：VRMファイルがありません", html);
        var plan = JsonNode.Parse(await t.GetStringAsync("/admin/prism/plan?ids=all"))!;
        Assert.True((bool)plan["ok"]!);
        Assert.Equal(2, plan["warnings"]!.AsArray().Count);
        Assert.Equal(new[] { "ami", "emi" }, plan["selected"]!.AsArray().Select(x => (string)x!["id"]!).ToArray());
        var job = await PrintAsync(t, "all");
        var page = await t.GetStringAsync($"/admin/prism/jobs/{job}");
        Assert.Contains("使えないため除きました", page);
        Assert.Equal(HttpStatusCode.OK, (await t.GetAsync($"/admin/prism/jobs/{job}/pdf")).StatusCode);
        var only = JsonNode.Parse(await t.GetStringAsync("/admin/prism/plan?ids=25"))!;
        Assert.False((bool)only["ok"]!);
    }

    [Fact]
    public void Extra_pieces_never_share_a_marker_or_an_id_with_students()
    {
        using var h = World(out var extras);
        var st = h.Get<StudentService>();
        Assert.Throws<ArgumentException>(() => st.Create(new StudentInput("newkid", "ニュー", null, 25, true, true, null, null, null), "t"));
        Assert.Throws<ArgumentException>(() => st.Create(new StudentInput("vrm_test", "ニュー", null, 30, true, true, null, null, null), "t"));
        Assert.Throws<ArgumentException>(() => extras.Add("spare", 0, "予備", null, "t"));      // aoi has marker 0
        Assert.Throws<ArgumentException>(() => extras.Add("aoi", 40, "予備", null, "t"));       // a student id
        extras.Add("spare", 40, "予備", null, "t");
        Assert.Equal(new[] { "vrm_test", "spare" }, extras.All().Select(x => x.Id).ToArray());
        Assert.True(extras.Remove("vrm_test", "t"));
        Assert.False(File.Exists(h.Get<AvatarStore>().ExtraVrmPath("vrm_test")));
        // extra pieces are not students: the class (scan size, waves) is unchanged
        Assert.Equal(3, st.All(activeOnly: true).Count);
    }
}
