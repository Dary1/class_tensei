using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Tensei.Content
{
    /// <summary>
    /// YAML → JSON tree (Newtonsoft JToken) with YAML 1.2 core-schema scalars, so every content file deserialises
    /// with the same canonical JSON settings as the bundle. Quoted scalars stay strings. Line numbers are kept in
    /// <see cref="LineOf"/> annotations.
    /// </summary>
    public static class YamlJson
    {
        private static readonly Regex IntRe = new Regex(@"^[-+]?[0-9]+$", RegexOptions.CultureInvariant);
        private static readonly Regex DecRe = new Regex(@"^[-+]?([0-9]+\.[0-9]*|\.[0-9]+|[0-9]+)([eE][-+]?[0-9]+)?$", RegexOptions.CultureInvariant);

        public sealed class LineInfo { public int Line; }

        /// <summary>Parses one YAML document. Throws <see cref="YamlException"/> with line info on syntax errors.</summary>
        public static JToken Parse(string yaml)
        {
            var stream = new YamlStream();
            using (var r = new StringReader(yaml ?? "")) stream.Load(r);
            if (stream.Documents.Count == 0) return new JObject();
            return Convert(stream.Documents[0].RootNode);
        }

        private static JToken Convert(YamlNode n)
        {
            JToken t;
            switch (n)
            {
                case YamlMappingNode m:
                {
                    var o = new JObject();
                    foreach (var kv in m.Children)
                    {
                        var key = ((YamlScalarNode)kv.Key).Value ?? "";
                        o[key] = Convert(kv.Value);
                    }
                    t = o;
                    break;
                }
                case YamlSequenceNode s:
                {
                    var a = new JArray();
                    foreach (var c in s.Children) a.Add(Convert(c));
                    t = a;
                    break;
                }
                case YamlScalarNode sc:
                    t = Scalar(sc);
                    break;
                default:
                    t = JValue.CreateNull();
                    break;
            }
            t.AddAnnotation(new LineInfo { Line = (int)n.Start.Line });
            return t;
        }

        private static JToken Scalar(YamlScalarNode sc)
        {
            var v = sc.Value ?? "";
            if (sc.Style != ScalarStyle.Plain) return new JValue(v);
            switch (v)
            {
                case "": case "~": case "null": case "Null": case "NULL": return JValue.CreateNull();
                case "true": case "True": case "TRUE": return new JValue(true);
                case "false": case "False": case "FALSE": return new JValue(false);
            }
            if (IntRe.IsMatch(v) && long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return new JValue(l);
            if (DecRe.IsMatch(v) && decimal.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return new JValue(d);
            return new JValue(v);
        }

        public static int? LineOf(JToken t) => t?.Annotation<LineInfo>()?.Line;
    }
}
