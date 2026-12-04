using System;
using System.Globalization;
using System.Text;
using MoonSharp.Interpreter;

namespace Tensei.Library.Lua
{
    /// <summary>
    /// The one place where a Lua number becomes a library number (REQ-0030, 20-lua-api §5 "Numbers from Lua").
    /// Rules: a value that is not a number is an error; infinity and nan (what dividing by zero gives) are a student
    /// error with a Japanese hint; a finite value outside a documented range is clamped by the caller (lua_warn), a value
    /// that cannot be represented at all is an error. Every conversion to an integer here is explicit and saturating:
    /// no out-of-range or nan double ever reaches a C# cast (those are platform-dependent: x64 vs ARM, .NET 8 vs 9).
    /// The texts are produced without double.ToString, so they are identical on CoreCLR and Unity Mono.
    /// Public for the library tests; extensions never see Lua values (they get int fields).
    /// </summary>
    public static class LuaNumbers
    {
        public const string DivideByZeroHint = "割る数が 0 になっていないか確かめてください";

        /// <summary>"me:slow の sec" → "me:slow の sec が無限大（inf）です。0 で割ると無限大になります。…".</summary>
        public static string NonFiniteMessage(string what, double d)
        {
            string w = what + (EndsAscii(what) ? " " : "");
            if (double.IsNaN(d)) return w + "が nan（数ではない値）です。0 を 0 で割ると nan になります。" + DivideByZeroHint;
            return w + "が" + (d < 0 ? "マイナスの無限大（-inf）" : "無限大（inf）") + "です。0 で割ると無限大になります。" + DivideByZeroHint;
        }

        /// <summary>"me:slow の sec" → "me:slow の sec には数が必要です" (+ a hint for a number written as a string).</summary>
        public static string NotANumberMessage(string what, DynValue v)
        {
            string w = what + (EndsAscii(what) ? " " : "");
            string m = w + "には数が必要です";
            if (v != null && v.Type == DataType.String && LooksNumeric(v.String))
                m += "（\"" + Short(v.String) + "\" は文字列です。数は \" で囲まずに書きます）";
            return m;
        }

        /// <summary>A finite number or a student error (type, inf, -inf, nan).</summary>
        public static double Finite(DynValue v, string what)
        {
            if (v == null || v.Type != DataType.Number) throw new ScriptRuntimeException(NotANumberMessage(what, v));
            double d = v.Number;
            if (double.IsNaN(d) || double.IsInfinity(d)) throw new ScriptRuntimeException(NonFiniteMessage(what, d));
            return d;
        }

        public static bool IsFinite(double d) => !double.IsNaN(d) && !double.IsInfinity(d);

        /// <summary>Round half away from zero to int, saturating at the int range. nan → 0 (callers pass finite values).</summary>
        public static int RoundSat(double d)
        {
            if (double.IsNaN(d)) return 0;
            if (d >= 2147483647.0) return int.MaxValue;
            if (d <= -2147483648.0) return int.MinValue;
            return (int)Math.Round(d, MidpointRounding.AwayFromZero);
        }

        /// <summary>Truncate toward zero to int, saturating at the int range. nan → 0 (callers pass finite values).</summary>
        public static int TruncSat(double d)
        {
            if (double.IsNaN(d)) return 0;
            if (d >= 2147483647.0) return int.MaxValue;
            if (d <= -2147483648.0) return int.MinValue;
            return (int)d;
        }

        /// <summary>True if the scaled value fits an int (the library's fields are int).</summary>
        public static bool FitsInt(double scaled) => scaled < 2147483647.5 && scaled > -2147483648.5;

        // ------------------------------------------------------------------ text (messages, me:log)

        /// <summary>
        /// Text of a number for library messages and <c>me:log</c>: at most 2 decimals (half away from zero), from
        /// 1e13 on as mantissa + "E+" exponent like Lua's own text ("1E+17", "1.8E+308"); "Infinity", "-Infinity", "NaN"
        /// like <c>tostring</c>. Integer arithmetic and exact IEEE division only (identical on every runtime).
        /// </summary>
        public static string Text(double d)
        {
            if (double.IsNaN(d)) return "NaN";
            if (double.IsPositiveInfinity(d)) return "Infinity";
            if (double.IsNegativeInfinity(d)) return "-Infinity";
            string sign = d < 0 ? "-" : "";
            double a = Math.Abs(d);
            if (a < 1e13) return TwoDecimals(sign, (long)Math.Round(a * 100.0, MidpointRounding.AwayFromZero));
            int e = 0;
            double m = a;
            while (m >= 10.0) { m /= 10.0; e++; }
            long s = (long)Math.Round(m * 100.0, MidpointRounding.AwayFromZero); // 100 … 1000
            if (s >= 1000) { s /= 10; e++; }
            return TwoDecimals(sign, s) + "E+" + e.ToString(CultureInfo.InvariantCulture);
        }

        private static string TwoDecimals(string sign, long s)
        {
            long ip = s / 100, fp = s % 100;
            if (ip == 0 && fp == 0) sign = "";
            return sign + ip.ToString(CultureInfo.InvariantCulture) + (fp == 0 ? "" : "." + (fp % 10 == 0 ? (fp / 10).ToString(CultureInfo.InvariantCulture) : fp.ToString("00", CultureInfo.InvariantCulture)));
        }

        // ------------------------------------------------------------------ strings that look like numbers

        private static bool EndsAscii(string s) => s.Length > 0 && s[s.Length - 1] < 128;

        private static string Short(string s) => s.Length > 12 ? s.Substring(0, 12) + "…" : s;

        /// <summary>Optional sign, digits with an optional fraction and exponent (surrounding spaces allowed).</summary>
        public static bool LooksNumeric(string s)
        {
            if (s == null) return false;
            s = s.Trim();
            int i = 0;
            if (i < s.Length && (s[i] == '-' || s[i] == '+')) i++;
            int digits = 0;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; digits++; }
            if (i < s.Length && s[i] == '.') { i++; while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; digits++; } }
            if (digits == 0) return false;
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                i++;
                if (i < s.Length && (s[i] == '-' || s[i] == '+')) i++;
                int ed = 0;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; ed++; }
                if (ed == 0) return false;
            }
            return i == s.Length;
        }

        /// <summary>The digits of (MaxValue + half an ulp): a decimal number at or above it rounds to infinity.</summary>
        private const string OverflowDigits = "17976931348623158079372897140530341507993413271003782693617377898044496829276475094664736817905";

        /// <summary>
        /// True if a decimal number text (as <see cref="LooksNumeric"/>) is too large for a double. Decided on the digits,
        /// not by parsing: CoreCLR parses such a text as ±infinity, Unity's Mono refuses it (OverflowException) — so the
        /// sandbox treats it the same way everywhere.
        /// </summary>
        public static bool DecimalOverflows(string s)
        {
            if (!LooksNumeric(s)) return false;
            s = s.Trim();
            int i = 0;
            if (s[i] == '-' || s[i] == '+') i++;
            var sig = new StringBuilder();
            int pointPos = -1, intDigits = 0;
            for (; i < s.Length && s[i] != 'e' && s[i] != 'E'; i++)
            {
                if (s[i] == '.') { pointPos = intDigits; continue; }
                sig.Append(s[i]);
                intDigits++;
            }
            if (pointPos < 0) pointPos = intDigits;
            long exp = 0;
            if (i < s.Length)
            {
                i++;
                bool neg = s[i] == '-';
                if (s[i] == '-' || s[i] == '+') i++;
                for (; i < s.Length; i++) { exp = exp * 10 + (s[i] - '0'); if (exp > 100000) exp = 100000; }
                if (neg) exp = -exp;
            }
            string digits = sig.ToString();
            int lead = 0;
            while (lead < digits.Length && digits[lead] == '0') lead++;
            if (lead == digits.Length) return false;                    // zero
            long e10 = exp + pointPos - lead - 1;                       // exponent of the leading digit
            if (e10 > 308) return true;
            if (e10 < 308) return false;
            string sd = digits.Substring(lead).TrimEnd('0');
            return string.CompareOrdinal(Pad(sd, OverflowDigits.Length), OverflowDigits) >= 0;
        }

        /// <summary>Cut or zero-pad to n digits (a longer number with the same first n digits is above the threshold too).</summary>
        private static string Pad(string s, int n) => s.Length >= n ? s.Substring(0, n) : s + new string('0', n - s.Length);
    }
}
