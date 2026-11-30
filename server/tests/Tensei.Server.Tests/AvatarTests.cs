using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Tensei.Server.Avatars;
using Tensei.Server.Ending;
using Tensei.Server.Services;
using Xunit;
using Xunit.Abstractions;

namespace Tensei.Server.Tests;

/// <summary>Suite `vrm-import-validation` (REQ-0014): the teacher's VRM import — version, size, budget, humanoid,
/// meta/licence policy, private storage, cabinet gating, end-roll credits.</summary>
public class AvatarTests(ITestOutputHelper output)
{
    // ------------------------------------------------------------------ synthetic VRMs (Harness/SyntheticVrm.cs)
    static readonly string[] AllBones = VrmInspector.RequiredBones.Concat(VrmInspector.PoseBones).ToArray();
    public static byte[] Glb(JsonObject json, byte[]? bin = null) => SyntheticVrm.Glb(json, bin);
    static byte[] Png(int w, int h) => SyntheticVrm.Png(w, h);
    public static byte[] Vrm10(Action<JsonObject>? meta = null, IEnumerable<string>? bones = null, long tris = 30000, int texSide = 2048)
        => SyntheticVrm.Vrm10(meta, bones, tris, texSide);

    static byte[] Vrm0(string allowed = "OnlyAuthor", string commercial = "Disallow", string license = "Redistribution_Prohibited")
    {
        var hb = new JsonArray();
        int n = 0;
        foreach (var b in AllBones) hb.Add(new JsonObject { ["bone"] = b, ["node"] = n++ });
        return Glb(new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["extensions"] = new JsonObject
            {
                ["VRM"] = new JsonObject
                {
                    ["specVersion"] = "0.0",
                    ["meta"] = new JsonObject { ["title"] = "Old", ["author"] = "someone", ["allowedUserName"] = allowed, ["violentUssageName"] = "Disallow",
                        ["sexualUssageName"] = "Disallow", ["commercialUssageName"] = commercial, ["licenseName"] = license },
                    ["humanoid"] = new JsonObject { ["humanBones"] = hb },
                    ["blendShapeMaster"] = new JsonObject { ["blendShapeGroups"] = new JsonArray(new JsonObject { ["presetName"] = "blink" }) },
                },
            },
            ["meshes"] = new JsonArray(),
        });
    }

    // ------------------------------------------------------------------ inspector

    [Fact]
    public void Vrm10_is_read_with_meta_budget_and_bones()
    {
        var r = VrmInspector.Inspect(Vrm10());
        Assert.True(r.Ok, string.Join(" / ", r.Errors));
        Assert.Equal("1.0", r.Version);
        Assert.Equal("onlyAuthor", r.Meta.AvatarPermission);
        Assert.Equal(30000, r.Triangles);
        Assert.Equal(2048, r.TextureMaxSide);
        Assert.True(r.HasBlink);
        Assert.Equal(2, r.SpringJoints);
    }

    [Fact]
    public void Not_a_vrm_gives_japanese_errors()
    {
        var r = VrmInspector.Inspect(Encoding.UTF8.GetBytes("PK\u0003\u0004 this is a zip archive"));
        Assert.False(r.Ok);
        Assert.Contains("VRM ファイルではありません", r.Errors[0]);
        var plain = VrmInspector.Inspect(Glb(new JsonObject { ["asset"] = new JsonObject { ["version"] = "2.0" } }));
        Assert.Contains(plain.Errors, e => e.Contains("VRM の情報"));
        var broken = Vrm10(); broken[20] = (byte)'x'; broken[21] = (byte)'x';
        Assert.False(VrmInspector.Inspect(broken).Ok);
    }

    [Fact]
    public void Missing_humanoid_bones_and_budget_violations_are_errors()
    {
        var r = VrmInspector.Inspect(Vrm10(bones: AllBones.Where(b => b != "leftLowerLeg" && b != "neck")));
        Assert.Contains(r.Errors, e => e.Contains("leftLowerLeg"));
        Assert.Contains(r.Warnings, e => e.Contains("neck"));
        Assert.Contains(VrmInspector.Inspect(Vrm10(tris: 400_000)).Errors, e => e.Contains("ポリゴンが多すぎます"));
        Assert.Contains(VrmInspector.Inspect(Vrm10(tris: 150_000)).Warnings, e => e.Contains("ポリゴンが多め"));
        Assert.Contains(VrmInspector.Inspect(Vrm10(texSide: 16384)).Errors, e => e.Contains("テクスチャが大きすぎます"));
        var big = new byte[VrmInspector.MaxBytes + 10]; Vrm10().CopyTo(big, 0);
        Assert.Contains(VrmInspector.Inspect(big).Errors, e => e.Contains("ファイルが大きすぎます"));
        Assert.Equal("onlyAuthor", VrmInspector.Inspect(Vrm10(m => m.Remove("avatarPermission"))).Meta.AvatarPermission);   // VRM default
    }

    [Fact]
    public void Vrm0x_is_supported_with_a_warning_and_conservative_licence_mapping()
    {
        var r = VrmInspector.Inspect(Vrm0());
        Assert.True(r.Ok, string.Join(" / ", r.Errors));
        Assert.Equal("0.x", r.Version);
        Assert.Contains(r.Warnings, w => w.Contains("VRM 1.0") && w.Contains("書き出し直して"));
        Assert.Equal("onlyAuthor", r.Meta.AvatarPermission);
        Assert.False(r.Meta.Redistribution);
        Assert.Equal("prohibited", r.Meta.Modification);
        var cc = VrmInspector.Inspect(Vrm0("Everyone", "Allow", "CC_BY")).Meta;
        Assert.Equal("everyone", cc.AvatarPermission);
        Assert.Equal("personalProfit", cc.CommercialUsage);            // 0.x "Allow" does not say corporations
        Assert.True(cc.Redistribution);
        Assert.Equal("required", cc.CreditNotation);
        Assert.False(cc.PoliticalOrReligious);                         // not expressible in 0.x → not allowed
        Assert.Equal("onlySeparatelyLicensedPerson", VrmInspector.Inspect(Vrm0("ExplicitlyLicensedPerson")).Meta.AvatarPermission);
    }

    // ------------------------------------------------------------------ policy

    [Fact]
    public void Policy_follows_consent_authorship_and_meta()
    {
        var restrictive = VrmInspector.Inspect(Vrm10()).Meta;          // like VRoid Studio's defaults
        V(AvatarPolicy.Evaluate(restrictive, consent: false, selfMade: true, publicConsent: true), "blocked", "blocked", "blocked");
        V(AvatarPolicy.Evaluate(restrictive, true, true, false), "allowed", "allowed", "blocked");
        V(AvatarPolicy.Evaluate(restrictive, true, true, true), "allowed", "allowed", "warn");
        V(AvatarPolicy.Evaluate(restrictive, true, false, true), "blocked", "blocked", "blocked");   // a third-party onlyAuthor model
        var open = VrmInspector.Inspect(Vrm10(m => { m["avatarPermission"] = "everyone"; m["commercialUsage"] = "corporation"; })).Meta;
        V(AvatarPolicy.Evaluate(open, true, false, true), "allowed", "allowed", "allowed");
        var personal = VrmInspector.Inspect(Vrm10(m => m["avatarPermission"] = "everyone")).Meta;
        V(AvatarPolicy.Evaluate(personal, true, false, true), "warn", "warn", "blocked");
        // credits: a self-made avatar is credited with the display name — never the meta author (may be a real name)
        Assert.Equal("アバター：ミナ（VRoid Studio）", AvatarPolicy.Credit(restrictive, true, "ミナ"));
        Assert.DoesNotContain("Real Name", AvatarPolicy.Credit(restrictive, true, "ミナ"));
        Assert.Contains("Real Name Example", AvatarPolicy.Credit(restrictive, false, "ミナ"));
        Assert.Null(AvatarPolicy.Credit(VrmInspector.Inspect(Vrm10(m => m["creditNotation"] = "unnecessary")).Meta, true, "ミナ"));

        static void V(List<UseDecision> d, string display, string print, string video)
        {
            Assert.Equal(display, d.Single(x => x.Use == AvatarPolicy.ClassDisplay).Verdict.ToString().ToLowerInvariant());
            Assert.Equal(print, d.Single(x => x.Use == AvatarPolicy.PiecePrint).Verdict.ToString().ToLowerInvariant());
            Assert.Equal(video, d.Single(x => x.Use == AvatarPolicy.PublicVideo).Verdict.ToString().ToLowerInvariant());
        }
    }

    // ------------------------------------------------------------------ store + cabinet + ending

    [Fact]
    public async Task Import_stores_privately_and_gates_the_cabinet_by_consent()
    {
        using var h = new ServerHarness();
        var ids = h.SeedStudents(3);                                   // seeded with avatar consent
        var store = h.Get<AvatarStore>();
        var bad = store.Import(ids[1], Vrm10(bones: ["hips"]), "bad.vrm");
        Assert.False(bad.Stored);
        Assert.False(File.Exists(store.VrmPath(ids[1])));
        var ok = store.Import(ids[0], Vrm10(), "mina.vrm");
        Assert.True(ok.Stored, AvatarStore.Text(ok.Json));
        output.WriteLine(AvatarStore.Text(ok.Json));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.VrmPath(ids[0])));
        Assert.StartsWith(Path.GetFullPath(h.Options.StatePath), Path.GetFullPath(store.VrmPath(ids[0])));   // server state, not the repo
        var http = h.CabinetHttp();
        var roster = JsonNode.Parse(await http.GetStringAsync("/api/cabinet/roster"))!["units"]!.AsArray();
        Assert.Equal($"/api/cabinet/avatars/{ids[0]}.vrm", roster.Single(u => (string)u!["id"]! == ids[0])!["avatar_url"]!.GetValue<string>());
        Assert.Null(roster.Single(u => (string)u!["id"]! == ids[1])!["avatar_url"]);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/cabinet/avatars/{ids[0]}.vrm")).StatusCode);
        // consent withdrawn → no URL, file refused, uses blocked
        var st = h.Get<StudentService>();
        var s = st.Get(ids[0])!;
        st.Update(new StudentInput(s.Id, s.Nickname, s.NicknameReading, (int)s.MarkerId, true, false, null, null, null), "test");
        roster = JsonNode.Parse(await http.GetStringAsync("/api/cabinet/roster"))!["units"]!.AsArray();
        Assert.Null(roster.Single(u => (string)u!["id"]! == ids[0])!["avatar_url"]);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/cabinet/avatars/{ids[0]}.vrm")).StatusCode);
        Assert.Equal("blocked", store.Report(ids[0])!["uses"]!["class_display"]!["verdict"]!.GetValue<string>());
        // consent given again → allowed, and the end roll carries the credit (display name only)
        st.Update(new StudentInput(s.Id, s.Nickname, s.NicknameReading, (int)s.MarkerId, true, true, null, null, null), "test");
        var ending = await h.Get<EndingService>().BuildAsync();
        var credits = ending["avatar_credits"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Single(credits);
        Assert.Contains(s.Nickname, credits[0]);
        Assert.DoesNotContain("Real Name", credits[0]);
        // a third-party onlyAuthor model is never shown
        Assert.True(store.Import(ids[2], Vrm10(), "x.vrm", selfMade: false).Stored);
        Assert.False(store.CabinetAllowed(st.Get(ids[2])!));
    }

    [Fact]
    public void Real_private_vrm_report_when_available()
    {
        var p = Environment.GetEnvironmentVariable("TENSEI_PRIVATE_VRM");
        if (string.IsNullOrEmpty(p) || !File.Exists(p)) { output.WriteLine("TENSEI_PRIVATE_VRM not set — skipped (private asset)"); return; }
        var r = VrmInspector.Inspect(p);
        var j = AvatarPolicy.ToJson(r, AvatarPolicy.Evaluate(r.Meta, true, true, false), true, false, AvatarPolicy.Credit(r.Meta, true, "（表示名）"));
        output.WriteLine(AvatarStore.Text(j));
        Assert.True(r.Ok, string.Join(" / ", r.Errors));
        Assert.Equal("1.0", r.Version);
        Assert.Empty(VrmInspector.RequiredBones.Where(b => !r.Bones.Contains(b)));
    }
}
