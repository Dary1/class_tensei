using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Tensei.Cinematics;
using UniVRM10;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Tensei.Avatars.Tests
{
    /// <summary>Suite <c>vrm-real-avatar</c>: a real VRoid Studio VRM 1.0 export loads under URP with MToon (no fallback),
    /// outlines, cutout/transparent hair and lashes, linear colour, spring bones that settle, blink/expressions/look-at,
    /// first-person and thumbnail meta handled, and the class budget policy (REQ-0014 scope 1, 4).</summary>
    [Category("vrm_real_avatar")]
    public sealed class VrmRealAvatarTests
    {
        readonly List<Object> _cleanup = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            foreach (var o in _cleanup) if (o != null) Object.Destroy(o);
            _cleanup.Clear();
        }

        IEnumerator Load(byte[] bytes, string id, VrmLoadOptions opt, System.Action<AvatarRig> done)
        {
            AvatarRig rig = null;
            yield return VrmFixtures.Await(AvatarFactory.LoadVrm(bytes, id, id, null, opt), r => rig = r);
            _cleanup.Add(rig.gameObject);
            done(rig);
        }

        static JObject Gltf(byte[] b) => VrmFixtures.ReadGlb(b).json;

        [UnityTest]
        public IEnumerator Real_Vrm10_LoadsWithMToonUrpMaterials()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Private, "private VRoid VRM");
            Assert.AreEqual(ColorSpace.Linear, QualitySettings.activeColorSpace, "project must render in linear colour space");
            AvatarRig rig = null;
            yield return Load(bytes, "real", VrmLoadOptions.Full, r => rig = r);
            var a = rig.Vrm;
            Assert.IsFalse(a.Vrm0x, "VRM 1.0 file migrated as 0.x?");
            Assert.That(a.AuthoredHeight, Is.InRange(1.3f, 1.9f), "authored height");
            Assert.AreEqual(1f, rig.transform.localScale.y, 1e-4, "a plausible height is kept (REQ-0014 decision 1)");
            // meta
            Assert.IsTrue((bool)a.Meta["present"]);
            TestContext.WriteLine("meta: " + a.Meta.ToString(Newtonsoft.Json.Formatting.None));
            Assert.IsTrue((bool)a.Meta["has_thumbnail"], "the meta thumbnail is read");
            Assert.IsNull(a.Instance.Vrm.Meta.Thumbnail, "the thumbnail is dropped after reading (not shown by the cabinet)");
            // materials: glTF intent vs Unity state
            var gl = Gltf(bytes);
            var byName = new Dictionary<string, JObject>();
            foreach (JObject m in (JArray)gl["materials"]) byName[(string)m["name"]] = m;
            int checkedMats = 0, outlines = 0, cutouts = 0, blends = 0;
            foreach (var r in rig.GetComponentsInChildren<Renderer>())
                foreach (var mat in r.sharedMaterials)
                {
                    Assert.IsNotNull(mat, $"{r.name}: null material");
                    Assert.AreEqual("VRM10/Universal Render Pipeline/MToon10", mat.shader.name, $"{mat.name}: shader");
                    Assert.IsTrue(mat.shader.isSupported, $"{mat.name}: shader unsupported on {SystemInfo.graphicsDeviceType}");
                    string key = byName.Keys.FirstOrDefault(k => mat.name.StartsWith(k));
                    Assert.IsNotNull(key, $"{mat.name}: no glTF material");
                    var g = byName[key];
                    string alpha = (string)g["alphaMode"] ?? "OPAQUE";
                    var mt = g["extensions"]?["VRMC_materials_mtoon"] as JObject;
                    if (alpha == "MASK") { Assert.IsTrue(mat.IsKeywordEnabled("_ALPHATEST_ON"), $"{mat.name}: cutout keyword"); cutouts++; }
                    if (alpha == "BLEND")
                    {
                        Assert.IsTrue(mat.IsKeywordEnabled("_ALPHABLEND_ON"), $"{mat.name}: blend keyword");
                        Assert.GreaterOrEqual(mat.renderQueue, 2501, $"{mat.name}: transparent queue");
                        blends++;
                    }
                    if (alpha == "OPAQUE") Assert.IsFalse(mat.IsKeywordEnabled("_ALPHATEST_ON") || mat.IsKeywordEnabled("_ALPHABLEND_ON"), $"{mat.name}: opaque");
                    if ((string)mt?["outlineWidthMode"] == "worldCoordinates" && (float?)mt?["outlineWidthFactor"] > 0)
                    {
                        Assert.IsTrue(mat.IsKeywordEnabled("_MTOON_OUTLINE_WORLD"), $"{mat.name}: outline keyword");
                        outlines++;
                    }
                    var main = mat.GetTexture("_MainTex") as Texture2D;
                    if (main != null && main.width > 8) Assert.IsTrue(GraphicsFormatUtility.IsSRGBFormat(main.graphicsFormat), $"{mat.name}: base colour texture must be sRGB");
                    checkedMats++;
                }
            TestContext.WriteLine($"materials {checkedMats}: cutout {cutouts}, transparent {blends}, outlined {outlines}; tris {a.Triangles}; tex {a.TextureBytesBefore / 1048576f:F0} MB; load {a.LoadMs:F0} ms");
            Assert.Greater(cutouts, 0); Assert.Greater(blends, 0); Assert.Greater(outlines, 0);
            // first person: nothing of a third-person body is hidden (this model annotates no firstPersonOnly mesh)
            Assert.AreEqual(rig.GetComponentsInChildren<Renderer>().Length, rig.GetComponentsInChildren<Renderer>().Count(x => x.enabled));
            // 4K render: no error-shader magenta, figure visible
            yield return null; yield return null;
            var cam = VrmFixtures.RenderCamera(3840, 2160, out var rt);
            _cleanup.Add(cam.gameObject); _cleanup.Add(rt);
            foreach (var (name, dir) in new[] { ("front", new Vector3(0.25f, 0.1f, 1)), ("back", new Vector3(-0.3f, 0.15f, -1)) })
            {
                VrmFixtures.Frame(cam, rig, dir);
                var tex = VrmFixtures.Grab(cam, rt);
                Assert.AreEqual(0, VrmFixtures.Magenta(tex), $"{name}: error-shader pixels");
                Assert.Greater(VrmFixtures.NonBackground(tex, new Color32(124, 128, 137, 255)), 3840 * 2160 / 40, $"{name}: figure not rendered");
                VrmFixtures.SavePrivate(tex, "real_4k_" + name);
                Object.Destroy(tex);
            }
        }

        [UnityTest]
        public IEnumerator Real_SpringBonesSwingAndSettle()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Private, "private VRoid VRM");
            AvatarRig rig = null;
            yield return Load(bytes, "springs", VrmLoadOptions.Class, r => rig = r);
            rig.Pose = PoseKind.Stand;
            var joints = rig.GetComponentsInChildren<VRM10SpringBoneJoint>().Select(j => j.transform).ToArray();
            Assert.Greater(joints.Length, 50, "VRoid hair/skirt springs");
            rig.Teleport(new Vector3(20, 0, 0), Quaternion.identity);
            for (int i = 0; i < 30; i++) yield return null;
            Vector3[] Local() => joints.Select(j => rig.transform.InverseTransformPoint(j.position)).ToArray();
            var rest = Local();
            var cam = VrmFixtures.RenderCamera(960, 960, out var rt); _cleanup.Add(cam.gameObject); _cleanup.Add(rt);
            void Snap(string n) { if (VrmFixtures.OutDir == null) return; foreach (var (sfx, dir) in new[] { ("f", new Vector3(0.2f, 0.1f, 1)), ("s", new Vector3(1, 0.1f, 0.1f)) }) { VrmFixtures.Frame(cam, rig, dir); var t = VrmFixtures.Grab(cam, rt); VrmFixtures.SavePrivate(t, "springs_" + n + "_" + sfx); Object.Destroy(t); } }
            Snap("rest");
            // shake: move 1.2 m sideways in 0.25 s, then stop
            float t0 = Time.time;
            while (Time.time - t0 < 0.25f) { rig.transform.position = new Vector3(20 + 1.2f * (Time.time - t0) / 0.25f, 0, 0); yield return null; }
            float maxSwing = 0;
            for (int i = 0; i < 10; i++) { yield return null; var p = Local(); for (int k = 0; k < p.Length; k++) maxSwing = Mathf.Max(maxSwing, (p[k] - rest[k]).magnitude); }
            Assert.Greater(maxSwing, 0.01f, "spring bones react to motion");
            float t1 = Time.time; var last = Local(); float motion = float.MaxValue;
            while (Time.time - t1 < 4f)
            {
                yield return null;
                var p = Local();
                motion = 0;
                for (int k = 0; k < p.Length; k++) { Assert.IsFalse(float.IsNaN(p[k].x), "NaN joint"); motion = Mathf.Max(motion, (p[k] - last[k]).magnitude); }
                last = p;
                if (Time.time - t1 > 1f && motion < 0.0005f) break;
            }
            TestContext.WriteLine($"joints {joints.Length}, swing {maxSwing * 100:F1} cm, settled after {Time.time - t1:F2} s (max motion {motion * 1000:F2} mm/frame)");
            Assert.Less(motion, 0.0005f, "springs settle within 4 s");
            var drifts = Enumerable.Range(0, last.Length).Select(k => (last[k] - rest[k]).magnitude).OrderBy(x => x).ToArray();
            float drift = drifts[drifts.Length / 2], driftMax = drifts[drifts.Length - 1];
            var worst = Enumerable.Range(0, last.Length).OrderByDescending(k => (last[k] - rest[k]).magnitude).Take(5)
                .Select(k => $"{joints[k].name} {(last[k] - rest[k]).magnitude * 100:F0}cm");
            TestContext.WriteLine("largest change of rest shape: " + string.Join(", ", worst));
            Snap("after");
            TestContext.WriteLine($"rest-shape change: median {drift * 100:F1} cm, max {driftMax * 100:F1} cm");
            Assert.Less(drift, 0.02f, "springs return to their rest shape (median joint)");
            Assert.Less(driftMax, 0.2f, "no strand stays thrown away (a long strand may settle on the other side of a collider)");
        }

        [UnityTest]
        public IEnumerator Real_BlinkExpressionsAndLookAt()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Private, "private VRoid VRM");
            AvatarRig rig = null;
            yield return Load(bytes, "face", VrmLoadOptions.Class, r => rig = r);
            var faces = rig.GetComponentsInChildren<SkinnedMeshRenderer>().Where(s => s.sharedMesh != null && s.sharedMesh.blendShapeCount > 0).ToArray();
            Assert.IsNotEmpty(faces);
            float Morph() { float m = 0; foreach (var f in faces) for (int i = 0; i < f.sharedMesh.blendShapeCount; i++) m = Mathf.Max(m, f.GetBlendShapeWeight(i)); return m; }
            rig.Pose = PoseKind.Stand; rig.Smile = 0;
            yield return null; yield return null;
            // poser blinks on its own within ~5 s
            float t0 = Time.time, peak = 0;
            while (Time.time - t0 < 6f) { yield return null; peak = Mathf.Max(peak, Morph()); if (peak > 60) break; }
            Assert.Greater(peak, 60f, "blink drives the face morphs");
            rig.Smile = 1f;
            for (int i = 0; i < 3; i++) yield return null;
            Assert.AreEqual(1f, rig.Vrm.Instance.Runtime.Expression.GetWeight(ExpressionKey.Happy), 1e-3);
            Assert.Greater(Morph(), 60f, "happy expression drives the morphs");
            rig.Smile = 0;
            // look-at (this model: bone type) — eyes follow a target left vs right
            rig.Vrm.Instance.TryGetBoneTransform(HumanBodyBones.LeftEye, out var eye);   // the skinned skeleton, not the control rig
            Assert.IsNotNull(eye, "VRoid has eye bones");
            var target = new GameObject("Target").transform; _cleanup.Add(target.gameObject);
            rig.LookTarget = target;
            var head = rig.Head.position;
            target.position = head + rig.transform.forward * 2f + rig.transform.right * 1.2f;
            for (int i = 0; i < 3; i++) yield return null;
            var q1 = eye.localRotation;
            target.position = head + rig.transform.forward * 2f - rig.transform.right * 1.2f;
            for (int i = 0; i < 3; i++) yield return null;
            float ang = Quaternion.Angle(q1, eye.localRotation);
            TestContext.WriteLine($"blink peak {peak:F0}, eye yaw swing {ang:F1}°");
            Assert.Greater(ang, 4f, "eyes follow the look-at target");
        }

        [UnityTest]
        public IEnumerator Real_ClassBudgetReducesTexturesAndStillRenders()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Private, "private VRoid VRM");
            AvatarRig rig = null;
            yield return Load(bytes, "budget", VrmLoadOptions.Class, r => rig = r);
            var a = rig.Vrm;
            TestContext.WriteLine($"textures {a.TextureBytesBefore / 1048576f:F1} MB → {a.TextureBytesAfter / 1048576f:F1} MB");
            foreach (var t in a.Gltf.Textures) if (t != null) TestContext.WriteLine($"  {t.name} {t.width}x{t.height} {t.graphicsFormat} {VrmAvatar.GpuBytes(t) / 1048576f:F2} MB readable={t.isReadable}");
            Assert.Less(a.TextureBytesAfter, a.TextureBytesBefore / 4, "class budget: at least 4× smaller textures");
            foreach (var t in a.Gltf.Textures) if (t != null) Assert.LessOrEqual(Mathf.Max(t.width, t.height), 1024, t.name);
            foreach (var m in a.Gltf.Meshes) Assert.IsFalse(m.isReadable, $"{m.name}: CPU copy released");
            yield return null; yield return null;
            var cam = VrmFixtures.RenderCamera(1920, 1080, out var rt);
            _cleanup.Add(cam.gameObject); _cleanup.Add(rt);
            VrmFixtures.Frame(cam, rig, new Vector3(0.2f, 0.1f, 1));
            var tex = VrmFixtures.Grab(cam, rt);
            Assert.AreEqual(0, VrmFixtures.Magenta(tex));
            Assert.Greater(VrmFixtures.NonBackground(tex, new Color32(124, 128, 137, 255)), 1920 * 1080 / 40);
            VrmFixtures.SavePrivate(tex, "real_class_budget");
            Object.Destroy(tex);
        }

        [UnityTest]
        public IEnumerator Real_DestroyReleasesEverything()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Private, "private VRoid VRM");
            AvatarRig rig = null;
            yield return Load(bytes, "leak", VrmLoadOptions.Class, r => rig = r);
            var res = rig.Vrm.Gltf.Textures.Cast<Object>().Concat(rig.Vrm.Gltf.Meshes).Concat(rig.Vrm.Gltf.Materials).Where(x => x != null).ToList();
            Assert.Greater(res.Count, 10);
            Object.Destroy(rig.gameObject);
            yield return null; yield return null;
            Assert.AreEqual(0, res.Count(x => x != null), "textures, meshes and materials are destroyed with the avatar (24-hour operation)");
        }

        [UnityTest]
        public IEnumerator Vrm0x_IsMigratedFacesForwardAndRenders()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Sample0, "VRM 0.x fixture");
            AvatarRig rig = null;
            yield return Load(bytes, "vrm0", VrmLoadOptions.Class, r => rig = r);
            Assert.IsTrue(rig.Vrm.Vrm0x, "loaded through the 0.x migration");
            Assert.AreEqual("everyone", (string)rig.Vrm.Meta["avatar_permission"], "0.x meta migrated");
            rig.Vrm.Instance.TryGetBoneTransform(HumanBodyBones.LeftFoot, out var foot);
            rig.Vrm.Instance.TryGetBoneTransform(HumanBodyBones.LeftToes, out var toes);
            rig.Vrm.Instance.TryGetBoneTransform(HumanBodyBones.LeftUpperArm, out var arm);
            Assert.Greater(rig.transform.InverseTransformPoint(toes.position).z, rig.transform.InverseTransformPoint(foot.position).z, "faces +Z like 1.0");
            Assert.Less(rig.transform.InverseTransformPoint(arm.position).x, 0f, "left arm on -X");
            yield return null; yield return null;
            var cam = VrmFixtures.RenderCamera(1280, 720, out var rt);
            _cleanup.Add(cam.gameObject); _cleanup.Add(rt);
            VrmFixtures.Frame(cam, rig, new Vector3(0.2f, 0.1f, 1));
            var tex = VrmFixtures.Grab(cam, rt);
            Assert.AreEqual(0, VrmFixtures.Magenta(tex));
            Assert.Greater(VrmFixtures.NonBackground(tex, new Color32(124, 128, 137, 255)), 1280 * 720 / 40);
            VrmFixtures.SavePrivate(tex, "vrm0x_fixture");
            Object.Destroy(tex);
        }

        [UnityTest]
        public IEnumerator Real_SpringLodReactivationStartsSettled()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Private, "private VRoid VRM");
            AvatarRig rig = null;
            yield return Load(bytes, "lod", VrmLoadOptions.Class, r => rig = r);
            rig.Pose = PoseKind.Kneel; rig.HeadUp = 0;
            rig.Teleport(new Vector3(60, 0, 0), Quaternion.identity);
            for (int i = 0; i < 10; i++) yield return null;
            var joints = rig.GetComponentsInChildren<VRM10SpringBoneJoint>().Select(j => j.transform).ToArray();
            Vector3[] Local() => joints.Select(j => rig.transform.InverseTransformPoint(j.position)).ToArray();
            var settled = Local();
            rig.Vrm.SetSpringsActive(false);
            for (int i = 0; i < 5; i++) yield return null;
            rig.Vrm.SetSpringsActive(true);
            yield return null; yield return null;
            var after = Local();
            var d = Enumerable.Range(0, after.Length).Select(k => (after[k] - settled[k]).magnitude).OrderBy(x => x).ToArray();
            var cam = VrmFixtures.RenderCamera(960, 960, out var rt); _cleanup.Add(cam.gameObject); _cleanup.Add(rt);
            VrmFixtures.Frame(cam, rig, new Vector3(1, 0.2f, 0.4f)); var t = VrmFixtures.Grab(cam, rt); VrmFixtures.SavePrivate(t, "spring_lod_reactivated"); Object.Destroy(t);
            TestContext.WriteLine($"after re-activation: median {d[d.Length / 2] * 100:F1} cm, max {d[d.Length - 1] * 100:F1} cm");
            Assert.Less(d[d.Length / 2], 0.02f, "re-activated springs start from the settled shape");
            Assert.Less(d[d.Length - 1], 0.15f, "no strand jumps when the camera comes to an avatar");
            // re-activated springs simulate again: a quick shove swings the hair
            var before = Local();
            float t0 = Time.time;
            while (Time.time - t0 < 0.2f) { rig.transform.position += Vector3.right * 0.08f; yield return null; }
            for (int i = 0; i < 4; i++) yield return null;
            var shoved = Local();
            float swing = Enumerable.Range(0, shoved.Length).Max(k => (shoved[k] - before[k]).magnitude);
            TestContext.WriteLine($"swing after re-activation: {swing * 100:F1} cm");
            Assert.Greater(swing, 0.01f, "re-activated springs simulate");
            rig.Teleport(new Vector3(60, 0, 0), Quaternion.identity);
            for (int i = 0; i < 10; i++) yield return null;
            settled = Local();
            // a frozen avatar teleported elsewhere (loading place → kneeling row) starts settled there, not flung
            rig.Vrm.SetSpringsActive(false);
            for (int i = 0; i < 3; i++) yield return null;
            rig.Teleport(new Vector3(75, 0, 9), Quaternion.Euler(0, 40, 0));
            for (int i = 0; i < 3; i++) yield return null;
            var moved = Local();
            var d2 = Enumerable.Range(0, moved.Length).Select(k => (moved[k] - settled[k]).magnitude).OrderBy(x => x).ToArray();
            TestContext.WriteLine($"frozen + teleported: median {d2[d2.Length / 2] * 100:F1} cm, max {d2[d2.Length - 1] * 100:F1} cm");
            VrmFixtures.Frame(cam, rig, rig.transform.rotation * new Vector3(1, 0.2f, 0.4f)); t = VrmFixtures.Grab(cam, rt); VrmFixtures.SavePrivate(t, "spring_lod_teleported"); Object.Destroy(t);
            Assert.Less(d2[d2.Length / 2], 0.02f, "teleported frozen avatar starts from its settled shape");
            Assert.Less(d2[d2.Length - 1], 0.15f, "no strand flung by the teleport");
        }

        [Test]
        public void Png_DpiChunkRoundTrip()
        {
            var t = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var png = Png.WithDpi(t.EncodeToPNG(), 300);
            Object.DestroyImmediate(t);
            Assert.AreEqual(300, Png.ReadDpi(png));
            Assert.AreEqual(300, Png.ReadDpi(Png.WithDpi(png, 300)), "re-stamping replaces the chunk");
            var back = new Texture2D(2, 2);
            Assert.IsTrue(back.LoadImage(png), "still a valid PNG");
            Assert.AreEqual(4, back.width);
            Object.DestroyImmediate(back);
        }
    }
}
