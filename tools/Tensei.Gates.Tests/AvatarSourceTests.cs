using Tensei.Gates;
using Xunit;

namespace Tensei.Gates.Tests;

/// <summary>REQ-0014 decision 4 / spec 1.5: a VRM goes into the class-visible repo only with `avatar.public: true`;
/// `vrm_private` (handed to the teacher) needs nothing in the repo.</summary>
public class AvatarSourceTests
{
    static GateResult Check(string studentYaml, bool withFile)
    {
        var root = Directory.CreateTempSubdirectory("gate-avatar").FullName;
        try
        {
            var src = Path.Combine(FixturePrTests.RepoRoot, "content", "students", "akane");
            var dst = Path.Combine(root, "content", "students", "akane");
            foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            {
                var t = Path.Combine(dst, Path.GetRelativePath(src, f));
                Directory.CreateDirectory(Path.GetDirectoryName(t)!);
                File.Copy(f, t);
            }
            File.WriteAllText(Path.Combine(dst, "student.yaml"), studentYaml);
            if (withFile) { Directory.CreateDirectory(Path.Combine(dst, "avatar")); File.WriteAllBytes(Path.Combine(dst, "avatar", "avatar.vrm"), [0x67, 0x6c, 0x54, 0x46]); }
            var r = new GateResult("card");
            var tools = FixturePrTests.RepoRoot;                   // rules/catalogue come from the teacher checkout
            StudentFolder.Load(root, "akane", r, GateRules.Load(tools), Catalogue.Load(tools));
            return r;
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    static bool AvatarError(GateResult r) => r.Errors.Any(e => e.MessageJa.Contains("VRM") || e.MessageJa.Contains("avatar"));

    [Fact]
    public void Private_handin_needs_nothing_in_the_repo()
        => Assert.False(AvatarError(Check("schema: 1\nid: akane\navatar:\n  source: vrm_private\n", false)));

    [Fact]
    public void Vrm_in_the_class_repo_requires_publication_consent()
    {
        var r = Check("schema: 1\nid: akane\navatar:\n  source: vrm_file\n  file: avatar/avatar.vrm\n", true);
        Assert.Contains(r.Errors, e => e.MessageJa.Contains("public: true") && e.MessageJa.Contains("vrm_private"));
        Assert.False(AvatarError(Check("schema: 1\nid: akane\navatar:\n  source: vrm_file\n  file: avatar/avatar.vrm\n  public: true\n", true)));
    }

    [Fact]
    public void Vroid_hub_source_is_unchanged()
        => Assert.False(AvatarError(Check("schema: 1\nid: akane\navatar:\n  source: vroid_hub\n  vroid_hub_model_id: \"8301234567890123401\"\n", false)));


    // REQ-0018: avatar.pose — the pose printed on the piece's walls
    static bool PoseError(GateResult r) => r.Errors.Any(e => e.MessageJa.Contains("pose"));
    const string Head = "schema: 1\nid: akane\navatar:\n  source: none\n  pose:\n";

    [Fact]
    public void Pose_is_accepted_with_preset_expression_and_bones()
        => Assert.False(PoseError(Check(Head + "    preset: wave\n    expression: happy\n    bones:\n      head: [5, 0, -4]\n      rightUpperArm: [0, 0, 60]\n", false)));

    [Theory]
    [InlineData("    preset: dance\n", "preset")]
    [InlineData("    expression: wink\n", "expression")]
    [InlineData("    bones:\n      tail: [0, 0, 0]\n", "tail")]
    [InlineData("    bones:\n      head: [0, 0]\n", "head")]
    [InlineData("    bones:\n      head: [0, 0, 200]\n", "-180")]
    [InlineData("    color: red\n", "color")]
    public void Bad_pose_gets_a_japanese_message(string body, string mentions)
    {
        var r = Check(Head + body, false);
        Assert.Contains(r.Errors, e => e.MessageJa.Contains("pose") && e.MessageJa.Contains(mentions));
    }
}
