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
            Wrap(t, name, (ctx, args, orig) =>
            {
                double i = args.Count > 1 && args[1].Type == DataType.Number ? args[1].Number : 1;
                double j;
                if (args.Count > 2 && args[2].Type == DataType.Number) j = args[2].Number;
                else j = args.Count > 0 && args[0].Type == DataType.Table ? args[0].Table.Length : 0;
                if (j - i + 1 > MaxUnpack) throw new ScriptRuntimeException("unpack できるのは" + MaxUnpack + "個までです");
                return orig(ctx, args);
            });
        }

        /// <summary>Compile only (syntax errors throw <see cref="SyntaxErrorException"/>).</summary>
        public DynValue Compile(string source, string chunkName) => Script.LoadString(source, null, chunkName);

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
