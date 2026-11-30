using System.Collections;
using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Tensei.Cinematics;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Tensei.Avatars.Tests
{
    /// <summary>Suite <c>prism-bake</c> (REQ-0018): the bake in prism mode — the four views have the orientation the
    /// prism pipeline's fold simulation assumes (<c>vision/tensei_vision/prism/views.py</c> VIEWS), poses and
    /// expressions are applied and echoed, renders are deterministic, supersampled size.</summary>
    [Category("prism_bake")]
    public sealed class PrismBakeTests
    {
        static AvatarBake.Options Prism() => AvatarBake.Options.From(JObject.Parse("{\"mode\":\"prism\",\"dpi\":300,\"supersample\":2,\"light\":\"camera\"}"));

        static Texture2D Load(string path) { var t = new Texture2D(2, 2); t.LoadImage(File.ReadAllBytes(path)); return t; }

        /// <summary>Mean x (0..1, left to right) of the pixels matching a colour class, or -1 when absent.</summary>
        static float CentroidX(Texture2D t, System.Func<Color32, bool> match)
        {
            var px = t.GetPixels32();
            double sx = 0; int n = 0;
            for (int i = 0; i < px.Length; i++) if (px[i].a > 200 && match(px[i])) { sx += i % t.width; n++; }
            return n < 30 ? -1f : (float)(sx / n / t.width);
        }

        static bool Magenta(Color32 c) => c.r > 150 && c.b > 150 && c.g < 90;
        static bool Cyan(Color32 c) => c.g > 150 && c.b > 150 && c.r < 90;
        static bool Yellow(Color32 c) => c.r > 150 && c.g > 150 && c.b < 90;

        [UnityTest]
        public IEnumerator Bake_ViewsMatchThePrismFrames()
        {
            // magenta block on the avatar's FRONT, cyan on its LEFT (-X in the normalized convention), yellow on its BACK
            string outDir = Path.Combine(Application.temporaryCachePath, "prism-views");
            var r = AvatarBake.Rig.Create(new Vector3(0, -300, 0));
            var rig = AvatarFactory.StandIn("viewtest", "V", 2, null);
            float y = rig.Height * 0.55f;
            CineKit.Prim(PrimitiveType.Cube, rig.transform, new Vector3(0, y, 0.22f), new Vector3(0.12f, 0.12f, 0.12f), Color.magenta, "Front");
            CineKit.Prim(PrimitiveType.Cube, rig.transform, new Vector3(-0.32f, y, 0), new Vector3(0.12f, 0.12f, 0.12f), Color.cyan, "Left");
            CineKit.Prim(PrimitiveType.Cube, rig.transform, new Vector3(0, y, -0.22f), new Vector3(0.12f, 0.12f, 0.12f), Color.yellow, "Back");
            rig.Spec = PoseSpec.Parse(null);
            JObject entry = null;
            yield return AvatarBake.BakeOne(r, rig, outDir, e => entry = e, Prism());
            Object.Destroy(rig.gameObject); Object.Destroy(r.Stage.gameObject);
            string A(string side) => Path.Combine(outDir, "art", "viewtest", side + ".png");
            var front = Load(A("front")); var left = Load(A("left")); var right = Load(A("right")); var back = Load(A("back"));
            // VIEWS: front camera-right = the piece's LEFT; left camera-right = -FRONT; right camera-right = FRONT; back = RIGHT
            Assert.Greater(CentroidX(front, Cyan), 0.55f, "front view: the avatar's left on the image right");
            Assert.That(CentroidX(left, Magenta), Is.InRange(0f, 0.45f), "left view: the avatar's front on the image left");
            Assert.Greater(CentroidX(left, Yellow), 0.55f, "left view: the avatar's back on the image right");
            Assert.Greater(CentroidX(right, Magenta), 0.55f, "right view: the avatar's front on the image right");
            Assert.That(CentroidX(right, Yellow), Is.InRange(0f, 0.45f), "right view: the avatar's back on the image left");
            Assert.That(CentroidX(back, Cyan), Is.InRange(0f, 0.45f), "back view: the avatar's left on the image left");
            Assert.AreEqual(708, front.width); Assert.AreEqual(2362, front.height);
            Assert.AreEqual(600, Png.ReadDpi(File.ReadAllBytes(A("front"))), "2x supersampled 300 dpi");
            foreach (var t in new[] { front, left, right, back }) Object.Destroy(t);
            Directory.Delete(outDir, true);
        }

        [UnityTest]
        public IEnumerator Bake_PosesAreAppliedEchoedAndDeterministic()
        {
            string outDir = Path.Combine(Application.temporaryCachePath, "prism-poses");
            var r = AvatarBake.Rig.Create(new Vector3(0, -300, 0));
            var opt = Prism();
            var pixels = new System.Collections.Generic.Dictionary<string, Color32[]>();
            foreach (var (name, pose) in new[] {
                ("stand", "{\"preset\":\"stand\"}"), ("stand2", "{\"preset\":\"stand\"}"),
                ("cheer", "{\"preset\":\"cheer\",\"expression\":\"happy\",\"bones\":{\"head\":[0,0,8]}}") })
            {
                var rig = AvatarFactory.StandIn("pose_" + name.TrimEnd('2'), "P", 4, null);
                rig.StudentId = "pose_" + name;
                rig.Spec = PoseSpec.Parse(JObject.Parse(pose));
                JObject entry = null;
                yield return AvatarBake.BakeOne(r, rig, outDir, e => entry = e, opt);
                Object.Destroy(rig.gameObject);
                yield return null;
                var echo = (JObject)entry["pose"];
                Assert.AreEqual((string)JObject.Parse(pose)["preset"], (string)echo["preset"]);
                if (name == "cheer")
                {
                    Assert.AreEqual("happy", (string)echo["expression"]);
                    Assert.AreEqual(8.0, (double)echo["bones"]["head"][2], 1e-6);
                }
                var t = Load(Path.Combine(outDir, "art", "pose_" + name, "front.png"));
                pixels[name] = t.GetPixels32();
                Object.Destroy(t);
            }
            Object.Destroy(r.Stage.gameObject);
            int Diff(Color32[] a, Color32[] b) { int n = 0; for (int i = 0; i < a.Length; i++) if (Mathf.Abs(a[i].a - b[i].a) > 64) n++; return n; }
            Assert.AreEqual(0, Diff(pixels["stand"], pixels["stand2"]), "same pose twice = same silhouette (frozen, deterministic)");
            Assert.Greater(Diff(pixels["stand"], pixels["cheer"]), 2000, "the cheer preset raises the arms");
            Directory.Delete(outDir, true);
        }

        [UnityTest]
        public IEnumerator Bake_VrmPointPresetAndExpression()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Sample, "sample VRM (Seed-san)");
            var r = AvatarBake.Rig.Create(new Vector3(0, -300, 0));
            AvatarRig rig = null;
            yield return VrmFixtures.Await(AvatarFactory.LoadVrm(bytes, "seed_point", "seed", r.Stage, VrmLoadOptions.Full), x => rig = x);
            rig.transform.localPosition = Vector3.zero;
            rig.Frozen = true; rig.Breath = 0;
            rig.Spec = PoseSpec.Parse(JObject.Parse("{\"preset\":\"point\",\"expression\":\"surprised\"}"));
            for (int i = 0; i < 10; i++) yield return null;
            var sh = rig.Vrm.Bone(HumanBodyBones.RightUpperArm).position;
            var hand = rig.Vrm.Bone(HumanBodyBones.RightHand).position;
            var fwd = rig.transform.forward;
            Assert.Greater(Vector3.Dot(hand - sh, fwd), 0.25f, "the right hand points forward");
            Assert.Greater(rig.Vrm.Instance.Runtime.Expression.GetWeight(UniVRM10.ExpressionKey.Surprised), 0.99f, "expression applied");
            Assert.Less(rig.Vrm.Instance.Runtime.Expression.GetWeight(UniVRM10.ExpressionKey.Blink), 0.01f, "eyes open while frozen");
            Object.Destroy(rig.gameObject); Object.Destroy(r.Stage.gameObject);
        }
    }
}
