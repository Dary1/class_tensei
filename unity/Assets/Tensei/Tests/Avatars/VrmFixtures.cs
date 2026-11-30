using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Tensei.Cinematics;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace Tensei.Avatars.Tests
{
    /// <summary>
    /// Test inputs (REQ-0014). The real VRoid avatar is private and never in the repo: tests take it from
    /// <c>TENSEI_PRIVATE_VRM</c> and are skipped (Ignore) without it. <c>TENSEI_SAMPLE_VRM</c> is a freely licensed VRM 1.0
    /// sample (VRM Consortium "Seed-san"). Renders are written only when <c>TENSEI_PRIVATE_OUT</c> is set (a local,
    /// non-published directory).
    /// </summary>
    public static class VrmFixtures
    {
        public static string Private => Env("TENSEI_PRIVATE_VRM");
        public static string Sample => Env("TENSEI_SAMPLE_VRM");
        /// <summary>A VRM 0.x file made from the sample by tools/avatars/make_vrm0_fixture.py (UniVRM migration path).</summary>
        public static string Sample0 => Env("TENSEI_SAMPLE_VRM0");
        public static string OutDir
        {
            get { var d = Environment.GetEnvironmentVariable("TENSEI_PRIVATE_OUT"); if (!string.IsNullOrEmpty(d)) Directory.CreateDirectory(d); return d; }
        }

        static string Env(string k) { var p = Environment.GetEnvironmentVariable(k); return !string.IsNullOrEmpty(p) && File.Exists(p) ? p : null; }

        public static byte[] Require(string path, string what)
        {
            if (path == null) Assert.Ignore($"{what} not available (set the environment variable; private assets are not in the repo)");
            return File.ReadAllBytes(path);
        }

        public static IEnumerator Await<T>(Task<T> t, Action<T> done, float timeout = 120f)
        {
            float t0 = Time.realtimeSinceStartup;
            while (!t.IsCompleted)
            {
                if (Time.realtimeSinceStartup - t0 > timeout) Assert.Fail("timeout");
                yield return null;
            }
            if (t.Exception != null) throw t.Exception.GetBaseException();
            done(t.Result);
        }

        // ---------------------------------------------------------------- GLB helpers (variants without new assets)

        public static (JObject json, byte[] bin) ReadGlb(byte[] glb)
        {
            if (glb.Length < 20 || Encoding.ASCII.GetString(glb, 0, 4) != "glTF") throw new InvalidDataException("not a GLB");
            int jl = BitConverter.ToInt32(glb, 12);
            var json = JObject.Parse(Encoding.UTF8.GetString(glb, 20, jl));
            int p = 20 + jl;
            byte[] bin = null;
            if (p + 8 <= glb.Length)
            {
                int bl = BitConverter.ToInt32(glb, p);
                bin = new byte[bl];
                Buffer.BlockCopy(glb, p + 8, bin, 0, bl);
            }
            return (json, bin);
        }

        public static byte[] WriteGlb(JObject json, byte[] bin)
        {
            var j = Encoding.UTF8.GetBytes(json.ToString(Newtonsoft.Json.Formatting.None));
            int jp = (j.Length + 3) & ~3, bp = bin == null ? 0 : (bin.Length + 3) & ~3;
            int total = 12 + 8 + jp + (bin == null ? 0 : 8 + bp);
            var o = new byte[total];
            Encoding.ASCII.GetBytes("glTF").CopyTo(o, 0);
            BitConverter.GetBytes(2).CopyTo(o, 4); BitConverter.GetBytes(total).CopyTo(o, 8);
            BitConverter.GetBytes(jp).CopyTo(o, 12); Encoding.ASCII.GetBytes("JSON").CopyTo(o, 16);
            j.CopyTo(o, 20);
            for (int i = j.Length; i < jp; i++) o[20 + i] = 0x20;
            if (bin != null)
            {
                int p = 20 + jp;
                BitConverter.GetBytes(bp).CopyTo(o, p); o[p + 4] = (byte)'B'; o[p + 5] = (byte)'I'; o[p + 6] = (byte)'N'; o[p + 7] = 0;
                bin.CopyTo(o, p + 8);
            }
            return o;
        }

        /// <summary>A proportion variant of a VRM 1.0 file: the translation of each listed humanoid bone (= the
        /// length of its parent segment) is multiplied. Skinning stretches the mesh with it — a body with longer legs,
        /// shorter arms, a longer torso, … without any new asset.</summary>
        public static byte[] Stretch(byte[] glb, IDictionary<string, float> boneScale)
        {
            var (json, bin) = ReadGlb(glb);
            var hb = (JObject)json["extensions"]["VRMC_vrm"]["humanoid"]["humanBones"];
            var nodes = (JArray)json["nodes"];
            // parent map, to measure the foot height before/after (VRoid exports rest rotations as identity)
            var parent = new Dictionary<int, int>();
            for (int i = 0; i < nodes.Count; i++) foreach (var c in (JArray)nodes[i]["children"] ?? new JArray()) parent[(int)c] = i;
            float FootY(string bone)
            {
                int n = (int)hb[bone]["node"]; float y = 0;
                while (true) { if (nodes[n]["translation"] is JArray t) y += (float)t[1]; if (!parent.TryGetValue(n, out n)) break; }
                return y;
            }
            float before = FootY("leftFoot");
            foreach (var kv in boneScale)
            {
                if (!(hb[kv.Key] is JObject b)) continue;
                var n = (JObject)nodes[(int)b["node"]];
                if (n["translation"] is JArray t) for (int i = 0; i < 3; i++) t[i] = (float)t[i] * kv.Value;
            }
            // a body with other leg lengths stands on the floor: move the hips so the feet keep their height
            float d = before - FootY("leftFoot");
            var hips = (JObject)nodes[(int)hb["hips"]["node"]];
            if (hips["translation"] is JArray ht) ht[1] = (float)ht[1] + d;
            return WriteGlb(json, bin);
        }

        public static readonly Dictionary<string, Dictionary<string, float>> Variants = new Dictionary<string, Dictionary<string, float>>
        {
            ["as-authored"] = new Dictionary<string, float>(),
            ["long-legs"] = new Dictionary<string, float> { ["leftLowerLeg"] = 1.22f, ["rightLowerLeg"] = 1.22f, ["leftFoot"] = 1.22f, ["rightFoot"] = 1.22f },
            ["short-legs-long-torso"] = new Dictionary<string, float> { ["leftLowerLeg"] = 0.82f, ["rightLowerLeg"] = 0.82f, ["leftFoot"] = 0.82f, ["rightFoot"] = 0.82f, ["chest"] = 1.25f, ["neck"] = 1.15f },
            ["short-arms"] = new Dictionary<string, float> { ["leftLowerArm"] = 0.82f, ["rightLowerArm"] = 0.82f, ["leftHand"] = 0.82f, ["rightHand"] = 0.82f },
        };

        // ---------------------------------------------------------------- rendering

        public static Camera RenderCamera(int w, int h, out RenderTexture rt)
        {
            var go = new GameObject("TestCam");
            var cam = go.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.2f, 0.22f, 0.26f, 1);
            cam.fieldOfView = 30; cam.nearClipPlane = 0.05f; cam.farClipPlane = 50; cam.enabled = false;
            cam.GetUniversalAdditionalCameraData().renderPostProcessing = false;
            rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            cam.targetTexture = rt;
            if (Object.FindAnyObjectByType<Light>() == null)
            {
                var l = new GameObject("TestKey").AddComponent<Light>();
                l.type = LightType.Directional; l.intensity = 1.1f; l.transform.rotation = Quaternion.Euler(35, -150, 0);
                RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat; RenderSettings.ambientLight = new Color(0.5f, 0.5f, 0.55f);
            }
            return cam;
        }

        public static Texture2D Grab(Camera cam, RenderTexture rt)
        {
            cam.Render();
            var prev = RenderTexture.active; RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false); tex.Apply(false);
            RenderTexture.active = prev;
            return tex;
        }

        public static void Frame(Camera cam, AvatarRig rig, Vector3 dir, float fill = 1.15f)
        {
            float h = rig.Height;
            var c = rig.transform.position + Vector3.up * h * 0.5f;
            float dist = h * fill / (2f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad));
            cam.transform.position = c + dir.normalized * dist;
            cam.transform.rotation = Quaternion.LookRotation(-dir);
        }

        public static void SavePrivate(Texture2D tex, string name)
        {
            var d = OutDir;
            if (d == null) return;
            File.WriteAllBytes(Path.Combine(d, name + ".png"), tex.EncodeToPNG());
        }

        /// <summary>Pixels that look like Unity's error shader (magenta) — a missing/unsupported MToon variant.</summary>
        public static int Magenta(Texture2D t)
        {
            int n = 0;
            foreach (var c in t.GetPixels32()) if (c.r > 230 && c.g < 30 && c.b > 230) n++;
            return n;
        }

        public static int NonBackground(Texture2D t, Color32 bg)
        {
            int n = 0;
            foreach (var c in t.GetPixels32()) if (Mathf.Abs(c.r - bg.r) + Mathf.Abs(c.g - bg.g) + Mathf.Abs(c.b - bg.b) > 12) n++;
            return n;
        }
    }
}
