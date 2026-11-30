using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Tensei.Cinematics;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Tensei.Avatars.Tests
{
    /// <summary>Suite <c>vrm-pose-retarget</c>: kneel (head bowed → raised), stand, walk and sit on the normalized
    /// control rig, solved per body: the real VRoid avatar as authored and as synthetic proportion variants (uniform
    /// 0.85×/1.15× height, long legs, short legs + long torso, short arms) and the Seed-san sample. Measured on the
    /// skinned vertices: no floor penetration, contact where the pose needs it, knee down, hand on the raised knee,
    /// feet and hands where the desk/chair are (REQ-0014 scope 2).</summary>
    [Category("vrm_pose_retarget")]
    public sealed class VrmPoseTests
    {
        public static IEnumerable<string> Cases()
        {
            foreach (var v in VrmFixtures.Variants.Keys) yield return "private:" + v;
            yield return "private:uniform-0.85";
            yield return "private:uniform-1.15";
            yield return "sample:as-authored";
            yield return "sample0x:as-authored";
        }

        readonly List<Object> _cleanup = new List<Object>();
        [TearDown] public void TearDown() { foreach (var o in _cleanup) if (o != null) Object.Destroy(o); _cleanup.Clear(); }

        float Pen = 0.02f;           // allowed floor penetration (m): soles/knees are soft, 2 cm is invisible at the cabinet

        [UnityTest]
        public IEnumerator PosesRetarget([ValueSource(nameof(Cases))] string c)
        {
            var src = c.Split(':')[0]; var variant = c.Split(':')[1];
            // the 0.x fixture has no spring bones (secondaryAnimation is not converted): its skirt hangs rigidly in the kneel
            Pen = src == "sample0x" ? 0.03f : 0.02f;
            byte[] bytes = src == "private" ? VrmFixtures.Require(VrmFixtures.Private, "private VRoid VRM")
                : src == "sample0x" ? VrmFixtures.Require(VrmFixtures.Sample0, "VRM 0.x fixture") : VrmFixtures.Require(VrmFixtures.Sample, "Seed-san sample");
            float uniform = 1f;
            if (variant.StartsWith("uniform-")) uniform = float.Parse(variant.Substring(8), System.Globalization.CultureInfo.InvariantCulture);
            else if (VrmFixtures.Variants[variant].Count > 0) bytes = VrmFixtures.Stretch(bytes, VrmFixtures.Variants[variant]);
            AvatarRig rig = null;
            yield return VrmFixtures.Await(AvatarFactory.LoadVrm(bytes, "pose", "pose", null, VrmLoadOptions.Full), r => rig = r);
            _cleanup.Add(rig.gameObject);
            rig.transform.localScale = rig.BaseScale * uniform; rig.BaseScale = rig.transform.localScale; rig.Height *= uniform;
            rig.Teleport(new Vector3(40, 0, 0), Quaternion.Euler(0, 30, 0));       // not at the origin, not axis aligned
            // the skinned skeleton (UniVRM points the Animator at the control rig, so ask the VRM humanoid)
            Transform B(HumanBodyBones b) => rig.Vrm.Instance.TryGetBoneTransform(b, out var t) ? t : null;
            float floor = rig.transform.position.y;
            var report = new JObject { ["case"] = c, ["height_m"] = System.Math.Round(rig.Height, 3) };
            var cam = VrmFixtures.RenderCamera(1280, 1280, out var rt);
            _cleanup.Add(cam.gameObject); _cleanup.Add(rt);
            var shots = new List<Texture2D>();

            // a pose switch in a test is a snap: let the springs settle like after a cinematic teleport (the shots show
            // the settled hair/skirt, e.g. long hair hanging from a bowed head)
            IEnumerator Settle(int frames = 3) { yield return null; rig.Vrm.ResetSprings(); for (int i = 0; i < frames; i++) yield return null; }
            (float min, float max) Y() { var v = AvatarBake.Vertices(rig.gameObject); return (v.Min(p => p.y), v.Max(p => p.y)); }
            void Shot(Vector3 dir) { VrmFixtures.Frame(cam, rig, rig.transform.rotation * dir, 1.3f); shots.Add(VrmFixtures.Grab(cam, rt)); }

            // ---- stand
            rig.Pose = PoseKind.Stand; rig.HeadUp = 1; rig.Breath = 0;
            yield return Settle();
            var (smin, smax) = Y();
            report["stand_min_y"] = System.Math.Round(smin - floor, 3);
            Assert.That(smin - floor, Is.InRange(-Pen, 0.03f), $"{c}: standing on the floor");
            Shot(new Vector3(0.3f, 0.05f, 1));

            // ---- kneel, head bowed then raised
            rig.Pose = PoseKind.Kneel; rig.HeadUp = 0;
            yield return Settle();
            var (kmin, kmax) = Y();
            var knee = B(HumanBodyBones.RightLowerLeg).position;
            var lknee = B(HumanBodyBones.LeftLowerLeg).position;
            var lhand = B(HumanBodyBones.LeftHand).position;
            var lfoot = B(HumanBodyBones.LeftFoot).position;
            var headBowed = B(HumanBodyBones.Head).rotation;
            report["kneel_min_y"] = System.Math.Round(kmin - floor, 3);
            report["kneel_knee_y"] = System.Math.Round(knee.y - floor, 3);
            // the settled skirt/long hair of a kneeling figure may rest on the floor (vertices below it are simply hidden);
            // the body itself — soles, toes, knee, hands — must not go through it
            Assert.That(kmin - floor, Is.InRange(-0.06f, 0.03f), $"{c}: kneeling figure touches the floor");
            foreach (var b in new[] { HumanBodyBones.LeftToes, HumanBodyBones.RightToes, HumanBodyBones.LeftHand, HumanBodyBones.RightHand, HumanBodyBones.LeftFoot })
                if (B(b) != null) Assert.Greater(B(b).position.y - floor, 0.0f, $"{c}: {b} joint above the floor");
            Assert.Less(knee.y - floor, 0.09f * rig.Height / 1.6f + 0.02f, $"{c}: right knee on the floor");
            Assert.Less(lfoot.y - floor, 0.16f * rig.Height / 1.6f, $"{c}: front foot on the floor");
            Assert.Greater(lknee.y, knee.y + 0.15f * rig.Height / 1.6f, $"{c}: front knee raised");
            Assert.Greater(lhand.y, lknee.y - 0.01f, $"{c}: hand rests on (not in) the raised knee");
            float hx = Vector2.Distance(new Vector2(lhand.x, lhand.z), new Vector2(lknee.x, lknee.z));
            report["kneel_hand_to_knee_m"] = System.Math.Round(hx, 3);
            Assert.Less(hx, 0.16f * rig.Height / 1.6f, $"{c}: hand is on the knee");
            Assert.Less(kmax - floor, rig.Height * 0.8f, $"{c}: kneeling is lower than standing");
            Shot(new Vector3(1, 0.1f, 0.35f));
            rig.HeadUp = 1;
            yield return Settle();
            float raise = Quaternion.Angle(headBowed, B(HumanBodyBones.Head).rotation);
            report["kneel_head_raise_deg"] = System.Math.Round(raise, 1);
            Assert.Greater(raise, 15f, $"{c}: head bowed, then raised when the name is called");
            var (kmin2, _) = Y();
            Assert.That(kmin2 - floor, Is.InRange(-0.06f, 0.03f), $"{c}: still on the floor after raising the head");
            Shot(new Vector3(0.4f, 0.15f, 1));

            // ---- walk: 10 phases of the cycle
            rig.Pose = PoseKind.Walk;
            float wmin = 1, wmax = -1;
            for (int i = 0; i < 10; i++)
            {
                rig.Phase = i / 16f;
                yield return Settle(2);
                var (a, _) = Y();
                wmin = Mathf.Min(wmin, a - floor); wmax = Mathf.Max(wmax, a - floor);
                if (i == 3) Shot(new Vector3(1, 0.05f, 0.2f));
            }
            report["walk_min_y_range"] = new JArray(System.Math.Round(wmin, 3), System.Math.Round(wmax, 3));
            Assert.GreaterOrEqual(wmin, -Pen, $"{c}: walking feet do not sink");
            Assert.LessOrEqual(wmax, 0.03f, $"{c}: one foot is always on the floor");

            // ---- sit at a classroom desk (seat 0.44 m, hands on the desk)
            rig.Pose = PoseKind.Sit;
            yield return Settle();
            var (tmin, _) = Y();
            var lul = B(HumanBodyBones.LeftUpperLeg).position; var rul = B(HumanBodyBones.RightUpperLeg).position;
            float hip = (lul.y + rul.y) * 0.5f - floor;
            var deskL = rig.transform.position + rig.transform.rotation * rig.DeskHands;
            float handErr = Mathf.Min((B(HumanBodyBones.LeftHand).position - deskL).magnitude, (B(HumanBodyBones.RightHand).position - deskL).magnitude);
            float feet = Mathf.Min(B(HumanBodyBones.LeftFoot).position.y, B(HumanBodyBones.RightFoot).position.y) - floor;
            report["sit_hip_above_seat_m"] = System.Math.Round(hip - rig.SeatHeight, 3);
            report["sit_feet_y"] = System.Math.Round(feet, 3);
            report["sit_min_y"] = System.Math.Round(tmin - floor, 3);
            Assert.That(hip - rig.SeatHeight, Is.InRange(0.02f, 0.16f), $"{c}: hips on the seat");
            Assert.GreaterOrEqual(tmin - floor, -Pen, $"{c}: seated feet do not sink into the floor");
            Assert.Less(feet, 0.2f, $"{c}: feet on (or just above) the floor");
            Assert.Less(handErr, 0.35f, $"{c}: hands near the desk top");
            Shot(new Vector3(1, 0.2f, 0.6f));
            TestContext.WriteLine(report.ToString(Newtonsoft.Json.Formatting.None));
            var d = VrmFixtures.OutDir;
            if (d != null)
            {
                File.AppendAllText(Path.Combine(d, "pose_report.jsonl"), report.ToString(Newtonsoft.Json.Formatting.None) + "\n");
                var sheet = new Texture2D(1280 * shots.Count / 2, 640, TextureFormat.RGBA32, false);
                for (int i = 0; i < shots.Count; i++)
                {
                    var small = new Texture2D(640, 640, TextureFormat.RGBA32, false);
                    var px = shots[i].GetPixels(); var outp = new Color[640 * 640];
                    for (int y = 0; y < 640; y++) for (int x = 0; x < 640; x++) outp[y * 640 + x] = px[(y * 2) * 1280 + x * 2];
                    sheet.SetPixels(i * 640, 0, 640, 640, outp);
                    Object.Destroy(small);
                }
                sheet.Apply();
                VrmFixtures.SavePrivate(sheet, "poses_" + c.Replace(':', '_'));
                Object.Destroy(sheet);
            }
            foreach (var s in shots) Object.Destroy(s);
        }
    }
}
