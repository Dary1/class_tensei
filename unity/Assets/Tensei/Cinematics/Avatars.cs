using System;
using System.Threading.Tasks;
using UnityEngine;

namespace Tensei.Cinematics
{
    public enum PoseKind { Stand, Kneel, Walk, Sit, Wave }

    /// <summary>
    /// A posable humanoid: either a generated stand-in (placeholder, built here) or a VRM loaded with UniVRM.
    /// Both expose the same joints; poses are rotations relative to each joint's rest rotation.
    /// </summary>
    public sealed class AvatarRig : MonoBehaviour
    {
        public string StudentId, DisplayName;
        public bool IsVrm;
        public Transform Hips, Spine, Head, LUpperArm, LLowerArm, RUpperArm, RLowerArm, LUpperLeg, LLowerLeg, RUpperLeg, RLowerLeg;
        public float Height = 1.2f;                    // standing height (m, world)
        public Vector3 BaseScale = Vector3.one;        // load-time scale (VRM height normalisation); animations multiply it
        public VrmAvatar Vrm;                          // set for VRM avatars (posed by VrmPoser on the control rig)
        public float SeatHeight = 0.44f;               // seat top above the floor (m) — classroom chair
        public Vector3 DeskHands = new Vector3(0, 0.745f, 0.30f);   // where the hands rest, relative to the seat anchor (m)
        public float Smile;                            // VRM "happy" expression weight
        public float ArmDown = 72f;                    // VRM standing arms: degrees below horizontal (bake: closer to the body)
        public Transform LookTarget;                   // VRM look-at target (null = straight ahead)
        public PoseSpec Spec;                          // REQ-0018 prism pose: preset arms + bone overrides + expression (null = none)
        public bool Frozen;                            // REQ-0018 bake: no time-driven motion (breathing, wave swing, blink)
        Quaternion[] _rest;
        Vector3 _hipsRest;
        Transform[] Joints => new[] { Hips, Spine, Head, LUpperArm, LLowerArm, RUpperArm, RLowerArm, LUpperLeg, LLowerLeg, RUpperLeg, RLowerLeg };
        public PoseKind Pose = PoseKind.Stand;
        public float HeadUp = 1f;                      // 0 = bowed, 1 = raised
        public float Phase;                            // walk cycle phase (s)
        public float Breath = 1f;
        float _armDown;                                // VRM rest is a T-pose: arms rotated down by this (deg)

        public void Capture()
        {
            var j = Joints;
            _rest = new Quaternion[j.Length];
            // rest rotations relative to the avatar root: poses are applied as root-space deltas, so the same pose
            // values work for the stand-ins (identity rests) and for VRM skeletons (arbitrary bone axes, T-pose)
            var inv = Quaternion.Inverse(transform.rotation);
            for (int k = 0; k < j.Length; k++) _rest[k] = j[k] != null ? inv * j[k].rotation : Quaternion.identity;
            _hipsRest = Hips.localPosition;
            _armDown = IsVrm ? 72f : 8f;
        }

        Quaternion Set(int k, Transform t, Quaternion parentDelta, Vector3 euler)
        {
            var d = parentDelta * Quaternion.Euler(euler);
            if (t != null) t.rotation = transform.rotation * d * _rest[k];
            return d;
        }

        /// <summary>Moves the avatar instantly; VRM spring bones restart at rest instead of swinging from the old place.</summary>
        public void Teleport(Vector3 pos, Quaternion rot)
        {
            transform.SetPositionAndRotation(pos, rot);
            if (Vrm != null) Vrm.ResetSprings();
        }

        void LateUpdate()
        {
            if (_rest == null || Vrm != null) return;      // VRMs: VrmPoser
            float time = Frozen ? 0f : Time.time + (StudentId?.GetHashCode() ?? 0) % 7;
            float breath = Mathf.Sin(time * 2.1f) * 1.2f * Breath;
            float s = IsVrm ? 1f : 1f;
            Vector3 hips = _hipsRest;
            float sg = IsVrm ? -1f : 1f;          // VRM rest = T-pose: arms rotate down the other way round
            Vector3 lua = new Vector3(0, 0, -_armDown * sg), rua = new Vector3(0, 0, _armDown * sg), lla = Vector3.zero, rla = Vector3.zero;
            Vector3 lul = Vector3.zero, lll = Vector3.zero, rul = Vector3.zero, rll = Vector3.zero, spine = new Vector3(breath, 0, 0);
            float headPitch = Mathf.Lerp(28f, -4f, HeadUp);
            switch (Pose)
            {
                case PoseKind.Kneel:
                    // right knee on the floor, left foot forward, hand on the raised knee
                    hips += Vector3.down * Height * 0.27f / Mathf.Max(0.01f, Hips.parent.lossyScale.y);
                    lul = new Vector3(-85, 0, 0); lll = new Vector3(88, 0, 0);
                    rul = new Vector3(10, 0, 0); rll = new Vector3(95, 0, 0);
                    spine += new Vector3(Mathf.Lerp(18f, 4f, HeadUp), 0, 0);
                    lua = new Vector3(IsVrm ? 0 : -40, 0, sg * (-_armDown + 10)); lla = new Vector3(IsVrm ? 0 : -30, 0, 0);
                    rua = new Vector3(10, 0, sg * (_armDown - 4));
                    break;
                case PoseKind.Walk:
                    {
                        float w = Mathf.Sin(Phase * Mathf.PI * 2f * 1.6f);
                        lul = new Vector3(-28 * w, 0, 0); rul = new Vector3(28 * w, 0, 0);
                        lll = new Vector3(Mathf.Max(0, 30 * w), 0, 0); rll = new Vector3(Mathf.Max(0, -30 * w), 0, 0);
                        lua += new Vector3(24 * w, 0, 0); rua += new Vector3(-24 * w, 0, 0);
                        hips += Vector3.up * Mathf.Abs(w) * 0.02f;
                        break;
                    }
                case PoseKind.Sit:
                    hips += Vector3.down * Height * 0.16f / Mathf.Max(0.01f, Hips.parent.lossyScale.y);
                    lul = rul = new Vector3(-88, 0, 0); lll = rll = new Vector3(88, 0, 0);
                    lua += new Vector3(-30, 0, 4); rua += new Vector3(-30, 0, -4); lla = rla = new Vector3(-40, 0, 0);
                    break;
                case PoseKind.Wave:
                    rua = new Vector3(0, 0, sg * (_armDown - 160 + 10 * Mathf.Sin(time * 8f))); rla = new Vector3(0, 0, -20);
                    break;
            }
            Hips.localPosition = hips;
            var dh = Set(0, Hips, Quaternion.identity, Vector3.zero);
            var ds = SetPose(1, Spine, dh, spine, HumanBodyBones.Spine);
            SetPose(2, Head, ds, new Vector3(headPitch, 0, 0), HumanBodyBones.Head);
            SetPose(4, LLowerArm, SetPose(3, LUpperArm, ds, lua, HumanBodyBones.LeftUpperArm), lla, HumanBodyBones.LeftLowerArm);
            SetPose(6, RLowerArm, SetPose(5, RUpperArm, ds, rua, HumanBodyBones.RightUpperArm), rla, HumanBodyBones.RightLowerArm);
            SetPose(8, LLowerLeg, SetPose(7, LUpperLeg, dh, lul, HumanBodyBones.LeftUpperLeg), lll, HumanBodyBones.LeftLowerLeg);
            SetPose(10, RLowerLeg, SetPose(9, RUpperLeg, dh, rul, HumanBodyBones.RightUpperLeg), rll, HumanBodyBones.RightLowerLeg);
        }

        // Stand-in joints are built hanging down (arms along -Y); the normalized VRM rig has the arms along -X (left) /
        // +X (right). A normalized-rig rotation R of an upper arm is the stand-in delta R * Q with Q turning -Y onto the
        // VRM rest direction; a lower arm (relative to its parent) is Q^-1 * R * Q. Other joints share the rest axes.
        static Quaternion ArmQ(HumanBodyBones b) =>
            b == HumanBodyBones.LeftUpperArm || b == HumanBodyBones.LeftLowerArm ? Quaternion.Euler(0, 0, -90)
            : b == HumanBodyBones.RightUpperArm || b == HumanBodyBones.RightLowerArm ? Quaternion.Euler(0, 0, 90) : Quaternion.identity;

        Quaternion SetPose(int k, Transform t, Quaternion parentDelta, Vector3 euler, HumanBodyBones bone)
        {
            if (Spec == null || !Spec.Euler.TryGetValue(bone, out var e)) return Set(k, t, parentDelta, euler);
            var q = ArmQ(bone);
            var r = Quaternion.Euler(e);
            bool lower = bone == HumanBodyBones.LeftLowerArm || bone == HumanBodyBones.RightLowerArm;
            var local = lower ? Quaternion.Inverse(q) * r * q : r * q;
            var d = parentDelta * local;
            if (t != null) t.rotation = transform.rotation * d * _rest[k];
            return d;
        }
    }

    /// <summary>Builds the avatars: deterministic stand-ins per student id (placeholder until the VRoid avatars of
    /// lesson 1 exist) and VRMs through UniVRM (VRM 1.0 + 0.x, URP MToon materials, scale-normalised).</summary>
    public static class AvatarFactory
    {
        static uint Hash(string s)
        {
            uint h = 2166136261;
            foreach (char c in s ?? "") { h ^= c; h *= 16777619; }
            return h;
        }

        /// <summary>Chibi stand-in: big head, outfit in the student's board colour, one of 6 hair styles and an
        /// accessory, all from the id hash. Silhouette-first, two-tone, never axis-aligned (craft floor rules).</summary>
        public static AvatarRig StandIn(string id, string displayName, int slot, Transform parent, bool king = false)
        {
            uint h = Hash(id);
            var root = new GameObject("Avatar_" + id).transform;
            root.SetParent(parent, false);
            var rig = root.gameObject.AddComponent<AvatarRig>();
            rig.StudentId = id; rig.DisplayName = displayName;
            Color outfit = king ? CinePalette.Hex("6B2140") : CinePalette.Unit(slot);
            Color outfit2 = Color.Lerp(outfit, CinePalette.Parchment, 0.55f);
            Color skin = new[] { CinePalette.Skin, CinePalette.SkinWarm, CinePalette.SkinDeep }[(h >> 3) % 3];
            Color hair = king ? CinePalette.Hex("E8E4DA") : CinePalette.Hair[(h >> 6) % (uint)CinePalette.Hair.Length];
            float tall = king ? 1.25f : 0.92f + ((h >> 10) % 16) / 100f;

            var hips = CineKit.Node("Hips", root, new Vector3(0, 0.44f * tall, 0));
            var spine = CineKit.Node("Spine", hips, new Vector3(0, 0.02f, 0));
            CineKit.Prim(PrimitiveType.Capsule, spine, new Vector3(0, 0.17f, 0), new Vector3(0.36f, 0.2f, 0.27f) * tall, outfit, "Torso");
            CineKit.Prim(PrimitiveType.Sphere, spine, new Vector3(0, 0.12f, 0.08f), new Vector3(0.24f, 0.2f, 0.12f) * tall, outfit2, "Front");
            CineKit.Prim(PrimitiveType.Cylinder, spine, new Vector3(0, 0.02f, 0), new Vector3(0.38f, 0.04f, 0.29f) * tall, CinePalette.Shadow, "Belt");
            var head = CineKit.Node("Head", spine, new Vector3(0, 0.36f * tall, 0));
            float hr = 0.21f * tall;
            CineKit.Prim(PrimitiveType.Sphere, head, new Vector3(0, hr, 0), Vector3.one * hr * 2f, skin, "Face");
            // eyes, blush
            foreach (int sgn in new[] { -1, 1 })
            {
                CineKit.Prim(PrimitiveType.Sphere, head, new Vector3(sgn * hr * 0.36f, hr * 0.98f, hr * 0.9f), new Vector3(0.055f, 0.075f, 0.03f) * tall, CinePalette.Shadow, "Eye", smooth: 0.8f);
                CineKit.Prim(PrimitiveType.Sphere, head, new Vector3(sgn * hr * 0.58f, hr * 0.72f, hr * 0.78f), new Vector3(0.06f, 0.03f, 0.02f) * tall, CinePalette.Hex("E98A8A"), "Blush");
            }
            // hair
            int style = king ? 0 : (int)((h >> 13) % 6);
            CineKit.Prim(PrimitiveType.Sphere, head, new Vector3(0, hr * 1.18f, -hr * 0.12f), new Vector3(2.12f, 1.75f, 2.1f) * hr, hair, "HairCap");
            CineKit.Prim(PrimitiveType.Sphere, head, new Vector3(0, hr * 1.62f, hr * 0.5f), new Vector3(1.75f, 0.55f, 0.9f) * hr, hair, "Bangs", new Vector3(-30, 0, 0));
            switch (style)
            {
                case 1: // twin tails
                    foreach (int sgn in new[] { -1, 1 })
                        CineKit.Prim(PrimitiveType.Capsule, head, new Vector3(sgn * hr * 1.15f, hr * 0.85f, -hr * 0.2f), new Vector3(0.55f, 1.1f, 0.55f) * hr, hair, "Tail", new Vector3(0, 0, sgn * 18));
                    break;
                case 2: // ponytail
                    CineKit.Prim(PrimitiveType.Capsule, head, new Vector3(0, hr * 1.1f, -hr * 1.15f), new Vector3(0.6f, 1.2f, 0.6f) * hr, hair, "Pony", new Vector3(30, 0, 0));
                    break;
                case 3: // long
                    CineKit.Prim(PrimitiveType.Cube, head, new Vector3(0, hr * 0.55f, -hr * 0.6f), new Vector3(1.95f, 1.9f, 0.8f) * hr, hair, "Long");
                    break;
                case 4: // spiky
                    for (int k = 0; k < 5; k++)
                        CineKit.Prim(PrimitiveType.Cube, head, new Vector3((k - 2) * hr * 0.4f, hr * 2.05f, -hr * 0.1f), new Vector3(0.3f, 0.6f, 0.3f) * hr, hair, "Spike", new Vector3(10, 45, (k - 2) * 14));
                    break;
                case 5: // bob
                    CineKit.Prim(PrimitiveType.Sphere, head, new Vector3(0, hr * 0.85f, -hr * 0.15f), new Vector3(2.3f, 1.3f, 2.2f) * hr, hair, "Bob");
                    break;
            }
            // accessory
            int acc = king ? -1 : (int)((h >> 17) % 5);
            if (acc == 0) CineKit.Prim(PrimitiveType.Cube, head, new Vector3(hr * 0.75f, hr * 1.8f, 0), new Vector3(0.5f, 0.3f, 0.15f) * hr, CinePalette.Carpet, "Ribbon", new Vector3(0, 0, 25));
            if (acc == 1) foreach (int sgn in new[] { -1, 1 }) CineKit.Prim(PrimitiveType.Cylinder, head, new Vector3(sgn * hr * 0.36f, hr, hr * 0.98f), new Vector3(0.32f, 0.02f, 0.32f) * hr, CinePalette.Metal, "Glasses", new Vector3(90, 0, 0), 0.9f);
            if (acc == 2) CineKit.Prim(PrimitiveType.Cylinder, spine, new Vector3(0, 0.33f * tall, 0), new Vector3(0.3f, 0.05f, 0.3f) * tall, outfit2, "Scarf");
            if (acc == 3) { CineKit.Prim(PrimitiveType.Cylinder, head, new Vector3(0, hr * 2.0f, 0), new Vector3(2.2f, 0.05f, 2.2f) * hr, outfit, "HatBrim"); CineKit.Prim(PrimitiveType.Cylinder, head, new Vector3(0, hr * 2.25f, 0), new Vector3(1.3f, 0.25f, 1.3f) * hr, outfit, "HatTop"); }
            if (acc == 4) CineKit.Prim(PrimitiveType.Cube, spine, new Vector3(0, 0.16f * tall, -0.16f * tall), new Vector3(0.42f, 0.5f, 0.04f) * tall, outfit2, "Cape", new Vector3(8, 0, 0));
            if (king)
            {
                CineKit.Prim(PrimitiveType.Sphere, head, new Vector3(0, hr * 0.45f, hr * 0.62f), new Vector3(1.3f, 1.0f, 0.7f) * hr, hair, "Beard");
                for (int k = 0; k < 5; k++)
                {
                    float a = k * 72f * Mathf.Deg2Rad;
                    CineKit.Prim(PrimitiveType.Cube, head, new Vector3(Mathf.Sin(a) * hr * 0.6f, hr * 2.15f, Mathf.Cos(a) * hr * 0.6f), new Vector3(0.25f, 0.5f, 0.25f) * hr, CinePalette.Gilt, "Crown", new Vector3(0, k * 72f, 45), 0.7f);
                }
                CineKit.Prim(PrimitiveType.Cylinder, head, new Vector3(0, hr * 1.95f, 0), new Vector3(1.35f, 0.12f, 1.35f) * hr, CinePalette.Gilt, "CrownBand", smooth: 0.7f);
                CineKit.Prim(PrimitiveType.Cube, spine, new Vector3(0, 0.05f, -0.18f), new Vector3(0.6f, 0.75f, 0.05f), CinePalette.Carpet, "RoyalCape", new Vector3(6, 0, 0));
            }
            // limbs
            Transform Arm(string n, int sgn, out Transform lower)
            {
                var up = CineKit.Node(n + "Upper", spine, new Vector3(sgn * 0.2f * tall, 0.3f * tall, 0));
                CineKit.Prim(PrimitiveType.Capsule, up, new Vector3(0, -0.09f * tall, 0), new Vector3(0.1f, 0.1f, 0.1f) * tall, outfit, n + "UpperMesh");
                lower = CineKit.Node(n + "Lower", up, new Vector3(0, -0.18f * tall, 0));
                CineKit.Prim(PrimitiveType.Capsule, lower, new Vector3(0, -0.07f * tall, 0), new Vector3(0.085f, 0.085f, 0.085f) * tall, outfit2, n + "LowerMesh");
                CineKit.Prim(PrimitiveType.Sphere, lower, new Vector3(0, -0.17f * tall, 0), Vector3.one * 0.08f * tall, skin, n + "Hand");
                return up;
            }
            Transform Leg(string n, int sgn, out Transform lower)
            {
                var up = CineKit.Node(n + "Upper", hips, new Vector3(sgn * 0.09f * tall, -0.02f, 0));
                CineKit.Prim(PrimitiveType.Capsule, up, new Vector3(0, -0.1f * tall, 0), new Vector3(0.12f, 0.11f, 0.12f) * tall, outfit2, n + "UpperMesh");
                lower = CineKit.Node(n + "Lower", up, new Vector3(0, -0.21f * tall, 0));
                CineKit.Prim(PrimitiveType.Capsule, lower, new Vector3(0, -0.09f * tall, 0), new Vector3(0.1f, 0.1f, 0.1f) * tall, outfit, n + "LowerMesh");
                CineKit.Prim(PrimitiveType.Sphere, lower, new Vector3(0, -0.2f * tall, 0.03f), new Vector3(0.11f, 0.07f, 0.17f) * tall, CinePalette.Shadow, n + "Shoe");
                return up;
            }
            rig.Hips = hips; rig.Spine = spine; rig.Head = head;
            rig.LUpperArm = Arm("LArm", -1, out rig.LLowerArm); rig.RUpperArm = Arm("RArm", 1, out rig.RLowerArm);
            rig.LUpperLeg = Leg("LLeg", -1, out rig.LLowerLeg); rig.RUpperLeg = Leg("RLeg", 1, out rig.RLowerLeg);
            rig.Height = 1.2f * tall;
            rig.Capture();
            return rig;
        }

        /// <summary>Loads a VRM (1.0 or 0.x) with UniVRM (URP MToon10, normalized control rig, REQ-0014). The authored
        /// height is kept (decision 1) unless it is implausible (wrong export units), then it is scaled to 1.6 m.</summary>
        public static async Task<AvatarRig> LoadVrm(byte[] bytes, string id, string displayName, Transform parent, VrmLoadOptions opt = null)
        {
            var a = await VrmAvatar.Load(bytes, "VRM_" + id, opt);
            var go = a.gameObject;
            go.transform.SetParent(parent, false);
            var r = go.AddComponent<AvatarRig>();
            r.StudentId = id; r.DisplayName = displayName; r.IsVrm = true; r.Vrm = a;
            r.Hips = a.Bone(HumanBodyBones.Hips); r.Spine = a.Bone(HumanBodyBones.Spine); r.Head = a.Bone(HumanBodyBones.Head);
            if (r.Hips == null || r.Head == null) throw new InvalidOperationException("VRM has no humanoid hips/head");
            float h = a.AuthoredHeight;
            if (h < 0.9f || h > 2.3f) { go.transform.localScale *= 1.6f / h; h = 1.6f; }
            r.Height = h;
            r.BaseScale = go.transform.localScale;
            return r;
        }
    }
}
