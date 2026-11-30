using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Tensei.Core
{
    /// <summary>
    /// Bundle JSON (I1) parse/write. <see cref="Write"/> is canonical: fixed property order (declaration order),
    /// dictionary keys sorted ordinally, invariant culture, '\n' line ends, no BOM — so equal bundles give equal text
    /// and equal <see cref="Sha256"/>.
    /// </summary>
    public static class BundleJson
    {
        public static SimBundle Parse(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            var b = JsonConvert.DeserializeObject<SimBundle>(json, CanonicalJson.Settings);
            if (b == null) throw new FormatException("bundle JSON is empty");
            return b;
        }

        public static string Write(SimBundle b) => CanonicalJson.Serialize(b, indented: true);

        /// <summary>Lower-case hex SHA-256 of the UTF-8 bytes of the canonical JSON (WaveResult.bundle_sha256).</summary>
        public static string Sha256(SimBundle b) => CanonicalJson.Sha256Hex(Write(b));

        /// <summary>Deep copy through canonical JSON.</summary>
        public static SimBundle Clone(SimBundle b) => Parse(Write(b));
    }

    /// <summary>Shared Newtonsoft settings for every core JSON type.</summary>
    public static class CanonicalJson
    {
        public static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            Culture = CultureInfo.InvariantCulture,
            ObjectCreationHandling = ObjectCreationHandling.Replace,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            FloatParseHandling = FloatParseHandling.Decimal,
            DateParseHandling = DateParseHandling.None,
            Converters = { new OrdinalDictionaryConverter() },
        };

        public static string Serialize(object value, bool indented)
        {
            var ser = JsonSerializer.Create(Settings);
            ser.Formatting = indented ? Formatting.Indented : Formatting.None;
            var sb = new StringBuilder(4096);
            using (var sw = new StringWriter(sb, CultureInfo.InvariantCulture))
            {
                sw.NewLine = "\n";
                using (var w = new JsonTextWriter(sw))
                {
                    w.Formatting = ser.Formatting;
                    w.Indentation = 1;
                    w.IndentChar = ' ';
                    ser.Serialize(w, value);
                }
            }
            return sb.ToString().Replace("\r\n", "\n");
        }

        public static T Deserialize<T>(string json) => JsonConvert.DeserializeObject<T>(json, Settings);

        public static string Sha256Hex(string text)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(new UTF8Encoding(false).GetBytes(text));
                var sb = new StringBuilder(64);
                foreach (var x in hash) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }
    }

    /// <summary>Writes string-keyed dictionaries with keys in ordinal order (reading uses the default path).</summary>
    public sealed class OrdinalDictionaryConverter : JsonConverter
    {
        public override bool CanRead => false;

        public override bool CanConvert(Type t)
        {
            if (!t.IsGenericType) return false;
            var g = t.GetGenericTypeDefinition();
            if (g != typeof(Dictionary<,>) && g != typeof(SortedDictionary<,>) && g != typeof(SortedList<,>) && g != typeof(IDictionary<,>)) return false;
            return t.GetGenericArguments()[0] == typeof(string);
        }

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
            => throw new NotSupportedException();

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            var dict = (IDictionary)value;
            var keys = new List<string>(dict.Count);
            foreach (var k in dict.Keys) keys.Add((string)k);
            keys.Sort(StringComparer.Ordinal);
            writer.WriteStartObject();
            foreach (var k in keys)
            {
                writer.WritePropertyName(k);
                serializer.Serialize(writer, dict[k]);
            }
            writer.WriteEndObject();
        }
    }

    /// <summary>EntityRef ⇄ "u3" / "e17" / "temple" / "-".</summary>
    public sealed class EntityRefJsonConverter : JsonConverter
    {
        public override bool CanConvert(Type t) => t == typeof(EntityRef);

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            var s = reader.Value as string;
            return Parse(s);
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            => writer.WriteValue(((EntityRef)value).ToString());

        public static EntityRef Parse(string s)
        {
            if (string.IsNullOrEmpty(s) || s == "-") return EntityRef.None;
            if (s == "temple") return EntityRef.Temple;
            int id = int.Parse(s.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (s[0] == 'u') return EntityRef.Unit(id);
            if (s[0] == 'e') return EntityRef.Enemy(id);
            throw new FormatException("bad entity ref: " + s);
        }
    }
}
