// class_tensei patch (REQ-0031) — not part of upstream MoonSharp. See TENSEI-PATCHES.md.
//
// Number <-> text for Lua, independent of the .NET runtime: no double.ToString / double.Parse / Math.Pow / culture is
// used. Doubles are taken apart bit by bit (BitConverter.DoubleToInt64Bits) and converted with exact integer arithmetic
// (System.Numerics.BigInteger), rounding to nearest with ties to even on the exact binary value — the result a correct C
// library (glibc) gives, and the same on CoreCLR, Mono and every CPU.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace MoonSharp.Interpreter.Tensei
{
	/// <summary>Lua 5.2 number formatting and parsing (tostring = "%.14g", string.format's numeric conversions,
	/// tonumber / arithmetic coercion / number literals) implemented with exact integer arithmetic.</summary>
	public static class LuaNumberText
	{
		/// <summary>Text of ±infinity and nan: MoonSharp's words, the same on every runtime (C Lua prints "inf"/"nan").</summary>
		public const string PosInf = "Infinity", NegInf = "-Infinity", NaN = "NaN";

		// ------------------------------------------------------------------------------------------- number → text

		/// <summary>tostring(x), "" .. x, %s, table.concat, error(x): Lua 5.2 LUAI_NUMFFORMAT "%.14g".</summary>
		public static string ToLuaString(double d)
		{
			if (double.IsNaN(d)) return NaN;
			if (double.IsInfinity(d)) return d > 0 ? PosInf : NegInf;
			// fast path: integers below 10^14 print all their digits under %.14g
			if (d == Math.Floor(d) && d > -1e14 && d < 1e14)
			{
				long l = (long)d;     // exact: |d| < 10^14
				if (l == 0) return IsNegative(d) ? "-0" : "0";
				var sb0 = new StringBuilder(16);
				if (l < 0) { sb0.Append('-'); l = -l; }
				AppendU64(sb0, (ulong)l, 1);
				return sb0.ToString();
			}
			return FormatFloat('g', false, false, false, false, false, 0, 14, d);
		}

		/// <summary>One string.format conversion of a number: <paramref name="spec"/> is the conversion as KopiLua's
		/// scanformat cut it ("%-08.3f", length modifiers allowed), <paramref name="value"/> the argument.</summary>
		public static string Format(string spec, double value)
		{
			bool minus = false, plus = false, space = false, alt = false, zero = false;
			int i = 1, n = spec.Length;
			for (; i < n; i++)
			{
				char c = spec[i];
				if (c == '-') minus = true;
				else if (c == '+') plus = true;
				else if (c == ' ') space = true;
				else if (c == '#') alt = true;
				else if (c == '0') zero = true;
				else break;
			}
			int width = 0;
			while (i < n && spec[i] >= '0' && spec[i] <= '9') width = width * 10 + (spec[i++] - '0');
			int prec = -1;
			if (i < n && spec[i] == '.')
			{
				i++; prec = 0;
				while (i < n && spec[i] >= '0' && spec[i] <= '9') prec = prec * 10 + (spec[i++] - '0');
			}
			char conv = spec[n - 1];
			switch (conv)
			{
				case 'd': case 'i': case 'o': case 'u': case 'x': case 'X':
					return FormatInteger(conv, minus, plus, space, alt, zero, width, prec, TruncToInt64(value));
				case 'c':
					return Pad(((char)(ushort)TruncToInt64(value)).ToString(), width, minus, false, 0);
				case 'e': case 'E': case 'f': case 'F': case 'g': case 'G':
					return FormatFloat(conv, minus, plus, space, alt, zero, width, prec, value);
				default:
					throw new ArgumentException("conversion " + conv);
			}
		}

		/// <summary>%s: precision cuts, width pads (C semantics).</summary>
		public static string FormatString(string spec, string s)
		{
			bool minus = false;
			int i = 1, n = spec.Length;
			for (; i < n && "-+ #0".IndexOf(spec[i]) >= 0; i++) if (spec[i] == '-') minus = true;
			int width = 0;
			while (i < n && spec[i] >= '0' && spec[i] <= '9') width = width * 10 + (spec[i++] - '0');
			if (i < n && spec[i] == '.')
			{
				i++;
				int prec = 0;
				while (i < n && spec[i] >= '0' && spec[i] <= '9') prec = prec * 10 + (spec[i++] - '0');
				if (s.Length > prec) s = s.Substring(0, prec);
			}
			return Pad(s, width, minus, false, 0);
		}

		/// <summary>Truncation toward zero, saturated at the Int64 range (nan → 0): no undefined float→int cast.</summary>
		public static long TruncToInt64(double d)
		{
			if (double.IsNaN(d)) return 0;
			if (d >= 9223372036854775807.0) return long.MaxValue;
			if (d <= -9223372036854775808.0) return long.MinValue;
			return (long)d;
		}

		/// <summary>Truncation toward zero, saturated at the Int32 range (nan → 0).</summary>
		public static int TruncToInt32(double d)
		{
			if (double.IsNaN(d)) return 0;
			if (d >= 2147483647.0) return int.MaxValue;
			if (d <= -2147483648.0) return int.MinValue;
			return (int)d;
		}

		private static string FormatInteger(char conv, bool minus, bool plus, bool space, bool alt, bool zero, int width, int prec, long v)
		{
			bool neg = false;
			string digits;
			ulong u;
			if (conv == 'd' || conv == 'i')
			{
				neg = v < 0;
				u = neg ? (ulong)(-(v + 1)) + 1 : (ulong)v;
				digits = Radix(u, 10, false);
			}
			else
			{
				u = unchecked((ulong)v);
				digits = Radix(u, conv == 'o' ? 8 : conv == 'u' ? 10 : 16, conv == 'X');
			}
			if (prec >= 0)
			{
				if (prec == 0 && u == 0) digits = "";
				if (digits.Length < prec) digits = new string('0', prec - digits.Length) + digits;
			}
			string prefix = "";
			if (conv == 'o' && alt && !digits.StartsWith("0", StringComparison.Ordinal)) digits = "0" + digits;
			if ((conv == 'x' || conv == 'X') && alt && u != 0) prefix = conv == 'x' ? "0x" : "0X";
			string sign = neg ? "-" : (conv == 'd' || conv == 'i') && plus ? "+" : (conv == 'd' || conv == 'i') && space ? " " : "";
			return Pad(sign + prefix + digits, width, minus, zero && prec < 0, sign.Length + prefix.Length);
		}

		private static string Radix(ulong u, int radix, bool upper)
		{
			if (u == 0) return "0";
			var buf = new char[64];
			int p = 64;
			string dig = upper ? "0123456789ABCDEF" : "0123456789abcdef";
			while (u != 0) { buf[--p] = dig[(int)(u % (ulong)radix)]; u /= (ulong)radix; }
			return new string(buf, p, 64 - p);
		}

		/// <summary>Width padding: spaces on the left (right with '-'), or zeros after the sign/prefix.</summary>
		private static string Pad(string body, int width, bool left, bool zeros, int headLen)
		{
			if (body.Length >= width) return body;
			int fill = width - body.Length;
			if (left) return body + new string(' ', fill);
			if (zeros) return body.Substring(0, headLen) + new string('0', fill) + body.Substring(headLen);
			return new string(' ', fill) + body;
		}

		private static string FormatFloat(char conv, bool minus, bool plus, bool space, bool alt, bool zero, int width, int prec, double d)
		{
			bool neg = IsNegative(d);
			if (double.IsNaN(d) || double.IsInfinity(d))
			{
				string w = double.IsNaN(d) ? NaN : neg ? NegInf : plus ? "+" + PosInf : space ? " " + PosInf : PosInf;
				return Pad(w, width, minus, false, 0);
			}
			if (prec < 0) prec = 6;
			bool upper = conv == 'E' || conv == 'G' || conv == 'F';
			string body;
			switch (conv)
			{
				case 'f': case 'F': body = FixedText(d, prec, alt); break;
				case 'e': case 'E': body = ExpText(d, prec, alt, upper); break;
				default: body = GeneralText(d, prec, alt, upper); break;
			}
			string sign = neg ? "-" : plus ? "+" : space ? " " : "";
			return Pad(sign + body, width, minus, zero, sign.Length);
		}

		private static bool IsNegative(double d) => BitConverter.DoubleToInt64Bits(d) < 0;

		/// <summary>%f of |d|: exact value rounded to <paramref name="prec"/> decimals (ties to even).</summary>
		private static string FixedText(double d, int prec, bool alt)
		{
			string digits = Digits(ScaledRound(d, prec));
			if (digits.Length <= prec) digits = new string('0', prec + 1 - digits.Length) + digits;
			int ip = digits.Length - prec;
			var sb = new StringBuilder(digits.Length + 2);
			sb.Append(digits, 0, ip);
			if (prec > 0 || alt) sb.Append('.');
			sb.Append(digits, ip, prec);
			return sb.ToString();
		}

		/// <summary>%e of |d|.</summary>
		private static string ExpText(double d, int prec, bool alt, bool upper)
		{
			int x;
			string digits = SignificantDigits(d, prec + 1, out x);
			var sb = new StringBuilder(prec + 8);
			sb.Append(digits[0]);
			if (prec > 0 || alt) sb.Append('.');
			sb.Append(digits, 1, prec);
			AppendExponent(sb, x, upper);
			return sb.ToString();
		}

		/// <summary>%g of |d| (C99 7.19.6.1): P significant digits, style f when P &gt; X ≥ -4, trailing zeros removed
		/// unless '#'.</summary>
		private static string GeneralText(double d, int prec, bool alt, bool upper)
		{
			int p = prec == 0 ? 1 : prec;
			int x;
			string digits = SignificantDigits(d, p, out x);
			var sb = new StringBuilder(p + 8);
			if (p > x && x >= -4)
			{
				// style f with precision p - 1 - x: the same p significant digits
				if (x >= 0)
				{
					sb.Append(digits, 0, x + 1);
					if (p - 1 - x > 0 || alt) sb.Append('.');
					sb.Append(digits, x + 1, p - 1 - x);
				}
				else
				{
					sb.Append('0');
					sb.Append('.');
					sb.Append('0', -x - 1);
					sb.Append(digits);
				}
				if (!alt) StripZeros(sb, false);
			}
			else
			{
				sb.Append(digits[0]);
				if (p > 1 || alt) sb.Append('.');
				sb.Append(digits, 1, p - 1);
				if (!alt) StripZeros(sb, false);
				AppendExponent(sb, x, upper);
			}
			return sb.ToString();
		}

		private static void StripZeros(StringBuilder sb, bool unused)
		{
			int dot = -1;
			for (int i = 0; i < sb.Length; i++) if (sb[i] == '.') { dot = i; break; }
			if (dot < 0) return;
			int end = sb.Length;
			while (end > dot + 1 && sb[end - 1] == '0') end--;
			if (end == dot + 1) end = dot;
			sb.Length = end;
		}

		private static void AppendExponent(StringBuilder sb, int x, bool upper)
		{
			sb.Append(upper ? 'E' : 'e');
			sb.Append(x < 0 ? '-' : '+');
			int a = x < 0 ? -x : x;
			if (a < 10) sb.Append('0');
			AppendU64(sb, (ulong)a, 1);
		}

		/// <summary><paramref name="count"/> significant decimal digits of |d| rounded (ties to even) and the decimal
		/// exponent <paramref name="x"/> of the first one (after rounding). Zero gives zeros and x = 0.</summary>
		private static string SignificantDigits(double d, int count, out int x)
		{
			ulong mant; int exp;
			Decompose(d, out mant, out exp);
			if (mant == 0) { x = 0; return new string('0', count); }
			int bitlen = BitLength(mant) + exp;          // 2^(bitlen-1) <= |d| < 2^bitlen
			x = (int)Math.Floor((bitlen - 1) * 0.30102999566398120);   // estimate of floor(log10 |d|), off by at most one
			BigInteger lo = BigInteger.Pow(10, count - 1), hi = lo * 10;
			for (int guard = 0; guard < 4; guard++)
			{
				BigInteger n = ScaledRound(d, count - 1 - x);
				if (n >= hi) { x++; continue; }
				if (n < lo) { x--; continue; }
				return Digits(n);
			}
			throw new InvalidOperationException("digit generation");   // unreachable
		}

		/// <summary>round(|d| · 10^k), ties to even, exactly.</summary>
		private static BigInteger ScaledRound(double d, int k)
		{
			ulong mant; int exp;
			Decompose(d, out mant, out exp);
			BigInteger num = mant, den = BigInteger.One;
			if (exp >= 0) num <<= exp; else den <<= -exp;
			if (k >= 0) num *= BigInteger.Pow(10, k); else den *= BigInteger.Pow(10, -k);
			BigInteger rem;
			BigInteger q = BigInteger.DivRem(num, den, out rem);
			BigInteger twice = rem << 1;
			int c = twice.CompareTo(den);
			if (c > 0 || (c == 0 && !q.IsEven)) q += 1;
			return q;
		}

		/// <summary>|d| = mant · 2^exp (finite d).</summary>
		private static void Decompose(double d, out ulong mant, out int exp)
		{
			long bits = BitConverter.DoubleToInt64Bits(d);
			int e = (int)((bits >> 52) & 0x7FF);
			ulong f = (ulong)bits & 0xFFFFFFFFFFFFFUL;
			if (e == 0) { mant = f; exp = -1074; }
			else { mant = f | (1UL << 52); exp = e - 1075; }
		}

		private static int BitLength(ulong v)
		{
			int n = 0;
			while (v != 0) { n++; v >>= 1; }
			return n;
		}

		private static int BitLength(BigInteger v)
		{
			// v > 0; BigInteger has no bit length API in netstandard2.1
			byte[] b = v.ToByteArray();
			int top = b.Length - 1;
			while (top > 0 && b[top] == 0) top--;
			int n = top * 8;
			int t = b[top];
			while (t != 0) { n++; t >>= 1; }
			return n;
		}

		/// <summary>Decimal digits of a non-negative integer, without the runtime's formatter.</summary>
		private static string Digits(BigInteger n)
		{
			if (n.IsZero) return "0";
			var chunks = new List<ulong>();
			BigInteger chunk = new BigInteger(1000000000000000000UL);
			while (n >= chunk)
			{
				BigInteger r;
				n = BigInteger.DivRem(n, chunk, out r);
				chunks.Add((ulong)r);
			}
			var sb = new StringBuilder(chunks.Count * 18 + 20);
			AppendU64(sb, (ulong)n, 1);
			for (int i = chunks.Count - 1; i >= 0; i--) AppendU64(sb, chunks[i], 18);
			return sb.ToString();
		}

		private static void AppendU64(StringBuilder sb, ulong v, int minDigits)
		{
			var buf = new char[20];
			int p = 20;
			do { buf[--p] = (char)('0' + (int)(v % 10)); v /= 10; } while (v != 0);
			while (20 - p < minDigits) buf[--p] = '0';
			sb.Append(buf, p, 20 - p);
		}

		// ------------------------------------------------------------------------------------------- text → number

		private static bool IsCSpace(char c) => c == ' ' || (c >= '\t' && c <= '\r');
		private static bool IsDigit(char c) => c >= '0' && c <= '9';
		private static int HexValue(char c)
		{
			if (c >= '0' && c <= '9') return c - '0';
			if (c >= 'a' && c <= 'f') return c - 'a' + 10;
			if (c >= 'A' && c <= 'F') return c - 'A' + 10;
			return -1;
		}

		/// <summary>
		/// tonumber(s) and arithmetic coercion: Lua 5.2 luaO_str2d — text containing 'n'/'N' (inf, nan) is not a number;
		/// C-locale spaces around; hexadecimal when it contains 'x'/'X' ([sign] 0x digits [. digits] [p [sign] digits]),
		/// otherwise C strtod's decimal grammar. Correctly rounded. A value too large for a double is not a number
		/// (REQ-0030: Unity's Mono refused it, CoreCLR gave infinity). Returns false when it is not a number.
		/// </summary>
		public static bool TryParse(string s, out double result)
		{
			result = 0;
			if (s == null) return false;
			if (s.IndexOf('n') >= 0 || s.IndexOf('N') >= 0) return false;
			int i = 0, end = s.Length;
			while (i < end && IsCSpace(s[i])) i++;
			while (end > i && IsCSpace(s[end - 1])) end--;
			if (i >= end) return false;
			bool hex = false;
			for (int k = i; k < end; k++) if (s[k] == 'x' || s[k] == 'X') { hex = true; break; }
			return hex ? ParseHex(s, i, end, true, out result) : ParseDecimal(s, i, end, true, out result);
		}

		/// <summary>A decimal number literal as MoonSharp's lexer cuts it (no sign, no spaces).</summary>
		public static bool TryParseDecimalLiteral(string s, out double result) => ParseDecimal(s, 0, s.Length, false, out result);

		/// <summary>A hexadecimal float literal (0x…[.…][p…]) as MoonSharp's lexer cuts it.</summary>
		public static bool TryParseHexFloatLiteral(string s, out double result) => ParseHex(s, 0, s.Length, false, out result);

		/// <summary>A hexadecimal integer literal (0x…): at most 64 bits as before (else false), correctly rounded.</summary>
		public static bool TryParseHexIntegerLiteral(string s, out double result)
		{
			result = 0;
			if (s.Length < 3 || s[0] != '0' || (s[1] != 'x' && s[1] != 'X')) return false;
			BigInteger m = BigInteger.Zero;
			for (int k = 2; k < s.Length; k++)
			{
				int h = HexValue(s[k]);
				if (h < 0) return false;
				m = (m << 4) + h;
			}
			if (m > ulong.MaxValue) return false;
			return RatioToDouble(m, BigInteger.One, false, out result);
		}

		private const int MaxSignificantDigits = 800;

		private static bool ParseDecimal(string s, int i, int end, bool allowSign, out double result)
		{
			result = 0;
			bool neg = false;
			if (i < end && (s[i] == '+' || s[i] == '-'))
			{
				if (!allowSign) return false;
				neg = s[i] == '-';
				i++;
			}
			BigInteger m = BigInteger.Zero;
			int sig = 0, digitsSeen = 0;
			long exp10 = 0;
			bool sticky = false;
			while (i < end && IsDigit(s[i]))
			{
				Accumulate(ref m, ref sig, ref sticky, s[i] - '0', out bool dropped);
				if (dropped) exp10++;
				digitsSeen++; i++;
			}
			if (i < end && s[i] == '.')
			{
				i++;
				while (i < end && IsDigit(s[i]))
				{
					Accumulate(ref m, ref sig, ref sticky, s[i] - '0', out bool dropped);
					if (!dropped) exp10--;
					digitsSeen++; i++;
				}
			}
			if (digitsSeen == 0) return false;
			if (i < end && (s[i] == 'e' || s[i] == 'E'))
			{
				i++;
				bool eneg = false;
				if (i < end && (s[i] == '+' || s[i] == '-')) { eneg = s[i] == '-'; i++; }
				if (i >= end || !IsDigit(s[i])) return false;
				long e = 0;
				while (i < end && IsDigit(s[i])) { if (e < 100000000) e = e * 10 + (s[i] - '0'); i++; }
				exp10 += eneg ? -e : e;
			}
			if (i != end) return false;
			if (sticky) { m = m * 10 + 1; exp10--; }
			double v;
			if (m.IsZero) v = 0;
			else
			{
				long magnitude = DecimalDigitCount(m) + exp10;     // 10^(magnitude-1) <= value < 10^magnitude
				if (magnitude > 310) return false;               // overflow
				if (magnitude < -330) v = 0;                      // below half the smallest subnormal
				else
				{
					BigInteger num = m, den = BigInteger.One;
					if (exp10 >= 0) num *= BigInteger.Pow(10, (int)exp10); else den = BigInteger.Pow(10, (int)-exp10);
					if (!RatioToDouble(num, den, false, out v)) return false;
				}
			}
			result = neg ? -v : v;
			return true;
		}

		/// <summary>Collect a digit: up to <see cref="MaxSignificantDigits"/> significant digits are kept; beyond that
		/// only whether any non-zero digit was dropped (enough for correct rounding: a halfway case of a double has far
		/// fewer significant digits).</summary>
		private static void Accumulate(ref BigInteger m, ref int sig, ref bool sticky, int digit, out bool dropped)
		{
			dropped = false;
			if (sig == 0 && digit == 0) return;          // leading zero: not significant
			if (sig < MaxSignificantDigits) { m = m * 10 + digit; sig++; return; }
			dropped = true;
			if (digit != 0) sticky = true;
		}

		private static long DecimalDigitCount(BigInteger m)
		{
			long n = 0;
			BigInteger chunk = new BigInteger(1000000000000000000UL);
			while (m >= chunk) { m /= chunk; n += 18; }
			ulong r = (ulong)m;
			while (r != 0) { n++; r /= 10; }
			return n;
		}

		private static bool ParseHex(string s, int i, int end, bool allowSign, out double result)
		{
			result = 0;
			bool neg = false;
			if (i < end && (s[i] == '+' || s[i] == '-'))
			{
				if (!allowSign) return false;
				neg = s[i] == '-';
				i++;
			}
			if (end - i < 2 || s[i] != '0' || (s[i + 1] != 'x' && s[i + 1] != 'X')) return false;
			i += 2;
			BigInteger m = BigInteger.Zero;
			int sig = 0, digitsSeen = 0;
			long exp2 = 0;
			bool sticky = false;
			while (i < end && HexValue(s[i]) >= 0)
			{
				HexAccumulate(ref m, ref sig, ref sticky, HexValue(s[i]), out bool dropped);
				if (dropped) exp2 += 4;
				digitsSeen++; i++;
			}
			if (i < end && s[i] == '.')
			{
				i++;
				while (i < end && HexValue(s[i]) >= 0)
				{
					HexAccumulate(ref m, ref sig, ref sticky, HexValue(s[i]), out bool dropped);
					if (!dropped) exp2 -= 4;
					digitsSeen++; i++;
				}
			}
			if (digitsSeen == 0) return false;
			if (i < end && (s[i] == 'p' || s[i] == 'P'))
			{
				i++;
				bool eneg = false;
				if (i < end && (s[i] == '+' || s[i] == '-')) { eneg = s[i] == '-'; i++; }
				if (i >= end || !IsDigit(s[i])) return false;
				long e = 0;
				while (i < end && IsDigit(s[i])) { if (e < 100000000) e = e * 10 + (s[i] - '0'); i++; }
				exp2 += eneg ? -e : e;
			}
			if (i != end) return false;
			if (sticky) { m = (m << 1) + 1; exp2--; }
			double v;
			if (m.IsZero) v = 0;
			else
			{
				long magnitude = BitLength(m) + exp2;
				if (magnitude > 1100) return false;               // overflow
				if (magnitude < -1200) v = 0;
				else
				{
					BigInteger num = m, den = BigInteger.One;
					if (exp2 >= 0) num <<= (int)exp2; else den <<= (int)-exp2;
					if (!RatioToDouble(num, den, false, out v)) return false;
				}
			}
			result = neg ? -v : v;
			return true;
		}

		private static void HexAccumulate(ref BigInteger m, ref int sig, ref bool sticky, int digit, out bool dropped)
		{
			dropped = false;
			if (sig == 0 && digit == 0) return;
			if (sig < 300) { m = (m << 4) + digit; sig++; return; }
			dropped = true;
			if (digit != 0) sticky = true;
		}

		/// <summary>num/den (both &gt; 0) rounded to the nearest double, ties to even, subnormals included. False on
		/// overflow (the rounded value would be 2^1024 or more).</summary>
		private static bool RatioToDouble(BigInteger num, BigInteger den, bool negative, out double result)
		{
			result = 0;
			if (num.IsZero) return true;
			int shift = 56 - (BitLength(num) - BitLength(den));     // quotient in (2^55, 2^57)
			if (shift >= 0) num <<= shift; else den <<= -shift;
			BigInteger rem;
			BigInteger q = BigInteger.DivRem(num, den, out rem);
			bool sticky = !rem.IsZero;
			int qbits = BitLength(q);                               // 56 or 57
			long e = qbits - 1 - (long)shift;                        // |value| in [2^e, 2^(e+1))
			long unit = Math.Max(e - 52, -1074);                     // exponent of the last mantissa bit
			int drop = (int)(unit + shift);                          // bits of q below that unit (>= 3)
			if (drop > qbits + 1) { result = 0; return true; }       // far below the smallest subnormal
			BigInteger m = q >> drop;
			BigInteger low = q - (m << drop);
			BigInteger half = BigInteger.One << (drop - 1);
			int c = low.CompareTo(half);
			if (c > 0 || (c == 0 && (sticky || !m.IsEven))) m += 1;
			if (m == (BigInteger.One << 53)) { m >>= 1; unit++; }
			ulong mm = (ulong)m;
			long bits;
			if (mm < (1UL << 52))
			{
				bits = (long)mm;                                      // subnormal (unit = -1074) or zero
			}
			else
			{
				long biased = unit + 1075;
				if (biased >= 2047) return false;                     // overflow
				bits = (biased << 52) | (long)(mm - (1UL << 52));
			}
			if (negative) bits |= long.MinValue;
			result = BitConverter.Int64BitsToDouble(bits);
			return true;
		}

		// ------------------------------------------------------------------------------------------- tonumber(s, base)

		/// <summary>tonumber(s, base) of Lua 5.2: optional '-', ASCII digits and letters below the base, C-locale spaces
		/// around, accumulated as a double. Returns false when it is not a number.</summary>
		public static bool TryParseBase(string s, int radix, out double result)
		{
			result = 0;
			int i = 0, n = s.Length;
			while (i < n && IsCSpace(s[i])) i++;
			bool neg = false;
			if (i < n && s[i] == '-') { neg = true; i++; }
			if (i >= n || !IsAsciiAlnum(s[i])) return false;
			double acc = 0;
			while (i < n && IsAsciiAlnum(s[i]))
			{
				char c = s[i];
				int digit = IsDigit(c) ? c - '0' : (c >= 'a' ? c - 'a' : c - 'A') + 10;
				if (digit >= radix) break;
				acc = acc * radix + digit;
				i++;
			}
			while (i < n && IsCSpace(s[i])) i++;
			if (i != n) return false;
			result = neg ? -acc : acc;
			return true;
		}

		private static bool IsAsciiAlnum(char c) => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
	}
}
