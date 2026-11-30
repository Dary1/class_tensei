using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Tensei.Library
{
    /// <summary>Kinds of registry entries.</summary>
    public enum EntryKind { Effect, Selector, Shape, Trigger }

    /// <summary>One discovered effect / selector / shape / trigger.</summary>
    public sealed class RegistryEntry
    {
        public EntryKind Kind { get; internal set; }
        public string Name { get; internal set; } = "";
        public string Ja { get; internal set; } = "";
        public string Help { get; internal set; } = "";
        public string Example { get; internal set; } = "";
        public Side Side { get; internal set; }
        public string CapsAs { get; internal set; }
        public Type Type { get; internal set; }
        /// <summary>True for entries in Tensei.Library.Builtins; false for student extensions.</summary>
        public bool BuiltIn { get; internal set; }
        public IReadOnlyList<ParamAttribute> Params { get; internal set; } = new List<ParamAttribute>();
        internal FieldInfo[] Fields { get; set; } = new FieldInfo[0];

        /// <summary>Deterministic one-line signature (library_hash input).</summary>
        public string Signature()
        {
            var sb = new StringBuilder();
            sb.Append(Kind.ToString().ToLowerInvariant()).Append('|').Append(Name).Append('|').Append(Side.ToString().ToLowerInvariant())
              .Append('|').Append(CapsAs ?? "");
            foreach (var p in Params)
                sb.Append('|').Append(p.Name).Append(':').Append(p.Kind.ToString().ToLowerInvariant()).Append(':')
                  .Append(Num(p.Min)).Append(':').Append(Num(p.Max)).Append(':').Append(p.Optional ? "opt" : "req").Append(':').Append(p.Choices ?? "");
            return sb.ToString();
        }

        internal static string Num(double d)
        {
            if (double.IsNegativeInfinity(d)) return "-inf";
            if (double.IsPositiveInfinity(d)) return "inf";
            // ≤ 4 decimals is all the attributes use; fixed format is identical on every runtime
            long scaled = (long)Math.Round(d * 10000.0, MidpointRounding.AwayFromZero);
            return (scaled / 10000).ToString(CultureInfo.InvariantCulture) + "." + Math.Abs(scaled % 10000).ToString("0000", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Effects, selectors, shapes and triggers found by reflection over the Tensei.Library assembly, sorted by name
    /// (deterministic; 20-lua-api §9). Immutable once built. Construction validates the extension rules
    /// (snake_case ASCII, unique, no shadowing of built-ins, Ja and Help required, an interface per attribute).
    /// </summary>
    public sealed class LibraryRegistry
    {
        private static readonly object Gate = new object();
        private static LibraryRegistry _default;

        /// <summary>The registry of the loaded Tensei.Library assembly (built once).</summary>
        public static LibraryRegistry Default
        {
            get
            {
                lock (Gate)
                {
                    if (_default == null) _default = Build(typeof(LibraryRegistry).Assembly);
                    return _default;
                }
            }
        }

        public IReadOnlyList<RegistryEntry> Effects { get; internal set; } = new List<RegistryEntry>();
        public IReadOnlyList<RegistryEntry> Selectors { get; internal set; } = new List<RegistryEntry>();
        public IReadOnlyList<RegistryEntry> Shapes { get; internal set; } = new List<RegistryEntry>();
        public IReadOnlyList<RegistryEntry> Triggers { get; internal set; } = new List<RegistryEntry>();
        /// <summary>16 hex (bundle library_hash): first 16 hex of SHA-256 over the sorted signature lines.</summary>
        public string Hash { get; internal set; } = "";
        /// <summary>Problems found while building (empty for a valid library; tests and gate 1 assert this).</summary>
        public IReadOnlyList<string> Problems { get; internal set; } = new List<string>();

        public RegistryEntry Find(EntryKind kind, string name)
        {
            IReadOnlyList<RegistryEntry> list;
            switch (kind)
            {
                case EntryKind.Effect: list = Effects; break;
                case EntryKind.Selector: list = Selectors; break;
                case EntryKind.Shape: list = Shapes; break;
                default: list = Triggers; break;
            }
            int lo = 0, hi = list.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int c = string.CompareOrdinal(list[mid].Name, name);
                if (c == 0) return list[mid];
                if (c < 0) lo = mid + 1; else hi = mid - 1;
            }
            return null;
        }

        /// <summary>Japanese name of an entry; kind = "effect" | "selector" | "shape" | "trigger"; null if unknown (card templates).</summary>
        public string JaName(string kind, string name)
        {
            EntryKind k;
            switch (kind)
            {
                case "effect": k = EntryKind.Effect; break;
                case "selector": k = EntryKind.Selector; break;
                case "shape": k = EntryKind.Shape; break;
                case "trigger": k = EntryKind.Trigger; break;
                default: return null;
            }
            return Find(k, name)?.Ja;
        }

        private static bool SnakeAscii(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 32 || s[0] < 'a' || s[0] > 'z') return false;
            foreach (var ch in s) if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_')) return false;
            return true;
        }

        /// <summary>Builds a registry from an assembly (public for tests of extension rules).</summary>
        public static LibraryRegistry Build(Assembly asm)
        {
            var problems = new List<string>();
            var lists = new Dictionary<EntryKind, List<RegistryEntry>>
            {
                [EntryKind.Effect] = new List<RegistryEntry>(), [EntryKind.Selector] = new List<RegistryEntry>(),
                [EntryKind.Shape] = new List<RegistryEntry>(), [EntryKind.Trigger] = new List<RegistryEntry>(),
            };
            var types = new List<Type>(asm.GetTypes());
            types.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));
            foreach (var t in types)
            {
                foreach (var attr in t.GetCustomAttributes(typeof(LuaEntryAttribute), false))
                {
                    var a = (LuaEntryAttribute)attr;
                    EntryKind kind; Type iface;
                    if (a is LuaEffectAttribute) { kind = EntryKind.Effect; iface = typeof(IEffect); }
                    else if (a is LuaSelectorAttribute) { kind = EntryKind.Selector; iface = typeof(ISelector); }
                    else if (a is LuaShapeAttribute) { kind = EntryKind.Shape; iface = typeof(IShape); }
                    else { kind = EntryKind.Trigger; iface = typeof(ITrigger); }
                    string where = t.FullName + " (" + a.Name + ")";
                    if (!iface.IsAssignableFrom(t)) problems.Add(where + ": must implement " + iface.Name);
                    if (t.IsAbstract || t.GetConstructor(Type.EmptyTypes) == null) problems.Add(where + ": needs a public parameterless constructor");
                    if (!SnakeAscii(a.Name)) problems.Add(where + ": name must be snake_case ASCII");
                    if (string.IsNullOrEmpty(a.Ja)) problems.Add(where + ": Ja is required");
                    if (string.IsNullOrEmpty(a.Help)) problems.Add(where + ": Help is required");
                    var fields = new List<FieldInfo>();
                    var ps = new List<ParamAttribute>();
                    var fs = new List<FieldInfo>(t.GetFields(BindingFlags.Public | BindingFlags.Instance));
                    fs.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));
                    foreach (var f in fs)
                    {
                        var pa = f.GetCustomAttribute<ParamAttribute>();
                        if (pa == null) continue;
                        if (!SnakeAscii(pa.Name)) problems.Add(where + ": param name must be snake_case: " + pa.Name);
                        if (!ParamFieldTypeOk(pa.Kind, f.FieldType)) problems.Add(where + ": field " + f.Name + " has the wrong type for " + pa.Kind);
                        fields.Add(f);
                        ps.Add(pa);
                    }
                    bool builtIn = t.Namespace == "Tensei.Library.Builtins";
                    lists[kind].Add(new RegistryEntry
                    {
                        Kind = kind, Name = a.Name, Ja = a.Ja, Help = a.Help, Example = a.Example, Side = a.Side,
                        CapsAs = (a as LuaEffectAttribute)?.CapsAs, Type = t, BuiltIn = builtIn, Params = ps, Fields = fields.ToArray(),
                    });
                }
            }
            var reg = new LibraryRegistry();
            var sigs = new List<string>();
            foreach (var kv in lists)
            {
                var l = kv.Value;
                l.Sort((x, y) =>
                {
                    int c = string.CompareOrdinal(x.Name, y.Name);
                    return c != 0 ? c : (x.BuiltIn == y.BuiltIn ? 0 : x.BuiltIn ? -1 : 1);
                });
                for (int i = 1; i < l.Count; i++)
                    if (l[i].Name == l[i - 1].Name)
                        problems.Add(kv.Key + " '" + l[i].Name + "' is defined twice (" + l[i - 1].Type.FullName + ", " + l[i].Type.FullName + ")" +
                                     (l[i - 1].BuiltIn || l[i].BuiltIn ? ": extensions may not shadow built-ins" : ""));
                foreach (var e in l) sigs.Add(e.Signature());
            }
            sigs.Sort(StringComparer.Ordinal);
            reg.Effects = lists[EntryKind.Effect];
            reg.Selectors = lists[EntryKind.Selector];
            reg.Shapes = lists[EntryKind.Shape];
            reg.Triggers = lists[EntryKind.Trigger];
            reg.Problems = problems;
            using (var sha = SHA256.Create())
            {
                var h = sha.ComputeHash(new UTF8Encoding(false).GetBytes(string.Join("\n", sigs)));
                var sb = new StringBuilder();
                for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2", CultureInfo.InvariantCulture));
                reg.Hash = sb.ToString();
            }
            return reg;
        }

        private static bool ParamFieldTypeOk(ParamKind k, Type t)
        {
            switch (k)
            {
                case ParamKind.Choice: return t == typeof(string);
                case ParamKind.Point: return t == typeof(LuPoint);
                default: return t == typeof(int);
            }
        }
    }
}
