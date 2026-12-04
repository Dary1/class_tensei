// Disable warnings about XML documentation
#pragma warning disable 1591

// class_tensei patch (REQ-0031): rewritten after the Lua 5.2 manual §6.7 / lbitlib.c (see TENSEI-PATCHES.md).
// Upstream converted with (uint)/(int) casts of doubles (negative and out-of-range values depend on the CPU / runtime),
// shifted with C#'s 5-bit masked shift counts (lshift(1, 33) was 2, Lua: 0), returned arshift signed and refused
// extract/replace fields reaching bit 31. Now: every operand is reduced modulo 2^32 exactly (ToUnsigned), displacements
// and fields are truncated with saturation, results are in [0, 2^32 - 1] as in Lua.

using System;
using MoonSharp.Interpreter.Tensei;

namespace MoonSharp.Interpreter.CoreLib
{
	/// <summary>
	/// Class implementing bit32 Lua functions
	/// </summary>
	[MoonSharpModule(Namespace = "bit32")]
	public class Bit32Module
	{
		const double TwoPow32 = 4294967296.0;

		/// <summary>
		/// Lua 5.2: "each argument is normalized to the remainder of its division by 2^32 and truncated to an integer".
		/// The remainder is the IEEE remainder (quotient rounded to even, computed exactly), truncated toward zero, then
		/// taken modulo 2^32 — for integers exactly x mod 2^32; for fractions the result upstream gave on x64 CoreCLR.
		/// NaN / infinity never get here (the sandbox refuses them with a student error).
		/// </summary>
		public static uint ToUnsigned(double d)
		{
			if (double.IsNaN(d) || double.IsInfinity(d)) return 0;
			double a = Math.Abs(d);
			if (a >= 9007199254740992.0)
			{
				// |d| >= 2^53: d is an integer; reduce exactly through its binary representation
				long bits = BitConverter.DoubleToInt64Bits(a);
				int exp = (int)((bits >> 52) & 0x7FF) - 1075;     // a = mant * 2^exp, exp >= 1
				ulong mant = ((ulong)bits & 0xFFFFFFFFFFFFFUL) | (1UL << 52);
				ulong low = exp >= 32 ? 0 : (uint)(mant << exp);
				return d < 0 ? (uint)(0UL - low) : (uint)low;
			}
			// |d| < 2^53: q = d / 2^32 rounded to nearest even (exact scaling by a power of two), r = d - q * 2^32 exact
			double q = d / TwoPow32;
			double qr = Math.Floor(q);
			double frac = q - qr;
			if (frac > 0.5 || (frac == 0.5 && Math.Floor(qr / 2) * 2 != qr)) qr += 1;
			double r = d - qr * TwoPow32;                        // in [-2^31, 2^31], exact
			long t = (long)r;                                     // toward zero, in range
			return unchecked((uint)t);
		}

		/// <summary>Displacement / field / width arguments: truncated toward zero, saturated at the int range.</summary>
		static long ToDisp(DynValue v) => LuaNumberText.TruncToInt32(v.Number);

		static uint Arg(CallbackArguments args, int i, string fn) => ToUnsigned(args.AsType(i, fn, DataType.Number, false).Number);

		static uint Shift(uint r, long i)
		{
			if (i < 0)
			{
				i = -i;
				return i >= 32 ? 0u : r >> (int)i;
			}
			return i >= 32 ? 0u : r << (int)i;
		}

		static uint Mask(long w) => w >= 32 ? 0xFFFFFFFFu : (1u << (int)w) - 1u;

		static void FieldArgs(CallbackArguments args, int farg, string fn, out int f, out int w)
		{
			long ff = ToDisp(args.AsType(farg, fn, DataType.Number, false));
			DynValue vw = args.AsType(farg + 1, fn, DataType.Number, true);
			long ww = vw.IsNil() ? 1 : ToDisp(vw);
			if (ff < 0) throw new ScriptRuntimeException("bad argument #{1} to '{0}' (field cannot be negative)", fn, farg + 1);
			if (ww <= 0) throw new ScriptRuntimeException("bad argument #{1} to '{0}' (width must be positive)", fn, farg + 2);
			if (ff + ww > 32) throw new ScriptRuntimeException("trying to access non-existent bits");
			f = (int)ff; w = (int)ww;
		}

		public static uint Bitwise(string funcName, CallbackArguments args, Func<uint, uint, uint> accumFunc, uint start)
		{
			uint accum = start;
			for (int i = 0; i < args.Count; i++)
				accum = accumFunc(accum, Arg(args, i, funcName));
			return accum;
		}

		[MoonSharpModuleMethod]
		public static DynValue extract(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			uint v = Arg(args, 0, "extract");
			int f, w;
			FieldArgs(args, 1, "extract", out f, out w);
			return DynValue.NewNumber((v >> f) & Mask(w));
		}

		[MoonSharpModuleMethod]
		public static DynValue replace(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			uint r = Arg(args, 0, "replace");
			uint v = Arg(args, 1, "replace");
			int f, w;
			FieldArgs(args, 2, "replace", out f, out w);
			uint m = Mask(w);
			v &= m;
			return DynValue.NewNumber((r & ~(m << f)) | (v << f));
		}

		[MoonSharpModuleMethod]
		public static DynValue arshift(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			uint r = Arg(args, 0, "arshift");
			long i = ToDisp(args.AsType(1, "arshift", DataType.Number, false));
			if (i < 0 || (r & 0x80000000u) == 0) return DynValue.NewNumber(Shift(r, -i));
			if (i >= 32) return DynValue.NewNumber(0xFFFFFFFFu);
			return DynValue.NewNumber((r >> (int)i) | ~(0xFFFFFFFFu >> (int)i));
		}

		[MoonSharpModuleMethod]
		public static DynValue rshift(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			uint r = Arg(args, 0, "rshift");
			return DynValue.NewNumber(Shift(r, -ToDisp(args.AsType(1, "rshift", DataType.Number, false))));
		}

		[MoonSharpModuleMethod]
		public static DynValue lshift(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			uint r = Arg(args, 0, "lshift");
			return DynValue.NewNumber(Shift(r, ToDisp(args.AsType(1, "lshift", DataType.Number, false))));
		}

		[MoonSharpModuleMethod]
		public static DynValue band(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			return DynValue.NewNumber(Bitwise("band", args, (x, y) => x & y, 0xFFFFFFFFu));
		}

		[MoonSharpModuleMethod]
		public static DynValue btest(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			return DynValue.NewBoolean(0 != Bitwise("btest", args, (x, y) => x & y, 0xFFFFFFFFu));
		}

		[MoonSharpModuleMethod]
		public static DynValue bor(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			return DynValue.NewNumber(Bitwise("bor", args, (x, y) => x | y, 0u));
		}

		[MoonSharpModuleMethod]
		public static DynValue bnot(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			return DynValue.NewNumber(~Arg(args, 0, "bnot"));
		}

		[MoonSharpModuleMethod]
		public static DynValue bxor(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			return DynValue.NewNumber(Bitwise("bxor", args, (x, y) => x ^ y, 0u));
		}

		static DynValue Rotate(CallbackArguments args, string fn, bool right)
		{
			uint r = Arg(args, 0, fn);
			long i = ToDisp(args.AsType(1, fn, DataType.Number, false));
			if (right) i = -i;
			int s = (int)(i & 31);
			return DynValue.NewNumber(s == 0 ? r : (r << s) | (r >> (32 - s)));
		}

		[MoonSharpModuleMethod]
		public static DynValue lrotate(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			return Rotate(args, "lrotate", false);
		}

		[MoonSharpModuleMethod]
		public static DynValue rrotate(ScriptExecutionContext executionContext, CallbackArguments args)
		{
			return Rotate(args, "rrotate", true);
		}
	}
}
