using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using Tensei.Cabinet.App;
using Tensei.Cabinet.Protocol;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace Tensei.Cinematics
{
    /// <summary>
    /// <c>--tensei-bake-avatars &lt;in&gt; &lt;out&gt;</c> (50-unity-client §8, REQ-0014): for every student renders
    /// <c>faces/&lt;id&gt;.png</c> (256×256, roster face) and the piece side art
    /// <c>art/&lt;id&gt;/{front,right,back,left}.png</c> (354×1181 px = 30×100 mm at 300 dpi, pHYs chunk, transparent
    /// background, spec 5.4) plus <c>manifest.json</c> (format <c>tensei-piece-art/1</c>).
    /// Framing is the same for every model: the figure (posed, springs settled, measured from the skinned vertices, hair
    /// and accessories included) stands on a baseline 3 % above the bottom and fills the height up to a 3 % top margin;
    /// if a side view is too wide, all four sides shrink together, so a piece's four panels always share one scale.
    /// &lt;in&gt; = a roster JSON ({"units":[{"id","display_name","marker_id"}]}); VRMs are taken from
    /// &lt;dir of in&gt;/avatars/&lt;id&gt;.vrm when present, otherwise the generated stand-in is baked.
    /// </summary>
    public static class AvatarBake
    {
        public const int ArtW = 354, ArtH = 1181, Face = 256, Dpi = 300;
        public const float Margin = 0.03f;
        public static readonly (string name, float yaw)[] Sides = { ("front", 0f), ("right", 90f), ("back", 180f), ("left", 270f) };

        /// <summary>Bake options (REQ-0018 prism mode; defaults = the REQ-0014 piece-art bake).</summary>
        public sealed class Options
        {
            public int ArtDpi = Dpi;         // wall art resolution
            public int Supersample = 1;      // render at n x and let the pipeline downscale (anti-aliased edges)
            public bool CameraLight;         // the key light turns with the camera: all four walls lit alike
            public bool Frozen;              // no breathing / blink / swing: deterministic renders
            public int W => Mathf.RoundToInt(30f / 25.4f * ArtDpi) * Supersample;
            public int H => Mathf.RoundToInt(100f / 25.4f * ArtDpi) * Supersample;

            public static Options From(JToken o)
            {
                var r = new Options();
                if (o is JObject j && (string)j["mode"] == "prism")
                {
                    r.ArtDpi = (int?)j["dpi"] ?? Dpi; r.Supersample = Mathf.Clamp((int?)j["supersample"] ?? 2, 1, 4);
                    r.CameraLight = ((string)j["light"] ?? "camera") == "camera"; r.Frozen = true;
                }
                return r;
            }
        }

        public sealed class Rig
        {
            public Camera Cam; public Transform Stage; public Light Key;
            public static readonly Quaternion KeyRot = Quaternion.Euler(35, -25, 0);
            /// <summary>Prism mode: key light from above and in front of the camera, slightly to one side (the
            /// world-fixed KeyRot shines from behind the avatar in the front view).</summary>
            public static readonly Quaternion KeyCam = Quaternion.Euler(35, 160, 0);
            public static Rig Create(Vector3 at)
            {
                var stage = new GameObject("BakeStage").transform;
                stage.position = at;
                var camGo = new GameObject("BakeCamera");
                camGo.transform.SetParent(stage, false);
                var cam = camGo.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0, 0, 0, 0);
                cam.orthographic = true; cam.enabled = false; cam.allowHDR = false; cam.nearClipPlane = 0.05f; cam.farClipPlane = 20f;
                var cd = cam.GetUniversalAdditionalCameraData(); cd.renderPostProcessing = false; cd.antialiasing = AntialiasingMode.None;
                var key = new GameObject("Key").AddComponent<Light>();
                key.transform.SetParent(stage, false); key.type = LightType.Directional; key.intensity = 1.2f; key.color = new Color(1f, 0.93f, 0.84f);
                key.transform.rotation = KeyRot;
                RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.55f, 0.55f, 0.62f);
                return new Rig { Cam = cam, Stage = stage, Key = key };
            }
        }

        public static IEnumerator Run(string input, string outDir, Transform host)
        {
            Debug.Log($"[tensei] bake avatars {input} → {outDir}");
            var roster = Json.Parse(File.ReadAllText(input));
            var opt = Options.From(roster["options"]);
            string vrmDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(input)), "avatars");
            Directory.CreateDirectory(Path.Combine(outDir, "faces"));
            var rig0 = Rig.Create(new Vector3(0, -200, 0));
            var units = (JArray)roster["units"] ?? new JArray();
            var ids = new List<string>(); foreach (JObject u in units) ids.Add((string)u["id"]); ids.Sort(string.CompareOrdinal);
            var manifest = new JArray();
            foreach (JObject u in units)
            {
                string id = (string)u["id"], name = (string)u["display_name"] ?? id;
                AvatarRig rig = null;
                string vp = (string)u["vrm"] ?? Path.Combine(vrmDir, id + ".vrm");   // REQ-0018: explicit path per unit
                if (File.Exists(vp))
                {
                    var t = AvatarFactory.LoadVrm(File.ReadAllBytes(vp), id, name, rig0.Stage, VrmLoadOptions.Full);
                    while (!t.IsCompleted) yield return null;
                    if (t.Exception == null) rig = t.Result; else Debug.LogWarning($"[tensei] bake: VRM {id} unusable: {t.Exception.GetBaseException().Message}");
                }
                if (rig == null) rig = AvatarFactory.StandIn(id, name, (int?)u["slot"] ?? ids.IndexOf(id), rig0.Stage);
                if (u["pose"] != null || opt.Frozen) rig.Spec = PoseSpec.Parse(u["pose"]);
                JObject entry = null;
                yield return BakeOne(rig0, rig, outDir, e => entry = e, opt);
                entry["marker_id"] = u["marker_id"]; entry["display_name"] = name;
                manifest.Add(entry);
                Object.Destroy(rig.gameObject);
                yield return null;
            }
            File.WriteAllText(Path.Combine(outDir, "manifest.json"), new JObject
            {
                ["format"] = "tensei-piece-art/1", ["dpi"] = opt.ArtDpi, ["supersample"] = opt.Supersample, ["side_px"] = new JArray(opt.W, opt.H), ["side_mm"] = new JArray(30, 100),
                ["light"] = opt.CameraLight ? "camera" : "world", ["frozen"] = opt.Frozen,
                ["face_px"] = Face, ["background"] = "transparent", ["panel_order_around_piece"] = new JArray("front", "right", "back", "left"),
                ["framing"] = $"feet on a baseline {Margin * 100:F0}% above the bottom, top margin {Margin * 100:F0}%, one scale for all four sides",
                ["note"] = "front = the side the piece faces (marker bottom edge, vision-interface §1.2)", ["students"] = manifest,
            }.ToString());
            Debug.Log($"[tensei] baked {manifest.Count} avatars");
            HeadlessExit.Request(0, 1);
        }

        /// <summary>Poses <paramref name="rig"/> standing, lets the springs settle, renders the four sides and the
        /// face into <paramref name="outDir"/> and reports the manifest entry (with framing numbers for the tests).</summary>
        public static IEnumerator BakeOne(Rig r, AvatarRig rig, string outDir, Action<JObject> done, Options opt = null)
        {
            if (opt == null) opt = new Options();
            int artW = opt.W, artH = opt.H;
            string id = rig.StudentId;
            rig.transform.SetParent(r.Stage, false);
            rig.transform.localPosition = Vector3.zero; rig.transform.localRotation = Quaternion.identity;
            rig.Pose = PoseKind.Stand; rig.HeadUp = 1f; rig.Breath = 0f; rig.ArmDown = 80f;   // arms closer: the 3 cm panel is narrow
            rig.Frozen = opt.Frozen;
            if (rig.Vrm != null) rig.Vrm.ResetSprings();
            float t0 = Time.realtimeSinceStartup;
            int frames = 0;
            while (frames < 8 || (rig.Vrm != null && Time.realtimeSinceStartup - t0 < 1.5f)) { frames++; yield return null; }   // springs settle
            var pts = Vertices(rig.gameObject);
            var root = rig.transform;
            float floor = root.position.y;
            float top = float.MinValue;
            foreach (var p in pts) top = Mathf.Max(top, p.y);
            float figH = Mathf.Max(0.1f, top - floor);
            // one scale for all sides: the height fit, unless a side view is too wide
            float availH = artH * (1 - 2 * Margin), availW = artW * (1 - 2 * Margin);
            float pxPerM = availH / figH, fitH = pxPerM;
            var centers = new float[4];
            for (int s = 0; s < 4; s++)
            {
                var right = Quaternion.Euler(0, Sides[s].yaw, 0) * root.rotation * Vector3.left;   // camera right in world
                float lo = float.MaxValue, hi = float.MinValue;
                foreach (var p in pts) { float x = Vector3.Dot(p - root.position, right); lo = Mathf.Min(lo, x); hi = Mathf.Max(hi, x); }
                centers[s] = (lo + hi) * 0.5f;
                pxPerM = Mathf.Min(pxPerM, availW / Mathf.Max(0.01f, hi - lo));
            }
            bool widthLimited = pxPerM < fitH - 1e-3f;
            float orthoHalf = artH * 0.5f / pxPerM;                          // metres, vertical half extent
            float camY = floor - Margin * artH / pxPerM + orthoHalf;         // baseline at Margin of the panel height
            string artDir = Path.Combine(outDir, "art", id);
            Directory.CreateDirectory(artDir);
            Directory.CreateDirectory(Path.Combine(outDir, "faces"));
            for (int s = 0; s < 4; s++)
            {
                var dir = Quaternion.Euler(0, Sides[s].yaw, 0) * root.rotation * Vector3.forward;   // from the avatar towards the camera
                var right = Quaternion.Euler(0, Sides[s].yaw, 0) * root.rotation * Vector3.left;      // camera right in world
                var c = new Vector3(root.position.x, camY, root.position.z) + right * centers[s];
                r.Cam.transform.position = c + dir * 6f;
                r.Cam.transform.rotation = Quaternion.LookRotation(-dir);
                r.Cam.orthographicSize = orthoHalf;
                if (r.Key != null)   // camera light: the same key light relative to every view (else world-fixed)
                    r.Key.transform.rotation = opt.CameraLight ? Quaternion.Euler(0, Sides[s].yaw, 0) * root.rotation * Rig.KeyCam : Rig.KeyRot;
                Save(r.Cam, artW, artH, Path.Combine(artDir, Sides[s].name + ".png"), opt.ArtDpi * opt.Supersample);
            }
            // face: head close-up, 3/4 view, framed from the head joint to the top of the head
            float headY = rig.Head.position.y;
            float topHead = Mathf.Max(headY + 0.12f * rig.Height / 1.6f, Mathf.Min(top, headY + 0.32f * rig.Height / 1.6f));
            var fc = new Vector3(rig.Head.position.x, headY + (topHead - headY) * 0.45f, rig.Head.position.z) + root.forward * 0.02f;
            var fd = Quaternion.Euler(0, 20, 0) * root.forward;
            r.Cam.transform.position = fc + fd * 4f;
            r.Cam.transform.rotation = Quaternion.LookRotation(-fd);
            r.Cam.orthographicSize = (topHead - headY) * 0.78f + 0.02f;
            if (r.Key != null) r.Key.transform.rotation = Rig.KeyRot;
            Save(r.Cam, Face, Face, Path.Combine(outDir, "faces", id + ".png"));
            var e = new JObject
            {
                ["id"] = id, ["source"] = rig.IsVrm ? "vrm" : "stand-in",
                ["face"] = $"faces/{id}.png",
                ["art"] = new JObject { ["front"] = $"art/{id}/front.png", ["right"] = $"art/{id}/right.png", ["back"] = $"art/{id}/back.png", ["left"] = $"art/{id}/left.png" },
                ["figure_height_m"] = Math.Round(figH, 3), ["px_per_m"] = Math.Round(pxPerM, 1),
                ["baseline_px"] = Mathf.RoundToInt(Margin * artH), ["figure_px"] = Mathf.RoundToInt(figH * pxPerM),
                ["fit"] = widthLimited ? "width" : "height", ["side_px"] = new JArray(artW, artH),
            };
            if (rig.Spec != null) e["pose"] = rig.Spec.ToJson();   // what was applied (the pipeline compares it)
            if (rig.Vrm != null)
            {
                var m = rig.Vrm.Meta;
                e["vrm"] = new JObject
                {
                    ["version"] = rig.Vrm.Vrm0x ? "0.x" : "1.0",
                    ["avatar_permission"] = m["avatar_permission"], ["commercial_usage"] = m["commercial_usage"],
                    ["credit_notation"] = m["credit_notation"], ["redistribution"] = m["redistribution"], ["modification"] = m["modification"],
                };
            }
            done(e);
        }

        /// <summary>World-space vertices of every visible renderer in the current (skinned, posed) state.</summary>
        public static List<Vector3> Vertices(GameObject go)
        {
            var pts = new List<Vector3>();
            var tmp = new Mesh();
            var buf = new List<Vector3>();
            foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                if (!smr.enabled || smr.sharedMesh == null) continue;
                if (!smr.sharedMesh.isReadable) { var b = smr.bounds; pts.Add(b.min); pts.Add(b.max); continue; }
                smr.BakeMesh(tmp, false);          // skinned, in the renderer's unscaled local frame (bone scales included)
                tmp.GetVertices(buf);
                var unscale = Matrix4x4.TRS(smr.transform.position, smr.transform.rotation, Vector3.one);
                foreach (var v in buf) pts.Add(unscale.MultiplyPoint3x4(v));
            }
            foreach (var mf in go.GetComponentsInChildren<MeshFilter>())
            {
                var mr = mf.GetComponent<MeshRenderer>();
                if (mr == null || !mr.enabled || mf.sharedMesh == null) continue;
                if (!mf.sharedMesh.isReadable) { var b = mr.bounds; pts.Add(b.min); pts.Add(b.max); continue; }
                mf.sharedMesh.GetVertices(buf);
                var m = mf.transform.localToWorldMatrix;
                foreach (var v in buf) pts.Add(m.MultiplyPoint3x4(v));
            }
            Object.Destroy(tmp);
            return pts;
        }

        public static void Save(Camera cam, int w, int h, string path, int dpi = Dpi)
        {
            var rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            cam.aspect = w / (float)h;
            cam.targetTexture = rt;
            cam.Render();
            var prev = RenderTexture.active; RenderTexture.active = rt;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0, false); tex.Apply(false);
            RenderTexture.active = prev; cam.targetTexture = null; RenderTexture.ReleaseTemporary(rt);
            File.WriteAllBytes(path, Png.WithDpi(tex.EncodeToPNG(), dpi));
            Object.Destroy(tex);
        }
    }

    /// <summary>PNG helpers: physical resolution (pHYs) so that print tools place 354×1181 px at exactly 30×100 mm.</summary>
    public static class Png
    {
        static uint[] _crc;

        static uint Crc(byte[] b, int off, int len)
        {
            if (_crc == null)
            {
                _crc = new uint[256];
                for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; _crc[n] = c; }
            }
            uint x = 0xFFFFFFFFu;
            for (int i = off; i < off + len; i++) x = _crc[(x ^ b[i]) & 0xFF] ^ (x >> 8);
            return x ^ 0xFFFFFFFFu;
        }

        static void Be(byte[] b, int off, uint v) { b[off] = (byte)(v >> 24); b[off + 1] = (byte)(v >> 16); b[off + 2] = (byte)(v >> 8); b[off + 3] = (byte)v; }

        /// <summary>Inserts (or replaces) a pHYs chunk right after IHDR.</summary>
        public static byte[] WithDpi(byte[] png, int dpi)
        {
            const int ihdrEnd = 8 + 8 + 13 + 4;                    // signature + IHDR (len, type, 13 data, crc)
            if (png == null || png.Length < ihdrEnd || png[12] != 'I' || png[13] != 'H') return png;
            uint ppm = (uint)Mathf.RoundToInt(dpi / 0.0254f);
            var chunk = new byte[4 + 4 + 9 + 4];
            Be(chunk, 0, 9);
            chunk[4] = (byte)'p'; chunk[5] = (byte)'H'; chunk[6] = (byte)'Y'; chunk[7] = (byte)'s';
            Be(chunk, 8, ppm); Be(chunk, 12, ppm); chunk[16] = 1;    // unit: metre
            Be(chunk, 17, Crc(chunk, 4, 13));
            var outp = new List<byte>(png.Length + chunk.Length);
            for (int i = 0; i < ihdrEnd; i++) outp.Add(png[i]);
            outp.AddRange(chunk);
            int pos = ihdrEnd;
            while (pos + 8 <= png.Length)
            {
                int len = (png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3];
                bool phys = png[pos + 4] == 'p' && png[pos + 5] == 'H' && png[pos + 6] == 'Y' && png[pos + 7] == 's';
                int total = 12 + len;
                if (!phys) for (int i = pos; i < pos + total && i < png.Length; i++) outp.Add(png[i]);
                pos += total;
            }
            return outp.ToArray();
        }

        /// <summary>Reads the pHYs resolution in dpi (0 when absent).</summary>
        public static int ReadDpi(byte[] png)
        {
            int pos = 8;
            while (pos + 8 <= png.Length)
            {
                int len = (png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3];
                if (png[pos + 4] == 'p' && png[pos + 5] == 'H' && png[pos + 6] == 'Y' && png[pos + 7] == 's' && png[pos + 16] == 1)
                {
                    uint ppm = (uint)((png[pos + 8] << 24) | (png[pos + 9] << 16) | (png[pos + 10] << 8) | png[pos + 11]);
                    return Mathf.RoundToInt(ppm * 0.0254f);
                }
                pos += 12 + len;
            }
            return 0;
        }
    }
}
