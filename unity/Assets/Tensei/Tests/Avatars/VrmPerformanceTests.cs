using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Tensei.Cinematics;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Tensei.Avatars.Tests
{
    /// <summary>Suite <c>vrm-performance</c> (dev-machine part, REQ-0014 scope 4): 25 real VRMs under the class budget,
    /// kneeling in rows like the opening, rendered at 3840×2160; frame time with each cost factor switched off in turn
    /// (spring bones, outlines, shadows) so the reduction policy targets the real cost. The cabinet numbers come from
    /// the Linux player on the server GPU (perf runs), this attributes them.</summary>
    [Category("vrm_performance")]
    public sealed class VrmPerformanceTests
    {
        [UnityTest]
        public IEnumerator Class25_CostFactors()
        {
            var bytes = VrmFixtures.Require(VrmFixtures.Private, "private VRoid VRM");
            const int N = 25;
            var rigs = new List<AvatarRig>();
            var root = new GameObject("Perf25");
            var load = Stopwatch.StartNew();
            for (int i = 0; i < N; i++)
            {
                AvatarRig r = null;
                yield return VrmFixtures.Await(AvatarFactory.LoadVrm(bytes, "s" + i, "s" + i, root.transform, VrmLoadOptions.Class), x => r = x);
                r.Pose = PoseKind.Kneel; r.HeadUp = 0;
                r.Teleport(new Vector3((i % 5 - 2) * 1.3f, 0, (i / 5) * 1.35f), Quaternion.identity);
                rigs.Add(r);
            }
            double loadS = load.Elapsed.TotalSeconds;
            long tex = rigs.Sum(r => r.Vrm.TextureBytesAfter);
            var cam = VrmFixtures.RenderCamera(3840, 2160, out var rt);
            cam.GetUniversalAdditionalCameraData().renderShadows = true;
            var key = Object.FindAnyObjectByType<Light>(); key.shadows = LightShadows.Soft;
            cam.transform.position = new Vector3(0, 4.5f, -6f); cam.transform.LookAt(new Vector3(0, 0.6f, 3f)); cam.fieldOfView = 45;
            int vs = QualitySettings.vSyncCount, fps = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            var result = new JObject { ["avatars"] = N, ["load_s"] = System.Math.Round(loadS, 1), ["load_ms_per_avatar"] = System.Math.Round(loadS * 1000 / N),
                ["texture_mb"] = System.Math.Round(tex / 1048576.0, 1), ["gpu"] = SystemInfo.graphicsDeviceName };
            IEnumerator Measure(string name)
            {
                for (int i = 0; i < 20; i++) { cam.Render(); yield return null; }
                var ms = new List<float>();
                var sw = new Stopwatch();
                for (int i = 0; i < 90; i++)
                {
                    sw.Restart();
                    cam.Render();
                    yield return null;
                    ms.Add((float)sw.Elapsed.TotalMilliseconds);
                }
                ms.Sort();
                result[name] = new JObject { ["p50_ms"] = System.Math.Round(ms[ms.Count / 2], 2), ["p95_ms"] = System.Math.Round(ms[(int)(ms.Count * 0.95f)], 2) };
            }
            var mats = rigs.SelectMany(r => r.GetComponentsInChildren<Renderer>()).SelectMany(x => x.sharedMaterials).Where(m => m != null).Distinct().ToList();
            yield return Measure("all_on");
            SpringDriver.Enabled = false;
            yield return Measure("springs_off");
            SpringDriver.Enabled = true;
            SpringDriver.MaxActive = 6;
            for (int i = 0; i < 3; i++) yield return null;
            yield return Measure("springs_lod6");
            result["springs_lod6_active"] = SpringDriver.ActiveCount;
            SpringDriver.MaxActive = 0;
            foreach (var m in mats) m.SetShaderPassEnabled("MToonOutline", false);
            yield return Measure("outlines_off");
            foreach (var m in mats) m.SetShaderPassEnabled("MToonOutline", true);
            key.shadows = LightShadows.None;
            yield return Measure("shadows_off");
            key.shadows = LightShadows.Soft;
            foreach (var r in rigs) r.gameObject.SetActive(false);
            yield return Measure("no_avatars");
            QualitySettings.vSyncCount = vs; Application.targetFrameRate = fps;
            TestContext.WriteLine(result.ToString());
            if (VrmFixtures.OutDir != null) File.WriteAllText(Path.Combine(VrmFixtures.OutDir, "perf_factors_editor.json"), result.ToString());
            Object.Destroy(root); Object.Destroy(cam.gameObject); Object.Destroy(rt);
            Assert.Less(tex / 1048576.0, 1024, "class budget: 25 avatars' textures under 1 GB of VRAM");
            Assert.AreEqual(6, (int)result["springs_lod6_active"], "spring LOD keeps 6 avatars simulated");
            Assert.Less((double)result["springs_lod6"]["p50_ms"], (double)result["all_on"]["p50_ms"], "spring LOD saves frame time");
        }
    }
}
