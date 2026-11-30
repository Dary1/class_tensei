using System.Collections.Generic;
using UniVRM10;
using UnityEngine;

namespace Tensei.Cinematics
{
    /// <summary>
    /// Poses a VRM through UniVRM's normalized control rig (REQ-0014 decision 2). In the normalized rig every bone's
    /// rest rotation is identity and the avatar faces +Z with +X on its right (Unity axes after UniVRM's conversion), so one set of local rotations means the
    /// same pose on every VRM 1.0 (and migrated 0.x) model. Each pose is then solved against the model's own
    /// proportions: ground contact (lowest sole or kneeling knee on the floor), two-bone IK for the front leg of the
    /// kneel, a hand resting on the raised knee, feet on the floor and hands on the desk when seated.
    /// Runs before <see cref="Vrm10Instance"/> (order 11000), which applies the rig, look-at, expressions and springs.
    /// </summary>
    [DefaultExecutionOrder(100)]
    public sealed class VrmPoser : MonoBehaviour
    {
        VrmAvatar _a;
        AvatarRig _rig;
        Transform _hips, _spine, _chest, _upperChest, _neck, _head, _lUA, _lLA, _lH, _rUA, _rLA, _rH, _lUL, _lLL, _lF, _lT, _rUL, _rLL, _rF, _rT;
        readonly List<Transform> _bones = new List<Transform>();
        Vector3 _hipsRest;
        float _ankleH, _toeH, _kneeR, _thighR, _toeMinusAnkle;   // authored metres
        float _blinkAt = 2f, _blinkT = -1f;
        Transform _lookForward;

        /// <summary>Ground solve residual of the last frame (m, world) — tests read it.</summary>
        public float LastFloorY { get; private set; }

        public void Init(VrmAvatar a)
        {
            _a = a;
            Transform B(HumanBodyBones b) { var t = a.Bone(b); if (t != null) _bones.Add(t); return t; }
            _hips = B(HumanBodyBones.Hips); _spine = B(HumanBodyBones.Spine); _chest = B(HumanBodyBones.Chest);
            _upperChest = B(HumanBodyBones.UpperChest); _neck = B(HumanBodyBones.Neck); _head = B(HumanBodyBones.Head);
            B(HumanBodyBones.LeftShoulder); B(HumanBodyBones.RightShoulder);
            _lUA = B(HumanBodyBones.LeftUpperArm); _lLA = B(HumanBodyBones.LeftLowerArm); _lH = B(HumanBodyBones.LeftHand);
            _rUA = B(HumanBodyBones.RightUpperArm); _rLA = B(HumanBodyBones.RightLowerArm); _rH = B(HumanBodyBones.RightHand);
            _lUL = B(HumanBodyBones.LeftUpperLeg); _lLL = B(HumanBodyBones.LeftLowerLeg); _lF = B(HumanBodyBones.LeftFoot); _lT = B(HumanBodyBones.LeftToes);
            _rUL = B(HumanBodyBones.RightUpperLeg); _rLL = B(HumanBodyBones.RightLowerLeg); _rF = B(HumanBodyBones.RightFoot); _rT = B(HumanBodyBones.RightToes);
            _hipsRest = _hips.localPosition;
            var root = transform;
            float Y(Transform t) => root.InverseTransformPoint(t.position).y;
            _ankleH = Mathf.Max(0.02f, (Y(_lF) + Y(_rF)) * 0.5f);
            _toeH = _lT != null ? Mathf.Max(0.005f, Y(_lT)) : _ankleH * 0.4f;
            _toeMinusAnkle = _lT != null ? Y(_lT) - Y(_lF) : 0f;
            float h = a.AuthoredHeight;
            _kneeR = 0.045f * h / 1.6f;      // knee-cap surface below the knee joint when kneeling
            _thighR = 0.075f * h / 1.6f;     // thigh underside below the hip joint when seated
            _lookForward = new GameObject("LookForward").transform;
            _lookForward.SetParent(_head, false);
            _lookForward.localPosition = new Vector3(0, 0.05f, 3f);
        }

        void LateUpdate() => Apply();

        float S => transform.lossyScale.y;
        Vector3 Up => transform.up;
        Vector3 Fwd => transform.forward;
        Vector3 Left => -transform.right;            // normalized rig: the avatar's left is -X (T-pose: left arm along -X)

        static void Rot(Transform t, float x, float y, float z) { if (t != null) t.localRotation = Quaternion.Euler(x, y, z); }

        float Sole(Transform foot, Transform toes)
        {
            float y = foot.position.y - _ankleH * S;
            if (toes != null)
            {
                y = Mathf.Min(y, toes.position.y - _toeH * S);
                // toe tip beyond the toe joint (matters when the foot points down: kneeling instep, walking push-off)
                // (relative to the rest pose, so a flat foot gives no extra drop)
                float drop = 0.45f * ((toes.position.y - foot.position.y) - _toeMinusAnkle * S);
                y = Mathf.Min(y, toes.position.y + drop - _toeH * 0.5f * S);
            }
            return y;
        }

        void Ground(float lowest) { _hips.position += Up * (transform.position.y - lowest); }

        /// <summary>Analytic two-bone IK in world space: a→b→c reaches <paramref name="target"/>, bending towards
        /// <paramref name="pole"/>. Unreachable targets are clamped to the chain length.</summary>
        public static void TwoBone(Transform a, Transform b, Transform c, Vector3 target, Vector3 pole)
        {
            if (a == null || b == null || c == null) return;
            float la = (b.position - a.position).magnitude, lb = (c.position - b.position).magnitude;
            var at = target - a.position;
            float d = Mathf.Clamp(at.magnitude, Mathf.Abs(la - lb) + 1e-4f, la + lb - 1e-4f);
            var dir = at.sqrMagnitude > 1e-10f ? at.normalized : Vector3.down;
            var po = pole - Vector3.Dot(pole, dir) * dir;
            if (po.sqrMagnitude < 1e-8f) po = Vector3.Cross(dir, Vector3.right);
            po.Normalize();
            float cosA = Mathf.Clamp((la * la + d * d - lb * lb) / (2f * la * d), -1f, 1f);
            var elbow = a.position + dir * (la * cosA) + po * (la * Mathf.Sqrt(1f - cosA * cosA));
            a.rotation = Quaternion.FromToRotation(b.position - a.position, elbow - a.position) * a.rotation;
            var tt = a.position + dir * d;
            b.rotation = Quaternion.FromToRotation(c.position - b.position, tt - b.position) * b.rotation;
        }

        public void Apply()
        {
            if (_a == null) return;
            if (_rig == null) _rig = GetComponent<AvatarRig>();
            if (_rig == null) return;
            foreach (var t in _bones) t.localRotation = Quaternion.identity;
            _hips.localPosition = _hipsRest;
            float time = _rig.Frozen ? 0f : Time.time + Mathf.Abs((_rig.StudentId ?? "").GetHashCode() % 7);
            float br = _rig.Frozen ? 0f : Mathf.Sin(time * 2.1f) * _rig.Breath;
            float hu = _rig.HeadUp;
            float floor = transform.position.y;
            switch (_rig.Pose)
            {
                case PoseKind.Kneel: Kneel(hu, br); break;
                case PoseKind.Walk: Walk(_rig.Phase); break;
                case PoseKind.Sit: Sit(br); break;
                case PoseKind.Wave: Stand(br, hu); Rot(_rUA, 0, 0, 72 + 10 * Mathf.Sin(time * 8f)); Rot(_rLA, 0, -25, 0); break;
                default: Stand(br, hu); break;
            }
            if (_rig.Spec != null && _rig.Spec.Euler.Count > 0)
            {
                // REQ-0018 prism pose: preset arms and the student's bone overrides on the normalized rig, then the
                // feet back on the floor
                foreach (var kv in _rig.Spec.Euler)
                {
                    var t = _a.Bone(kv.Key);
                    if (t != null) t.localRotation = Quaternion.Euler(kv.Value);
                }
                Ground(Mathf.Min(Sole(_lF, _lT), Sole(_rF, _rT)));
            }
            LastFloorY = floor;
            Face(time);
        }

        void Head(float hu, float extraBow)
        {
            float p = Mathf.Lerp(24f, -3f, hu) + extraBow;
            Rot(_neck, p * 0.4f, 0, 0);
            Rot(_head, p * 0.6f, 0, 0);
        }

        void Stand(float br, float hu)
        {
            Rot(_spine, 1f + br * 0.6f, 0, 0); Rot(_chest, br * 0.6f, 0, 0);
            Head(hu, -2f * hu);
            Rot(_lUA, 4, 0, _rig.ArmDown); Rot(_rUA, 4, 0, -_rig.ArmDown);
            Rot(_lLA, 0, 12, 0); Rot(_rLA, 0, -12, 0);
            Ground(Mathf.Min(Sole(_lF, _lT), Sole(_rF, _rT)));
        }

        void Kneel(float hu, float br)
        {
            // torso and head bowed (hu = 0) → raised (hu = 1) when the king calls the name
            Rot(_spine, Mathf.Lerp(12f, 2f, hu) + br * 0.4f, 0, 0);
            Rot(_chest, Mathf.Lerp(8f, 1f, hu), 0, 0);
            Head(hu, 0);
            // right leg kneels: thigh just behind vertical, shin back along the floor, instep down
            Rot(_rUL, 6, 0, 0); Rot(_rLL, 84, 0, 0); Rot(_rF, 62, 0, 0);
            Ground(Mathf.Min(_rLL.position.y - _kneeR * S, Sole(_rF, _rT)));
            // left leg: foot flat on the floor in front (two-bone IK, knee forward and up)
            float thigh = (_lLL.position - _lUL.position).magnitude;
            var ankle = _lUL.position + Fwd * thigh * 0.92f;
            ankle += Up * (transform.position.y + _ankleH * S - ankle.y);
            TwoBone(_lUL, _lLL, _lF, ankle, Fwd + Up * 0.3f);
            _lF.rotation = transform.rotation;
            // left hand rests on the raised knee (palm down, fingers forward); right arm hangs forward of the thigh
            var hand = _lLL.position + Up * (_kneeR * 1.3f * S + 0.03f * S) + Fwd * 0.03f * S;
            TwoBone(_lUA, _lLA, _lH, hand, Left - Fwd * 0.6f);
            _lH.rotation = transform.rotation * Quaternion.Euler(0, 90, 0);
            Rot(_rUA, -14, 0, -78); Rot(_rLA, 0, -18, 0);
            // the lowest point of the whole figure stays on the floor (front sole or knee)
            Ground(Mathf.Min(_rLL.position.y - _kneeR * S, Mathf.Min(Sole(_rF, _rT), Sole(_lF, _lT))));
        }

        void Walk(float phase)
        {
            float ph = phase * Mathf.PI * 2f * 1.6f;
            float w = Mathf.Sin(ph), v = Mathf.Cos(ph);
            float lt = -24f * w, rt = 24f * w;                    // negative = forward
            float lk = 6f + 38f * Mathf.Max(0, v), rk = 6f + 38f * Mathf.Max(0, -v);   // the swinging leg bends
            Rot(_lUL, lt, 0, 0); Rot(_rUL, rt, 0, 0);
            Rot(_lLL, lk, 0, 0); Rot(_rLL, rk, 0, 0);
            Rot(_lF, -(lt + lk) * 0.7f, 0, 0); Rot(_rF, -(rt + rk) * 0.7f, 0, 0);
            Rot(_spine, 3f, 6f * w, 0); Rot(_chest, 1f, -4f * w, 0);
            Head(1f, 0);
            Rot(_lUA, 16f * w, 0, 74); Rot(_rUA, -16f * w, 0, -74);
            Rot(_lLA, 0, 18, 0); Rot(_rLA, 0, -18, 0);
            Ground(Mathf.Min(Sole(_lF, _lT), Sole(_rF, _rT)));
        }

        void Sit(float br)
        {
            float floor = transform.position.y;
            Rot(_spine, 5f + br * 0.4f, 0, 0); Rot(_chest, 2f, 0, 0);
            Head(1f, 4f);
            Rot(_lUL, -86, 0, 0); Rot(_rUL, -86, 0, 0);
            // hip joints at seat height + thigh thickness (seat height belongs to the classroom, not the avatar)
            float seat = floor + _rig.SeatHeight;
            _hips.position += Up * (seat + _thighR * S - (_lUL.position.y + _rUL.position.y) * 0.5f);
            foreach (var (ul, ll, f) in new[] { (_lUL, _lLL, _lF), (_rUL, _rLL, _rF) })
            {
                var knee = ll.position;
                var target = new Vector3(knee.x, floor + _ankleH * S, knee.z) + Fwd * 0.05f * S;
                TwoBone(ul, ll, f, target, Fwd + Up);
                f.rotation = transform.rotation;
            }
            // hands on the desk top (desk geometry in metres relative to the seat anchor, unscaled)
            var desk = transform.position + transform.rotation * _rig.DeskHands;
            TwoBone(_lUA, _lLA, _lH, desk + Left * 0.15f, Left * 0.7f - Up * 0.6f - Fwd * 0.3f);
            TwoBone(_rUA, _rLA, _rH, desk - Left * 0.15f, -Left * 0.7f - Up * 0.6f - Fwd * 0.3f);
            _lH.rotation = transform.rotation * Quaternion.Euler(0, 70, 0);
            _rH.rotation = transform.rotation * Quaternion.Euler(0, -70, 0);
        }

        static readonly (string, ExpressionKey)[] Moods =
        {
            ("happy", ExpressionKey.Happy), ("angry", ExpressionKey.Angry), ("sad", ExpressionKey.Sad),
            ("relaxed", ExpressionKey.Relaxed), ("surprised", ExpressionKey.Surprised),
        };

        void Face(float time)
        {
            var ex = _a.Instance.Runtime.Expression;
            // blink every 2.5–5 s (per-student rhythm), 0.14 s
            if (_blinkT < 0 && Time.time >= _blinkAt) _blinkT = 0;
            float blink = 0;
            if (_rig.Frozen) _blinkT = -1;                       // bake: eyes open, never caught mid-blink
            else if (_blinkT >= 0)
            {
                _blinkT += Time.deltaTime;
                blink = Mathf.Sin(Mathf.Clamp01(_blinkT / 0.14f) * Mathf.PI);
                if (_blinkT >= 0.14f) { _blinkT = -1; _blinkAt = Time.time + 2.5f + Mathf.Abs(Mathf.Sin(time * 12.9898f)) * 2.5f; }
            }
            if (_rig.Pose == PoseKind.Kneel && _rig.HeadUp < 0.3f) blink = Mathf.Max(blink, 0.55f);   // eyes lowered while bowed
            ex.SetWeight(ExpressionKey.Blink, blink);
            ex.SetWeight(ExpressionKey.Happy, _rig.Smile);
            if (_rig.Spec != null)
            {
                foreach (var (name, key) in Moods) ex.SetWeight(key, _rig.Spec.Expression == name ? 1f : 0f);
            }
            _a.Instance.LookAtTarget = _rig.LookTarget != null ? _rig.LookTarget : _lookForward;
        }
    }
}
