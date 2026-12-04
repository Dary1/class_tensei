using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MoonSharp.Interpreter;
using Tensei.Core;

namespace Tensei.Library.Lua
{
    /// <summary>A limit (instructions, calls, allocation guard) was exceeded: 「処理が長すぎます」.</summary>
    internal sealed class LuaLimitException : Exception
    {
        public LuaLimitException(string m) : base(m) { }
    }

    /// <summary>Reference-equality comparer for MoonSharp tables (handle lookup).</summary>
    internal sealed class RefEq<T> : IEqualityComparer<T> where T : class
    {
        public static readonly RefEq<T> Instance = new RefEq<T>();
        public bool Equals(T a, T b) => ReferenceEquals(a, b);
        public int GetHashCode(T o) => RuntimeHelpers.GetHashCode(o);
    }

    /// <summary>
    /// One sandboxed MoonSharp Script (20-lua-api §6): HardSandbox + coroutine for the persistent dispatcher, then the
    /// dangerous/non-deterministic globals removed, string functions capped. Every call runs through the dispatcher
    /// coroutine in slices of <see cref="Slice"/> instructions up to the instruction limit.
    /// </summary>
    internal sealed class LuaRuntime
    {
        public const int Slice = 1000;
        /// <summary>Last-resort allocation guard per call (non-deterministic by nature; pathological scripts only).</summary>
        public const long AllocationGuardBytes = 256L * 1024 * 1024;
        public const int MaxPatternSubject = 10000;
        public const int MaxUnpack = 1000;
        public const int MaxFormatWidth = 99;

        public const string TooLong = "処理が長すぎます";

        static LuaRuntime()
        {
            // no CLR type is ever reachable from Lua: nothing is registered, and auto-registration is off
            UserData.RegistrationPolicy = MoonSharp.Interpreter.Interop.InteropRegistrationPolicy.Default; // explicit registration only (Explicit is the obsolete alias)
        }

        public readonly Script Script;
        private readonly DynValue _co;
        private readonly int _instrLimit;
        private readonly int _stringRepMax;

        private static readonly string[] RemovedGlobals =
        {
            "_MOONSHARP", "collectgarbage", "package", "load", "loadsafe", "loadstring", "loadfile", "loadfilesafe", "dofile",
            "require", "rawget", "rawset", "rawequal", "rawlen", "getmetatable", "setmetatable", "pcall", "xpcall",
            "os", "io", "debug", "dynamic", "json", "module", "getfenv", "setfenv",
        };

        private static readonly string[] MathKeep = { "abs", "ceil", "floor", "fmod", "huge", "max", "min", "modf", "pi", "sqrt" };

        private const string Setup = "local y = coroutine.yield\ncoroutine = nil\nreturn function(f, a, b, c) while true do f, a, b, c = y(f(a, b, c)) end end\n";

        public LuaRuntime(LuaLimits limits, Action<string> print)
        {
            _instrLimit = Math.Max(Slice, limits?.InstrLimit ?? 100000);
            _stringRepMax = limits?.StringRepMax ?? 1000;
            Script = new Script(CoreModules.Preset_HardSandbox | CoreModules.Coroutine);
            Script.Options.DebugPrint = print ?? (s => { });
            var g = Script.Globals;
            foreach (var n in RemovedGlobals) g.Set(n, DynValue.Nil);

            var math = g.Get("math").Table;
            var safeMath = new Table(Script);
            foreach (var k in MathKeep) safeMath.Set(k, math.Get(k));
            g.Set("math", DynValue.NewTable(safeMath));

            var str = g.Get("string").Table;
            str.Set("dump", DynValue.Nil);
            Wrap(str, "rep", (ctx, args, orig) =>
            {
                var s = args.Count > 0 && args[0].Type == DataType.String ? args[0].String : args.Count > 0 ? args[0].CastToString() ?? "" : "";
                double n = args.Count > 1 && args[1].Type == DataType.Number ? args[1].Number : 0;
                var sep = args.Count > 2 && args[2].Type == DataType.String ? args[2].String : "";
                double len = n <= 0 ? 0 : n * s.Length + (n - 1) * sep.Length;
                if (len > _stringRepMax) throw new ScriptRuntimeException("string.rep の結果が長すぎます（" + _stringRepMax + "文字まで）");
                return orig(ctx, args);
            });
            foreach (var fn in new[] { "find", "match", "gmatch", "gsub" })
                Wrap(str, fn, (ctx, args, orig) =>
                {
                    if (args.Count > 0 && args[0].Type == DataType.String && args[0].String.Length > MaxPatternSubject)
                        throw new ScriptRuntimeException("文字列が長すぎます（" + MaxPatternSubject + "文字まで）");
                    if (args.Count > 1 && args[1].Type == DataType.String && args[1].String.Length > 200)
                        throw new ScriptRuntimeException("パターンが長すぎます");
                    return orig(ctx, args);
                });
            Wrap(str, "format", (ctx, args, orig) =>
            {
                if (args.Count > 0 && args[0].Type == DataType.String && FormatTooWide(args[0].String))
                    throw new ScriptRuntimeException("string.format の桁数が大きすぎます");
                return orig(ctx, args);
            });
            WrapGlobal(g, "unpack");
            var tbl = g.Get("table").Table;
            if (tbl.Get("unpack").Type == DataType.ClrFunction) WrapUnpack(tbl, "unpack");
            GuardIntegerArgs(g, str);   // outermost: the caps above see only finite, int-range values
            var origToString = g.Get("tostring");
            g.Set("tostring", DynValue.NewCallback((ctx, args) =>
            {
                var v = args.Count > 0 ? args[0] : DynValue.Nil;
                switch (v.Type)
                {
                    case DataType.Table: return DynValue.NewString("table");
                    case DataType.Function: case DataType.ClrFunction: return DynValue.NewString("function");
                    case DataType.Thread: return DynValue.NewString("thread");
                    case DataType.UserData: return DynValue.NewString("userdata");
                    default: return origToString.Callback.Invoke(ctx, args.GetArray());
                }
            }, "tostring"));

            var loop = Script.DoString(Setup, null, "=setup");
            _co = Script.CreateCoroutine(loop);
        }

        private static readonly Regex FormatSpec = new Regex(@"%[-+ #0]*([0-9]*)(?:\.([0-9]*))?[a-zA-Z%]", RegexOptions.CultureInvariant);

        private static bool FormatTooWide(string fmt)
        {
            foreach (Match m in FormatSpec.Matches(fmt))
            {
                if (m.Groups[1].Value.Length > 2 || m.Groups[2].Value.Length > 2) return true;
            }
            return false;
        }

        private delegate DynValue Wrapped(ScriptExecutionContext ctx, CallbackArguments args, Func<ScriptExecutionContext, CallbackArguments, DynValue> orig);

        private static void Wrap(Table t, string name, Wrapped w)
        {
            var o = t.Get(name);
            if (o.Type != DataType.ClrFunction) return;
            Func<ScriptExecutionContext, CallbackArguments, DynValue> orig = (c, a) => o.Callback.Invoke(c, a.GetArray());
            t.Set(name, DynValue.NewCallback((ctx, args) => w(ctx, args, orig), name));
        }

        private void WrapGlobal(Table g, string name)
        {
            if (g.Get(name).Type == DataType.ClrFunction) WrapUnpack(g, name);
        }

        private static void WrapUnpack(Table t, string name)
        {
            // i and j are already finite and within the int range (GuardIntegerArgs runs first)
            Wrap(t, name, (ctx, args, orig) =>
            {
                double i = args.Count > 1 && args[1].Type == DataType.Number ? args[1].Number : 1;
                double j;
                if (args.Count > 2 && args[2].Type == DataType.Number) j = args[2].Number;
                else j = args.Count > 0 && args[0].Type == DataType.Table ? args[0].Table.Length : 0;
                if (j - i + 1 > MaxUnpack) throw new ScriptRuntimeException("unpack できるのは" + MaxUnpack + "個までです");
                // Lua: nothing when j < i (MoonSharp would allocate an array of negative length: OverflowException)
                if (Math.Floor(j) < Math.Floor(i) && args.Count > 0 && args[0].Type == DataType.Table) return DynValue.Void;
                return orig(ctx, args);
            });
        }

        // ------------------------------------------------------------------ numbers into the standard library (REQ-0030)

        /// <summary>Argument positions (0-based) of the standard functions that MoonSharp turns into an integer with a
        /// plain C# cast — a cast of nan, ±infinity or a value beyond the int range differs between platforms (and some
        /// of them throw: string.rep, unpack, string.format %c). (lib, name, positions; -1 = every argument.)</summary>
        private static readonly (string lib, string name, int[] pos)[] IntegerArgs =
        {
            ("string", "sub", new[] { 1, 2 }), ("string", "byte", new[] { 1, 2 }), ("string", "unicode", new[] { 1, 2 }),
            ("string", "char", new[] { -1 }), ("string", "rep", new[] { 1 }), ("string", "find", new[] { 2 }),
            ("string", "match", new[] { 2 }), ("string", "gsub", new[] { 3 }),
            ("table", "insert", new[] { 1 }), ("table", "remove", new[] { 1 }), ("table", "concat", new[] { 2, 3 }),
            ("table", "unpack", new[] { 1, 2 }), (null, "unpack", new[] { 1, 2 }), (null, "select", new[] { 0 }),
            (null, "tonumber", new[] { 1 }),
        };

        private static readonly string[] Bit32Functions = { "arshift", "band", "bnot", "bor", "btest", "bxor", "extract", "lrotate", "lshift", "replace", "rrotate", "rshift" };

        private static void GuardIntegerArgs(Table g, Table str)
        {
            foreach (var (lib, name, pos) in IntegerArgs)
            {
                var t = lib == null ? g : lib == "string" ? str : g.Get(lib).Type == DataType.Table ? g.Get(lib).Table : null;
                if (t == null) continue;
                string display = lib == null ? name : lib + "." + name;
                bool insert = lib == "table" && name == "insert";
                bool select = lib == null && name == "select";
                Wrap(t, name, (ctx, args, orig) =>
                {
                    var a = args.GetArray();
                    foreach (int p in pos)
                    {
                        if (p < 0) { for (int k = 0; k < a.Length; k++) a[k] = IntegerArg(a[k], display, k); continue; }
                        if (p >= a.Length) continue;
                        if (insert && a.Length < 3) continue;                 // table.insert(t, v): v is a value, not a position
                        if (select && a[p].Type == DataType.String) continue; // select('#', …)
                        a[p] = IntegerArg(a[p], display, p);
                    }
                    return orig(ctx, new CallbackArguments(a, args.IsMethodCall));
                });
            }
            var bit = g.Get("bit32");
            if (bit.Type == DataType.Table)
                foreach (var name in Bit32Functions)
                {
                    string display = "bit32." + name;
                    Wrap(bit.Table, name, (ctx, args, orig) =>
                    {
                        var a = args.GetArray();
                        for (int k = 0; k < a.Length; k++)
                            if (a[k].Type == DataType.Number && !LuaNumbers.IsFinite(a[k].Number))
                                throw new ScriptRuntimeException(LuaNumbers.NonFiniteMessage(display + " の" + Ordinal(k), a[k].Number));
                        return orig(ctx, new CallbackArguments(a, args.IsMethodCall));
                    });
                }
            // tonumber: a decimal text too large for a double is not a number (CoreCLR would give ±infinity, Mono nil)
            Wrap(g, "tonumber", (ctx, args, orig) =>
            {
                if (args.Count > 0 && args[0].Type == DataType.String && (args.Count < 2 || args[1].IsNil() || (args[1].Type == DataType.Number && args[1].Number == 10))
                    && LuaNumbers.DecimalOverflows(args[0].String)) return DynValue.Nil;
                return orig(ctx, args);
            });
            // string.format: integer conversions get finite values within the 64-bit range, %c a character code
            Wrap(str, "format", (ctx, args, orig) =>
            {
                if (args.Count > 0 && args[0].Type == DataType.String) CheckFormatArgs(args[0].String, args);
                return orig(ctx, args);
            });
        }

        private static string Ordinal(int k) => (k + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + "つめ";

        /// <summary>A number (or a numeric text) in an integer position: nan/±infinity → student error; a value beyond the
        /// int range → the nearest int (Lua: an index past the end is past the end). Other values pass unchanged.</summary>
        private static DynValue IntegerArg(DynValue v, string display, int k)
        {
            double d;
            if (v.Type == DataType.Number) d = v.Number;
            else if (v.Type == DataType.String && LuaNumbers.LooksNumeric(v.String))
            {
                if (LuaNumbers.DecimalOverflows(v.String)) throw new ScriptRuntimeException(display + " の" + Ordinal(k) + "の数が大きすぎます（\"" + v.String.Trim() + "\"）");
                return v;   // MoonSharp converts it; a non-overflowing decimal text is finite on every runtime
            }
            else return v;
            if (!LuaNumbers.IsFinite(d)) throw new ScriptRuntimeException(LuaNumbers.NonFiniteMessage(display + " の" + Ordinal(k), d));
            if (d > int.MaxValue) return DynValue.NewNumber(int.MaxValue);
            if (d < int.MinValue) return DynValue.NewNumber(int.MinValue);
            return v;
        }

        private static readonly Regex FormatConv = new Regex(@"%[-+ #0]*[0-9]*(?:\.[0-9]*)?([a-zA-Z%])", RegexOptions.CultureInvariant);

        /// <summary>string.format: %d %i %u %o %x %X %c take an integer (MoonSharp casts to long / char).</summary>
        private static void CheckFormatArgs(string fmt, CallbackArguments args)
        {
            int argi = 1;
            foreach (Match m in FormatConv.Matches(fmt))
            {
                char c = m.Groups[1].Value[0];
                if (c == '%') continue;
                int k = argi++;
                if (k >= args.Count) break;
                var v = args[k];
                if (v.Type != DataType.Number) continue;
                double d = v.Number;
                bool integer = c == 'd' || c == 'i' || c == 'u' || c == 'o' || c == 'x' || c == 'X' || c == 'c';
                if (!integer) continue;   // %f %g %e %s print Infinity / NaN as text: allowed
                string what = "string.format の %" + c + "（" + Ordinal(k) + "）";
                if (!LuaNumbers.IsFinite(d)) throw new ScriptRuntimeException(LuaNumbers.NonFiniteMessage(what, d));
                if (c == 'c' && (d < 0 || d >= 65536)) throw new ScriptRuntimeException(what + "は 0〜65535 の文字の番号です（" + LuaNumbers.Text(d) + "）");
                if (d >= 9223372036854775807.0 || d < -9223372036854775808.0) throw new ScriptRuntimeException(what + "の数が大きすぎます（" + LuaNumbers.Text(d) + "）");
            }
        }

        // ------------------------------------------------------------------ number literals in the source (REQ-0030)

        /// <summary>
        /// A decimal number literal too large for a double (e.g. <c>1e999</c>) is a load error on every runtime. Reason:
        /// MoonSharp parses it with the runtime's double parser — CoreCLR gives infinity, Unity's Mono throws ("malformed
        /// number") — so the server would run a script the cabinet refuses. Strings and comments are skipped.
        /// </summary>
        public static void CheckNumberLiterals(string src, string chunkName)
        {
            int i = 0, line = 1, lineStart = 0, n = src.Length;
            while (i < n)
            {
                char c = src[i];
                if (c == '\n') { line++; lineStart = i + 1; i++; continue; }
                if (c == '-' && i + 1 < n && src[i + 1] == '-')
                {
                    i += 2;
                    int lvl = LongBracket(src, i);
                    if (lvl >= 0) { i = SkipLong(src, i, lvl, ref line, ref lineStart); continue; }
                    while (i < n && src[i] != '\n') i++;
                    continue;
                }
                if (c == '[') { int lvl = LongBracket(src, i); if (lvl >= 0) { i = SkipLong(src, i, lvl, ref line, ref lineStart); continue; } i++; continue; }
                if (c == '"' || c == '\'')
                {
                    i++;
                    while (i < n && src[i] != c && src[i] != '\n')
                    {
                        if (src[i] == '\\' && i + 1 < n) { if (src[i + 1] == '\n') { line++; lineStart = i + 2; } i++; }
                        i++;
                    }
                    i++;
                    continue;
                }
                if (MoonSharp.Interpreter.Tensei.LuaChars.IsLetter(c) || c == '_' || c > 127)   // REQ-0031: the lexer's fixed tables
                {
                    while (i < n && (MoonSharp.Interpreter.Tensei.LuaChars.IsLetterOrDigit(src[i]) || src[i] == '_' || src[i] > 127)) i++;
                    continue;
                }
                bool startsNumber = (c >= '0' && c <= '9') || (c == '.' && i + 1 < n && src[i + 1] >= '0' && src[i + 1] <= '9');
                if (startsNumber)
                {
                    int s = i;
                    bool hex = c == '0' && i + 1 < n && (src[i + 1] == 'x' || src[i + 1] == 'X');
                    while (i < n)
                    {
                        char d = src[i];
                        if (char.IsLetterOrDigit(d) || d == '.') { i++; continue; }
                        if ((d == '+' || d == '-') && i > s && (hex ? (src[i - 1] == 'p' || src[i - 1] == 'P') : (src[i - 1] == 'e' || src[i - 1] == 'E'))) { i++; continue; }
                        break;
                    }
                    string lit = src.Substring(s, i - s);
                    if (!hex && LuaNumbers.DecimalOverflows(lit))
                        throw new ScriptRuntimeException(chunkName + ":(" + line + "," + (s - lineStart) + "-" + (i - lineStart - 1) + "): 数が大きすぎます: " + lit
                            + "（無限大になる数は書けません。とても大きい数には math.huge を使います）");
                    continue;
                }
                i++;
            }
        }

        /// <summary>Level of a long bracket <c>[==[</c> starting at i, or -1.</summary>
        private static int LongBracket(string s, int i)
        {
            if (i >= s.Length || s[i] != '[') return -1;
            int j = i + 1, lvl = 0;
            while (j < s.Length && s[j] == '=') { lvl++; j++; }
            return j < s.Length && s[j] == '[' ? lvl : -1;
        }

        private static int SkipLong(string s, int i, int lvl, ref int line, ref int lineStart)
        {
            string close = "]" + new string('=', lvl) + "]";
            int j = i + lvl + 2;
            int end = s.IndexOf(close, j, StringComparison.Ordinal);
            if (end < 0) end = s.Length; else end += close.Length;
            for (int k = j; k < end && k < s.Length; k++) if (s[k] == '\n') { line++; lineStart = k + 1; }
            return end;
        }

        /// <summary>Compile only (syntax errors throw <see cref="SyntaxErrorException"/>).</summary>
        public DynValue Compile(string source, string chunkName)
        {
            CheckNumberLiterals(source ?? "", chunkName);
            return Script.LoadString(source, null, chunkName);
        }

        /// <summary>
        /// Run <paramref name="f"/>(a, b, c) through the dispatcher with the instruction limit. Throws
        /// <see cref="ScriptRuntimeException"/> (Lua errors), <see cref="LuaLimitException"/> (limits). After any throw
        /// the runtime must not be used again (the caller disables the script).
        /// </summary>
        public DynValue Call(DynValue f, DynValue a, DynValue b, DynValue c, int instrLimit = 0)
        {
            int limit = instrLimit > 0 ? instrLimit : _instrLimit;
            var co = _co.Coroutine;
            long startAlloc = GC.GetAllocatedBytesForCurrentThread();
            co.AutoYieldCounter = Slice;
            DynValue r;
            try
            {
                r = co.Resume(f, a ?? DynValue.Nil, b ?? DynValue.Nil, c ?? DynValue.Nil);
                long used = Slice;
                while (co.State == CoroutineState.ForceSuspended)
                {
                    if (used >= limit) throw new LuaLimitException(TooLong);
                    if (GC.GetAllocatedBytesForCurrentThread() - startAlloc > AllocationGuardBytes) throw new LuaLimitException(TooLong + "（メモリ）");
                    co.AutoYieldCounter = Slice;
                    r = co.Resume();
                    used += Slice;
                }
            }
            catch (OutOfMemoryException) { throw new LuaLimitException(TooLong + "（メモリ）"); }
            catch (InsufficientExecutionStackException) { throw new LuaLimitException(TooLong + "（再帰）"); }
            if (GC.GetAllocatedBytesForCurrentThread() - startAlloc > AllocationGuardBytes) throw new LuaLimitException(TooLong + "（メモリ）");
            if (co.State == CoroutineState.Dead) throw new ScriptRuntimeException("スクリプトが終了しました");
            return r;
        }

        /// <summary>Lua number from an exact decimal param: unscaled / 10^scale (one correctly rounded IEEE division).</summary>
        public static double DecimalToDouble(decimal d)
        {
            int[] bits = decimal.GetBits(d);
            int scale = (bits[3] >> 16) & 0xFF;
            bool neg = bits[3] < 0;
            ulong lo = (uint)bits[0] | ((ulong)(uint)bits[1] << 32);
            if (bits[2] != 0 || lo > (1UL << 53)) return (double)d; // never for schema-valid params (≤ 1000, ≤ 2 decimals)
            double v = lo;
            if (scale > 0) v /= Pow10[scale];
            return neg ? -v : v;
        }

        private static readonly double[] Pow10 =
        {
            1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
            1e23, 1e24, 1e25, 1e26, 1e27, 1e28,
        };

        /// <summary>Line-decorated, length-limited error text.</summary>
        public static string Message(Exception ex)
        {
            string m;
            if (ex is InterpreterException ie) m = ie.DecoratedMessage ?? ie.Message;
            else m = ex.Message;
            m = (m ?? "").Replace("\r", " ").Replace("\n", " ");
            return SimWorld.TruncateChars(m, 200);
        }
    }
}
