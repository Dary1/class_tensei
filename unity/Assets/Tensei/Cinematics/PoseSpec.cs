using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Tensei.Cinematics
{
    /// <summary>
    /// A unit's avatar pose for the piece prism (REQ-0018, <c>avatar.pose</c> in student.yaml; rules in
    /// <c>Tensei.Content.AvatarPose</c> and <c>vision/tensei_vision/prism/units.py</c>): a preset (stand, wave, point,
    /// cheer), a VRM expression and bone overrides = local rotations (Unity Euler degrees) on the VRM 1.0 normalized
    /// humanoid rig, where every rest rotation is identity, the avatar faces +Z and its left arm points along −X.
    /// </summary>
    public sealed class PoseSpec
    {
        public string Preset = "stand";
        public string Expression = "neutral";
        /// <summary>Preset overlay + student overrides, in the normalized-rig convention.</summary>
        public readonly Dictionary<HumanBodyBones, Vector3> Euler = new Dictionary<HumanBodyBones, Vector3>();
        /// <summary>Student overrides only (echoed back to the pipeline).</summary>
        public readonly SortedDictionary<string, Vector3> Overrides = new SortedDictionary<string, Vector3>(StringComparer.Ordinal);

        public static readonly string[] Presets = { "stand", "wave", "point", "cheer" };
        public static readonly string[] Expressions = { "neutral", "happy", "angry", "sad", "relaxed", "surprised" };

        /// <summary>Arm rotations of the presets (normalized rig, applied after the standing pose).</summary>
        public static Dictionary<HumanBodyBones, Vector3> PresetEuler(string preset)
        {
            var d = new Dictionary<HumanBodyBones, Vector3>();
            switch (preset)
            {
                case "wave":   // right hand raised beside the head, forearm turned in (static wave)
                    d[HumanBodyBones.RightUpperArm] = new Vector3(0, 0, 72); d[HumanBodyBones.RightLowerArm] = new Vector3(0, -25, 0); break;
                case "point":  // right arm pointing forward, slightly down
                    d[HumanBodyBones.RightUpperArm] = new Vector3(0, -80, -10); d[HumanBodyBones.RightLowerArm] = Vector3.zero; break;
                case "cheer":  // both arms raised in a V
                    d[HumanBodyBones.LeftUpperArm] = new Vector3(0, 0, -55); d[HumanBodyBones.RightUpperArm] = new Vector3(0, 0, 55);
                    d[HumanBodyBones.LeftLowerArm] = new Vector3(0, 0, -10); d[HumanBodyBones.RightLowerArm] = new Vector3(0, 0, 10); break;
            }
            return d;
        }

        /// <summary>VRM humanoid bone name (camelCase) → Unity bone, or null when not allowed.</summary>
        public static HumanBodyBones? BoneOf(string name)
        {
            switch (name)
            {
                case "spine": return HumanBodyBones.Spine; case "chest": return HumanBodyBones.Chest; case "upperChest": return HumanBodyBones.UpperChest;
                case "neck": return HumanBodyBones.Neck; case "head": return HumanBodyBones.Head;
                case "leftShoulder": return HumanBodyBones.LeftShoulder; case "leftUpperArm": return HumanBodyBones.LeftUpperArm;
                case "leftLowerArm": return HumanBodyBones.LeftLowerArm; case "leftHand": return HumanBodyBones.LeftHand;
                case "rightShoulder": return HumanBodyBones.RightShoulder; case "rightUpperArm": return HumanBodyBones.RightUpperArm;
                case "rightLowerArm": return HumanBodyBones.RightLowerArm; case "rightHand": return HumanBodyBones.RightHand;
                case "leftUpperLeg": return HumanBodyBones.LeftUpperLeg; case "leftLowerLeg": return HumanBodyBones.LeftLowerLeg;
                case "rightUpperLeg": return HumanBodyBones.RightUpperLeg; case "rightLowerLeg": return HumanBodyBones.RightLowerLeg;
            }
            return null;
        }

        /// <summary>Parses the pose object of the bake roster; unknown values fall back to the defaults (the pipeline
        /// validated them already) and are not echoed, so the caller can see the difference.</summary>
        public static PoseSpec Parse(JToken t)
        {
            var p = new PoseSpec();
            if (t is JObject o)
            {
                var pr = (string)o["preset"];
                if (pr != null && Array.IndexOf(Presets, pr) >= 0) p.Preset = pr;
                var ex = (string)o["expression"];
                if (ex != null && Array.IndexOf(Expressions, ex) >= 0) p.Expression = ex;
                foreach (var kv in PresetEuler(p.Preset)) p.Euler[kv.Key] = kv.Value;
                if (o["bones"] is JObject bones)
                    foreach (var b in bones.Properties())
                    {
                        var hb = BoneOf(b.Name);
                        if (hb == null || !(b.Value is JArray a) || a.Count != 3) continue;
                        var v = new Vector3((float)a[0], (float)a[1], (float)a[2]);
                        p.Euler[hb.Value] = v;
                        p.Overrides[b.Name] = v;
                    }
            }
            else foreach (var kv in PresetEuler(p.Preset)) p.Euler[kv.Key] = kv.Value;
            return p;
        }

        /// <summary>What was applied, in the pipeline's canonical form.</summary>
        public JObject ToJson()
        {
            var b = new JObject();
            foreach (var kv in Overrides)
                b[kv.Key] = new JArray(R(kv.Value.x), R(kv.Value.y), R(kv.Value.z));
            return new JObject { ["preset"] = Preset, ["expression"] = Expression, ["bones"] = b };
        }

        static double R(float v) => Math.Round((double)v, 1);

        public override string ToString() => ToJson().ToString(Newtonsoft.Json.Formatting.None);
    }
}
