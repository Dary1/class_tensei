using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UniGLTF;
using UniGLTF.SpringBoneJobs.Blittables;
using UniVRM10;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Debug = UnityEngine.Debug;

namespace Tensei.Cinematics
{
    /// <summary>Load-time budget for VRM avatars (REQ-0014 decision 6). The defaults keep everything (bake, single
    /// avatar); <see cref="Class"/> is the policy for a whole class on screen at 3840×2160.</summary>
    public sealed class VrmLoadOptions
    {
        public int MaxTextureSize;            // 0 = keep the authored size
        public bool Compress;                 // block-compress (DXT1/DXT5) and drop the CPU copy of textures
        public bool ReleaseMeshCpuCopies;     // UploadMeshData(markNoLongerReadable) — no BakeMesh afterwards
        public bool DropThumbnail = true;     // the meta thumbnail is never shown by the cabinet
        public static VrmLoadOptions Full => new VrmLoadOptions();
        public static VrmLoadOptions Class => new VrmLoadOptions { MaxTextureSize = 1024, Compress = true, ReleaseMeshCpuCopies = true };
    }

    /// <summary>
    /// A loaded VRM (1.0, or 0.x migrated by UniVRM) with the REQ-0014 runtime setup: normalized control rig for the
    /// poser, look-at / expressions / spring bones processed by UniVRM's own LateUpdate (execution order 11000, after
    /// our poser), first-person-only meshes hidden for the third-person cameras, texture budget applied, meta summary.
    /// </summary>
    public sealed class VrmAvatar : MonoBehaviour
    {
        public Vrm10Instance Instance { get; private set; }
        public RuntimeGltfInstance Gltf { get; private set; }
        public float AuthoredHeight { get; private set; }     // top of the mesh in the T-pose (m, authored scale)
        public float LoadMs { get; private set; }
        public long TextureBytesBefore { get; private set; }
        public long TextureBytesAfter { get; private set; }
        public int Triangles { get; private set; }
        public bool Vrm0x { get; private set; }
        public JObject Meta { get; private set; }             // licence summary (no thumbnail)
        public VrmPoser Poser { get; private set; }

        /// <summary>World gravity added to every spring joint (m/s² equivalent in UniVRM's gravityPower units).</summary>
        public const float ExtraGravity = 0.35f;

        public Transform Bone(HumanBodyBones b) => Instance.Runtime.ControlRig?.GetBoneTransform(b);

        public static async Task<VrmAvatar> Load(byte[] bytes, string name, VrmLoadOptions opt = null)
        {
            opt ??= VrmLoadOptions.Full;
            var sw = Stopwatch.StartNew();
            bool vrm0 = false;
            var inst = await Vrm10.LoadBytesAsync(bytes, canLoadVrm0X: true,
                controlRigGenerationOption: ControlRigGenerationOption.Generate, showMeshes: false,
                materialGenerator: new UrpVrm10MaterialDescriptorGenerator(),
                vrmMetaInformationCallback: (thumb, m10, m0) => vrm0 = m10 == null && m0 != null);
            if (inst == null) throw new InvalidOperationException("VRM として読み込めません");
            var go = inst.gameObject;
            go.name = name;
            var a = go.AddComponent<VrmAvatar>();
            a.Instance = inst;
            a.Gltf = go.GetComponent<RuntimeGltfInstance>();
            a.Vrm0x = vrm0;
            if (inst.Runtime.ControlRig == null) throw new InvalidOperationException("control rig missing");
            var anim = go.GetComponent<Animator>();
            if (anim != null) anim.enabled = false;               // the poser drives the control rig, no controller
            inst.UpdateType = Vrm10Instance.UpdateTypes.LateUpdate;
            inst.LookAtTargetType = VRM10ObjectLookAt.LookAtTargetTypes.SpecifiedTransform;
            // springs must follow runtime scaling (gate vanish, height normalisation)
            // + a mild world gravity: VRoid Studio exports hair springs with gravityPower 0, so a bowed head would make
            // long hair stick out forward like a plate (stiffness keeps the head-relative shape); real hair hangs down
            inst.Runtime.SpringBone.SetModelLevel(go.transform, new BlittableModelLevel(
                externalForce: new Unity.Mathematics.float3(0, -ExtraGravity, 0), supportsScalingAtRuntime: true));
            a.Meta = MetaSummary(inst);
            a.HideFirstPersonOnly();
            a.MeasureHeight();
            if (opt.DropThumbnail && inst.Vrm?.Meta?.Thumbnail != null)
            {
                var th = inst.Vrm.Meta.Thumbnail;
                inst.Vrm.Meta.Thumbnail = null;
                a.Gltf.ReplaceResource(th, MakeStub(th));
            }
            a.TextureBytesBefore = a.TextureBytes();
            if (opt.MaxTextureSize > 0 || opt.Compress) a.ReduceTextures(opt.MaxTextureSize, opt.Compress);
            a.TextureBytesAfter = a.TextureBytes();
            foreach (var smr in a.Gltf.SkinnedMeshRenderers)
            {
                if (smr.sharedMesh != null) a.Triangles += TriangleCount(smr.sharedMesh);
                // kneeling/sitting moves limbs outside the bind-pose bounds: inflate them once instead of recomputing
                // the bounds every frame (updateWhenOffscreen costs CPU per avatar per frame)
                smr.updateWhenOffscreen = false;
                var lb = smr.localBounds; lb.Expand(lb.size.magnitude * 0.6f); smr.localBounds = lb;
            }
            foreach (var mf in go.GetComponentsInChildren<MeshFilter>()) if (mf.sharedMesh != null) a.Triangles += TriangleCount(mf.sharedMesh);
            if (opt.ReleaseMeshCpuCopies)
                foreach (var m in a.Gltf.Meshes) if (m != null && m.isReadable) m.UploadMeshData(true);
            SpringDriver.Ensure();
            SpringDriver.Register(a);
            a.Poser = go.AddComponent<VrmPoser>();
            a.Poser.Init(a);
            a.Gltf.ShowMeshes();
            SpringDriver.RequestSettle();                         // springs start at rest in the first posed frame
            a.LoadMs = (float)sw.Elapsed.TotalMilliseconds;
            return a;
        }

        static Texture2D MakeStub(Texture2D like)
        {
            var t = new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = like.name + "_dropped" };
            t.SetPixel(0, 0, Color.clear); t.Apply(false, true);
            return t;
        }

        static int TriangleCount(Mesh m)
        {
            long n = 0;
            for (int i = 0; i < m.subMeshCount; i++) n += m.GetIndexCount(i);
            return (int)(n / 3);
        }

        /// <summary>VRM 1.0 firstPerson: "firstPersonOnly" meshes (e.g. a headless body) must not appear in our
        /// third-person shots; "auto"/"both"/"thirdPersonOnly" stay visible (we never set up a first-person view).</summary>
        void HideFirstPersonOnly()
        {
            var fp = Instance.Vrm?.FirstPerson;
            if (fp == null) return;
            foreach (var f in fp.Renderers)
                if (f.FirstPersonFlag == UniGLTF.Extensions.VRMC_vrm.FirstPersonType.firstPersonOnly)
                {
                    var r = f.GetRenderer(transform);
                    if (r != null) { r.enabled = false; Gltf.VisibleRenderers.Remove(r); }
                }
        }

        void MeasureHeight()
        {
            // T-pose right after load: mesh-space bounds of every renderer (bind pose) in avatar-root space
            float top = 0;
            foreach (var r in GetComponentsInChildren<Renderer>(true))
            {
                Mesh m = r is SkinnedMeshRenderer s ? s.sharedMesh : r.GetComponent<MeshFilter>()?.sharedMesh;
                if (m == null) continue;
                var b = m.bounds;
                for (int i = 0; i < 8; i++)
                {
                    var c = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) * 2 - 1, ((i >> 1) & 1) * 2 - 1, ((i >> 2) & 1) * 2 - 1));
                    top = Mathf.Max(top, transform.InverseTransformPoint(r.transform.TransformPoint(c)).y);
                }
            }
            var head = Instance.Runtime.ControlRig.GetBoneTransform(HumanBodyBones.Head);
            float headY = transform.InverseTransformPoint(head.position).y;
            // mesh top must be above the head joint; otherwise trust the head joint (+ a typical skull)
            AuthoredHeight = top > headY ? top : headY + 0.15f;
        }

        long TextureBytes()
        {
            long n = 0;
            foreach (var t in Gltf.Textures) if (t != null) n += GpuBytes(t);
            return n;
        }

        /// <summary>GPU size of a texture from its format and mip chain (the editor's profiler numbers include CPU copies
        /// and importer caches, so the budget is computed, not sampled).</summary>
        public static long GpuBytes(Texture t)
        {
            long n = 0;
            int w = t.width, h = t.height;
            for (int m = 0; m < Mathf.Max(1, t.mipmapCount); m++)
            {
                n += (long)GraphicsFormatUtility.ComputeMipmapSize(w, h, t.graphicsFormat);
                w = Mathf.Max(1, w / 2); h = Mathf.Max(1, h / 2);
            }
            return n;
        }

        /// <summary>Downscale to <paramref name="max"/> px (power-of-two halving keeps the aspect), optionally
        /// block-compress, drop the CPU copy, and swap the texture in every material of this avatar.</summary>
        void ReduceTextures(int max, bool compress)
        {
            var list = new List<Texture>(Gltf.Textures);
            foreach (var t0 in list)
            {
                if (!(t0 is Texture2D src)) continue;
                int w = src.width, h = src.height;
                while (max > 0 && Mathf.Max(w, h) > max) { w = Mathf.Max(1, w / 2); h = Mathf.Max(1, h / 2); }
                if (w == src.width && h == src.height && !compress) continue;
                if (w * h <= 64 * 64 && src.width * src.height <= 64 * 64) continue;   // tiny helpers (8×8 stubs)
                bool srgb = GraphicsFormatUtility.IsSRGBFormat(src.graphicsFormat);
                var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(src, rt);
                var prev = RenderTexture.active; RenderTexture.active = rt;
                var dst = new Texture2D(w, h, TextureFormat.RGBA32, src.mipmapCount > 1 || w > 64, !srgb)
                {
                    name = src.name, wrapModeU = src.wrapModeU, wrapModeV = src.wrapModeV, filterMode = src.filterMode, anisoLevel = src.anisoLevel,
                };
                dst.ReadPixels(new Rect(0, 0, w, h), 0, 0, true);
                RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);
                dst.Apply(true, false);
                if (compress && (w % 4 == 0) && (h % 4 == 0)) dst.Compress(true);
                dst.Apply(false, true);                                   // no CPU copy
                foreach (var mat in Gltf.Materials)
                {
                    if (mat == null) continue;
                    foreach (int id in mat.GetTexturePropertyNameIDs())
                        if (mat.GetTexture(id) == src) mat.SetTexture(id, dst);
                }
                Gltf.ReplaceResource(src, dst);                           // destroys src, owns dst
            }
        }

        public static JObject MetaSummary(Vrm10Instance inst)
        {
            var m = inst.Vrm?.Meta;
            if (m == null) return new JObject { ["present"] = false };
            return new JObject
            {
                ["present"] = true,
                ["name"] = m.Name, ["version"] = m.Version,
                ["authors"] = new JArray(m.Authors ?? new List<string>()),
                ["copyright"] = m.CopyrightInformation, ["contact"] = m.ContactInformation,
                ["references"] = new JArray(m.References ?? new List<string>()), ["third_party_licenses"] = m.ThirdPartyLicenses,
                ["avatar_permission"] = m.AvatarPermission.ToString(),
                ["commercial_usage"] = m.CommercialUsage.ToString(),
                ["credit_notation"] = m.CreditNotation.ToString(),
                ["redistribution"] = m.Redistribution,
                ["modification"] = m.Modification.ToString(),
                ["violent"] = m.ViolentUsage, ["sexual"] = m.SexualUsage,
                ["political_religious"] = m.PoliticalOrReligiousUsage, ["antisocial_hate"] = m.AntisocialOrHateUsage,
                ["other_license_url"] = m.OtherLicenseUrl,
                ["has_thumbnail"] = m.Thumbnail != null,
            };
        }

        bool _springsActive = true;
        static readonly System.Reflection.FieldInfo BufferField = typeof(Vrm10FastSpringboneRuntime).GetField("m_fastSpringBoneBuffer",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        /// <summary>Spring LOD: take this avatar's springs out of the shared FastSpringBone job (its joints keep their
        /// current shape) or put them back (continuing from that shape). UniVRM has no public switch; the buffer is registered
        /// with the service's combiner exactly like UniVRM's own Dispose/Reconstruct do.</summary>
        public void SetSpringsActive(bool on)
        {
            if (on == _springsActive) return;
            if (!(Instance.Runtime.SpringBone is Vrm10FastSpringboneRuntime rt) || BufferField == null) return;
            var buf = BufferField.GetValue(rt) as UniGLTF.SpringBoneJobs.InputPorts.FastSpringBoneBuffer;
            if (buf == null) return;
            var combiner = UniVRM10.FastSpringBones.FastSpringBoneService.Instance.BufferCombiner;
            // re-activation continues from the frozen (settled) shape: no RestoreInitialTransform — that would snap the
            // joints back to the T-pose rest and the hair of a bowed head would fly up (seen in the opening render)
            if (on)
            {
                combiner.Register(add: buf, remove: null);
                // a re-added buffer did not simulate again (found by test): let UniVRM build a fresh buffer from the
                // current joint transforms (its official ReconstructSpringBone path replaces the old one), and rebuild the
                // combined buffer now so a following RestoreInitialTransform (teleport) finds the model
                rt.ReconstructSpringBone();
                combiner.ReconstructIfDirty(default).Complete();
                _springsActive = true;
            }
            else { combiner.Register(add: null, remove: buf); _springsActive = false; }
        }

        void OnDestroy()
        {
            SpringDriver.Unregister(this);
            if (!_springsActive && Instance != null && Instance.Runtime.SpringBone is Vrm10FastSpringboneRuntime rt && BufferField?.GetValue(rt) is UniGLTF.SpringBoneJobs.InputPorts.FastSpringBoneBuffer buf)
                UniVRM10.FastSpringBones.FastSpringBoneService.Instance.BufferCombiner.Register(add: buf, remove: null);   // UniVRM's Dispose removes it again
        }

        /// <summary>After a teleport the spring bones would swing from the old place: restart them at rest.</summary>
        public void ResetSprings()
        {
            SetSpringsActive(true);                                // a frozen (LOD) avatar must take part in the settle burst
            Poser?.Apply();                                        // pose first, so the springs restart from it
            Instance.Runtime.SpringBone.RestoreInitialTransform();
            SpringDriver.RequestSettle();
        }
    }
}
