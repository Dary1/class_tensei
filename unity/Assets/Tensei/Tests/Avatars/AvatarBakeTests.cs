using System.Collections;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Tensei.Cinematics;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Tensei.Avatars.Tests
{
    /// <summary>Suite <c>vrm-real-avatar</c> (bake part, REQ-0014 scope 3): piece side art of real VRMs in the
    /// <c>tensei-piece-art/1</c> format — 354×1181 px, 300 dpi pHYs, transparent background, nothing cropped (hair,
    /// accessories), feet on the common baseline and the same framing whatever the model height.</summary>
    [Category("vrm_real_avatar")]
    public sealed class AvatarBakeTests
    {
        static readonly (string name, float scale)[] Heights = { ("as-authored", 1f), ("short", 0.8f), ("tall", 1.2f) };

        [UnityTest]
        public IEnumerator Bake_RealVrm_FramingIsConsistentAcrossHeights()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Private, "private VRoid VRM");
            string outDir = VrmFixtures.OutDir != null ? Path.Combine(VrmFixtures.OutDir, "bake") : Path.Combine(Application.temporaryCachePath, "bake-test");
            var r = AvatarBake.Rig.Create(new Vector3(0, -300, 0));
            var figurePx = new List<int>();
            try
            {
                foreach (var (name, scale) in Heights)
                {
                    AvatarRig rig = null;
                    yield return VrmFixtures.Await(AvatarFactory.LoadVrm(bytes, "real_" + name, "real", null, VrmLoadOptions.Full), x => rig = x);
                    rig.transform.localScale = rig.BaseScale * scale; rig.BaseScale = rig.transform.localScale; rig.Height *= scale;
                    JObject entry = null;
                    yield return AvatarBake.BakeOne(r, rig, outDir, e => entry = e);
                    Object.Destroy(rig.gameObject);
                    TestContext.WriteLine(entry.ToString(Newtonsoft.Json.Formatting.None));
                    Assert.AreEqual("1.0", (string)entry["vrm"]["version"]);
                    int baseline = (int)entry["baseline_px"];
                    foreach (var side in new[] { "front", "right", "back", "left" })
                    {
                        var path = Path.Combine(outDir, "art", "real_" + name, side + ".png");
                        var png = File.ReadAllBytes(path);
                        Assert.AreEqual(300, Png.ReadDpi(png), $"{name}/{side}: 300 dpi");
                        var t = new Texture2D(2, 2); t.LoadImage(png);
                        Assert.AreEqual(AvatarBake.ArtW, t.width); Assert.AreEqual(AvatarBake.ArtH, t.height);
                        var px = t.GetPixels32();
                        int W = t.width, H = t.height, lo = H, hi = -1, opaque = 0;
                        for (int y = 0; y < H; y++)
                            for (int x = 0; x < W; x++)
                                if (px[y * W + x].a > 8) { opaque++; lo = Mathf.Min(lo, y); hi = Mathf.Max(hi, y); }
                        // nothing touches an edge = nothing cropped (texture rows are bottom-up)
                        for (int x = 0; x < W; x++) { Assert.Less(px[x].a, 9, $"{name}/{side}: bottom row"); Assert.Less(px[(H - 1) * W + x].a, 9, $"{name}/{side}: top row cropped"); }
                        for (int y = 0; y < H; y++) { Assert.Less(px[y * W].a, 9, $"{name}/{side}: left edge cropped"); Assert.Less(px[y * W + W - 1].a, 9, $"{name}/{side}: right edge cropped"); }
                        Assert.Greater(opaque, W * H / 12, $"{name}/{side}: figure present");
                        Assert.AreEqual(0, px[0].a, "transparent background");
                        Assert.That(lo, Is.InRange(baseline - 4, baseline + 4), $"{name}/{side}: feet on the baseline");
                        if (side == "front") figurePx.Add(hi - lo);
                        if ((string)entry["fit"] == "height") Assert.That(hi - lo, Is.InRange((int)(AvatarBake.ArtH * (1 - 2 * AvatarBake.Margin)) - 8, (int)(AvatarBake.ArtH * (1 - 2 * AvatarBake.Margin)) + 2), $"{name}/{side}: fills the height");
                        Object.Destroy(t);
                    }
                    var face = new Texture2D(2, 2); face.LoadImage(File.ReadAllBytes(Path.Combine(outDir, "faces", "real_" + name + ".png")));
                    Assert.AreEqual(256, face.width);
                    Object.Destroy(face);
                }
                // same framing regardless of the model height
                // same framing whatever the model height: a 0.8× and a 1.2× copy fill the panel like the original (the
                // remaining spread comes from the settled skirt/hair width when a side view limits the scale)
                TestContext.WriteLine("figure height in px (front): " + string.Join(",", figurePx));
                Assert.LessOrEqual(Mathf.Max(figurePx.ToArray()) - Mathf.Min(figurePx.ToArray()), Mathf.Max(figurePx.ToArray()) * 0.1f, "figure height in px: " + string.Join(",", figurePx));
                Assert.Greater(Mathf.Min(figurePx.ToArray()), AvatarBake.ArtH * 0.6f, "the figure fills most of the panel height");
            }
            finally
            {
                Object.Destroy(r.Stage.gameObject);
                if (VrmFixtures.OutDir == null && Directory.Exists(outDir)) Directory.Delete(outDir, true);
            }
        }

        [UnityTest]
        public IEnumerator Bake_StandIn_StillWorks()
        {
            string outDir = Path.Combine(Application.temporaryCachePath, "bake-standin");
            var r = AvatarBake.Rig.Create(new Vector3(0, -300, 0));
            var rig = AvatarFactory.StandIn("mina", "ミナ", 3, null);
            JObject entry = null;
            yield return AvatarBake.BakeOne(r, rig, outDir, e => entry = e);
            Object.Destroy(rig.gameObject); Object.Destroy(r.Stage.gameObject);
            Assert.AreEqual("stand-in", (string)entry["source"]);
            var png = File.ReadAllBytes(Path.Combine(outDir, "art", "mina", "front.png"));
            Assert.AreEqual(300, Png.ReadDpi(png));
            Directory.Delete(outDir, true);
        }
    }
}
