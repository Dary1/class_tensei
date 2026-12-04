using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using MoonSharp.Interpreter;
using Tensei.Core;

namespace Tensei.Library.Lua
{
    /// <summary>
    /// The Lua number/text probe (REQ-0031, <c>tests/lua_probe</c>): runs every case of <c>cases.tsv</c> in the student
    /// sandbox and returns one line <c>id TAB result</c> per case. The same code runs on CoreCLR (dotnet test), Unity Mono
    /// (EditMode) and the Linux cabinet player (<c>--tensei-luaprobe</c>); each run is compared with
    /// <c>expected.tsv</c>, which tools/lua_probe/gen_cases.py computed from Lua 5.2 semantics without .NET. Results are
    /// printed by exact digit extraction in Lua (probe.lua), so a case only shows the conversion it is about.
    /// </summary>
    public static class LuaProbe
    {
        private const int InstrLimit = 50000000;

        public static string Run(string helperLua, string casesTsv)
        {
            var sb = new StringBuilder();
            LuaRuntime rt = null;
            foreach (var raw in casesTsv.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#') continue;
                var f = line.Split('\t');
                string id = f[0], kind = f[1];
                var a = new string[f.Length - 2];
                for (int i = 2; i < f.Length; i++) a[i - 2] = Unesc(f[i]);
                string result;
                try
                {
                    if (rt == null) rt = NewRuntime(helperLua);
                    result = kind == "ident" ? Ident(rt, a[0]) : RunCase(rt, kind, a);
                }
                catch (InterpreterException e) { result = kind == "lit" ? "ERR" : "ERR " + OneLine(e.Message); rt = null; }
                catch (LuaLimitException e) { result = "ERR " + e.Message; rt = null; }
                catch (Exception e) { result = "CLR " + e.GetType().Name + ": " + OneLine(e.Message); rt = null; }
                sb.Append(id).Append('\t').Append(Esc(result)).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>Lines of <paramref name="actual"/> that differ from <paramref name="expected"/> (ids starting with
        /// "x." are informational and skipped): "id: got … expected …". Empty = pass.</summary>
        public static List<string> Compare(string actual, string expected, bool includeInfo = false)
        {
            var exp = Lines(expected);
            var act = Lines(actual);
            var diffs = new List<string>();
            foreach (var kv in exp)
            {
                if (!includeInfo && kv.Key.StartsWith("x.", StringComparison.Ordinal)) continue;
                if (!act.TryGetValue(kv.Key, out var got)) { diffs.Add(kv.Key + ": missing"); continue; }
                if (!string.Equals(got, kv.Value, StringComparison.Ordinal)) diffs.Add(kv.Key + ": got " + got + " expected " + kv.Value);
            }
            return diffs;
        }

        private static Dictionary<string, string> Lines(string text)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#') continue;
                int t = line.IndexOf('\t');
                if (t > 0) d[line.Substring(0, t)] = line.Substring(t + 1);
            }
            return d;
        }

        private static LuaRuntime NewRuntime(string helperLua)
        {
            var rt = new LuaRuntime(new LuaLimits { InstrLimit = InstrLimit, StringRepMax = 100000 }, null);
            rt.Call(rt.Compile(helperLua, "=probe_helpers"), null, null, null, InstrLimit);
            return rt;
        }

        private static string RunCase(LuaRuntime rt, string kind, string[] a)
        {
            string src;
            switch (kind)
            {
                case "tostring": src = "return tostring(" + N(a[0]) + ")"; break;
                case "concat": src = "return \"\" .. " + N(a[0]); break;
                case "paths":
                    src = "local x = " + N(a[0]) + "\nlocal a, b, c, d = tostring(x), \"\" .. x, string.format(\"%s\", x), table.concat({ x })\n"
                        + "return (a == b and b == c and c == d) and \"same\" or (a .. \"|\" .. b .. \"|\" .. c .. \"|\" .. d)";
                    break;
                case "fmt": src = "return string.format(" + Q(a[0]) + ", " + N(a[1]) + ")"; break;
                case "fmtstr": src = "return string.format(" + Q(a[0]) + ", " + Q(a[1]) + ")"; break;
                case "tonumber": src = "return P.bits(tonumber(" + Q(a[0]) + "))"; break;
                case "coerce": src = "return P.bits(" + Q(a[0]) + " + 0)"; break;
                case "tonumberb": src = "return P.bits(tonumber(" + Q(a[0]) + ", " + a[1] + "))"; break;
                case "tonumberbn": src = "return P.bits(tonumber(" + N(a[0]) + ", " + a[1] + "))"; break;
                case "lit": src = "return P.bits(" + a[0] + ")"; break;
                case "rtrip": src = "return P.bits(tonumber(string.format(\"%.17g\", " + N(a[0]) + ")))"; break;
                case "rtrip14": src = "return P.bits(tonumber(tostring(" + N(a[0]) + ")))"; break;
                case "bit32":
                {
                    var args = new List<string>();
                    for (int i = 1; i < a.Length; i++) args.Add(N(a[i]));
                    src = "return P.bits(bit32." + a[0] + "(" + string.Join(", ", args) + "))";
                    break;
                }
                case "strlt": src = "return tostring(" + Q(a[0]) + " < " + Q(a[1]) + ")"; break;
                case "strle": src = "return tostring(" + Q(a[0]) + " <= " + Q(a[1]) + ")"; break;
                case "sort":
                {
                    var items = new List<string>();
                    foreach (var s in a) items.Add(Q(s));
                    src = "local t = {" + string.Join(", ", items) + "}\ntable.sort(t)\nreturn table.concat(t, \"|\")";
                    break;
                }
                case "sortk": src = "return P.sortk({" + a[0] + "}, false)"; break;
                case "sortkle": src = "return P.sortk({" + a[0] + "}, true)"; break;
                case "upper": src = "return string.upper(" + Q(a[0]) + ")"; break;
                case "lower": src = "return string.lower(" + Q(a[0]) + ")"; break;
                case "class": src = "return P.class(\"" + a[0] + "\")"; break;
                case "pairs": src = Pairs(a[0]); break;
                case "pow": src = "return P.bits(" + N(a[0]) + " ^ " + N(a[1]) + ")"; break;
                case "mod": src = "return P.bits(" + N(a[0]) + " % " + N(a[1]) + ")"; break;
                case "fmod": src = "return P.bits(math.fmod(" + N(a[0]) + ", " + N(a[1]) + "))"; break;
                case "sqrt": src = "return P.bits(math.sqrt(" + N(a[0]) + "))"; break;
                default: return "UNKNOWN KIND " + kind;
            }
            var r = rt.Call(rt.Compile(src, "=probe"), null, null, null, InstrLimit);
            return r.Type == DataType.String ? r.String : "TYPE " + r.Type.ToLuaTypeString();
        }

        /// <summary>Identifier and whitespace classes of the lexer for one UTF-16 code unit: L (may start a name),
        /// P (may continue a name: "return a?b" is one name), W (is white space: "return 1 +1").</summary>
        private static string Ident(LuaRuntime rt, string hex)
        {
            char c = (char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return "L=" + Compiles(rt, "local " + c + " = 1") + " P=" + Compiles(rt, "return a" + c + "b") + " W=" + Compiles(rt, "return 1" + c + "+1");
        }

        private static string Compiles(LuaRuntime rt, string src)
        {
            try { rt.Compile(src, "=probe"); return "y"; }
            catch (InterpreterException) { return "n"; }
        }

        private static string Pairs(string seq)
        {
            var sb = new StringBuilder("local t = {}\n");
            foreach (var op in seq.Split(';'))
            {
                bool del = op.StartsWith("d:", StringComparison.Ordinal);
                string body = del ? op.Substring(2) : op;
                int eq = body.IndexOf('=');
                string key = eq >= 0 ? body.Substring(0, eq) : body;
                string k = key.Substring(2);
                string lk = key[0] == 's' ? Q(k) : k;   // n: integer literal, f: decimal literal (exact)
                sb.Append("t[").Append(lk).Append("] = ").Append(del ? "nil" : "1").Append('\n');
            }
            return sb.Append("return P.order(t)").ToString();
        }

        private static string N(string spec) => "P.num(\"" + spec + "\")";

        /// <summary>A Lua expression for the text: a plain literal for printable ASCII, else string.char of the UTF-16 code
        /// units (so that no escape syntax of the lexer is under test here).</summary>
        private static string Q(string s)
        {
            bool plain = true;
            foreach (char ch in s) if (ch < 32 || ch > 126 || ch == '"' || ch == '\\') { plain = false; break; }
            if (plain) return "\"" + s + "\"";
            var sb = new StringBuilder("string.char(");
            for (int i = 0; i < s.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(((int)s[i]).ToString(CultureInfo.InvariantCulture));
            }
            return sb.Append(')').ToString();
        }

        private static string OneLine(string m) => (m ?? "").Replace("\r", " ").Replace("\n", " ");

        public static string Esc(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s)
            {
                if (ch == '\\') sb.Append("\\\\");
                else if (ch == '\t') sb.Append("\\t");
                else if (ch == '\n') sb.Append("\\n");
                else if (ch == '\r') sb.Append("\\r");
                else if (ch >= 32 && ch < 127) sb.Append(ch);
                else sb.Append("\\u").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static string Unesc(string s)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch != '\\' || i + 1 >= s.Length) { sb.Append(ch); continue; }
                char n = s[++i];
                switch (n)
                {
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'u': sb.Append((char)int.Parse(s.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture)); i += 4; break;
                    default: sb.Append(n); break;
                }
            }
            return sb.ToString();
        }
    }
}
