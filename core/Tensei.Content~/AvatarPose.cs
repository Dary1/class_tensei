using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Tensei.Content
{
    /// <summary>
    /// <c>avatar.pose</c> in <c>student.yaml</c> (REQ-0018 D2): the pose of the student's avatar on the piece (the
    /// four views printed on the prism walls). Same rules as <c>vision/tensei_vision/prism/units.py</c>.
    /// <code>
    /// pose:
    ///   preset: stand          # stand | wave | point | cheer
    ///   expression: happy      # neutral | happy | angry | sad | relaxed | surprised (VRM only)
    ///   bones:                 # optional: [x, y, z] degrees, local rotation on the VRM 1.0 normalized rig
    ///     rightUpperArm: [0, 0, -40]
    /// </code>
    /// </summary>
    public sealed class AvatarPose
    {
        public static readonly string[] Presets = { "stand", "wave", "point", "cheer" };
        public static readonly string[] Expressions = { "neutral", "happy", "angry", "sad", "relaxed", "surprised" };
        public static readonly string[] Bones =
        {
            "spine", "chest", "upperChest", "neck", "head", "leftShoulder", "leftUpperArm", "leftLowerArm", "leftHand",
            "rightShoulder", "rightUpperArm", "rightLowerArm", "rightHand", "leftUpperLeg", "leftLowerLeg", "rightUpperLeg", "rightLowerLeg",
        };

        public string Preset { get; set; } = "stand";
        public string Expression { get; set; } = "neutral";
        public SortedDictionary<string, double[]> BoneEuler { get; } = new SortedDictionary<string, double[]>(StringComparer.Ordinal);

        /// <summary>Canonical JSON (defaults filled, angles rounded to 0.1°) — what the prism pipeline hashes.</summary>
        public JObject ToJson()
        {
            var b = new JObject();
            foreach (var kv in BoneEuler) b[kv.Key] = new JArray(kv.Value.Select(v => Math.Round(v, 1)));
            return new JObject { ["preset"] = Preset, ["expression"] = Expression, ["bones"] = b };
        }

        /// <summary>Validates the <c>pose</c> node (null/absent = default pose). Messages are Japanese (shown to
        /// students by the PR gate); <paramref name="pose"/> is null when there are errors.</summary>
        public static List<string> Parse(JToken node, out AvatarPose pose)
        {
            var errs = new List<string>();
            pose = new AvatarPose();
            if (node == null || node.Type == JTokenType.Null) return errs;
            if (!(node is JObject o)) { errs.Add("pose は「preset: …」のような項目の集まりで書いてください。"); pose = null; return errs; }
            foreach (var p in o.Properties())
                if (p.Name != "preset" && p.Name != "expression" && p.Name != "bones")
                    errs.Add($"pose に「{p.Name}」という項目は使えません。使える項目: preset, expression, bones");
            if (o["preset"] != null)
            {
                var s = o["preset"].Type == JTokenType.String ? (string)o["preset"] : null;
                if (s == null || Array.IndexOf(Presets, s) < 0) errs.Add("pose.preset は " + string.Join(" / ", Presets) + " のどれかです。");
                else pose.Preset = s;
            }
            if (o["expression"] != null)
            {
                var s = o["expression"].Type == JTokenType.String ? (string)o["expression"] : null;
                if (s == null || Array.IndexOf(Expressions, s) < 0) errs.Add("pose.expression は " + string.Join(" / ", Expressions) + " のどれかです。");
                else pose.Expression = s;
            }
            if (o["bones"] != null && o["bones"].Type != JTokenType.Null)
            {
                if (!(o["bones"] is JObject bones)) errs.Add("pose.bones は「骨の名前: [x, y, z]」の形で書いてください。");
                else
                    foreach (var p in bones.Properties())
                    {
                        if (Array.IndexOf(Bones, p.Name) < 0) { errs.Add($"pose.bones の「{p.Name}」は使えない骨の名前です。使える骨: {string.Join(", ", Bones)}"); continue; }
                        if (!(p.Value is JArray a) || a.Count != 3 || a.Any(v => v.Type != JTokenType.Integer && v.Type != JTokenType.Float))
                        { errs.Add($"pose.bones.{p.Name} は [x, y, z]（3つの角度、度）で書いてください。"); continue; }
                        var d = a.Select(v => v.Value<double>()).ToArray();
                        if (d.Any(v => Math.Abs(v) > 180)) { errs.Add($"pose.bones.{p.Name} の角度は -180〜180 度です。"); continue; }
                        pose.BoneEuler[p.Name] = d;
                    }
            }
            if (errs.Count > 0) pose = null;
            return errs;
        }

        /// <summary>The pose of a student.yaml text (<c>avatar.pose</c>); YAML errors are reported by the caller.</summary>
        public static List<string> FromStudentYaml(string yaml, out AvatarPose pose)
        {
            pose = new AvatarPose();
            JToken root;
            try { root = YamlJson.Parse(yaml); }
            catch (Exception) { return new List<string>(); }
            return Parse((root as JObject)?["avatar"]?["pose"], out pose);
        }
    }
}
