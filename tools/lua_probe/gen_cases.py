#!/usr/bin/env python3
"""Lua number/text probe (REQ-0031): writes tests/lua_probe/cases.tsv and tests/lua_probe/expected.tsv.

The expected results are computed here, in Python, from the Lua 5.2 semantics plus the project's documented decisions
(REQ-0031 "Decisions") — never by the .NET runtime's own formatter or parser. Python's float formatting (David Gay's
dtoa, C printf semantics, correctly rounded, ties to even on the exact binary value) and float() parsing (correctly
rounded) serve as the independent reference for %e/%f/%g and decimal text. Everything else (integer conversions,
Lua 5.2 tonumber/str2d grammar, bit32, string ordering, table.sort's algorithm, pairs order, C-locale character classes)
is written out below.

The probe harness (Tensei.Library LuaProbe) runs every case in the student sandbox on CoreCLR (dotnet test), Unity Mono
(EditMode, Windows) and the Linux player (--tensei-luaprobe); all three compare with expected.tsv. Cases whose id starts
with "x." are informational (reported, not asserted). Regenerate: python3 -I tools/lua_probe/gen_cases.py (seeded; the
output is checked in and reviewed; run it with Python 3.12, whose unicodedata is Unicode 15.0 like .NET 8 — a regeneration must not change it unless the cases changed on purpose).
"""
import math
import os
import random
import re
import sys
import unicodedata
from fractions import Fraction

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
OUT = os.path.join(ROOT, "tests", "lua_probe")

# ----------------------------------------------------------------------------------------------- encoding of the files

def esc(s):
    out = []
    for ch in s:
        o = ord(ch)
        if ch == "\\": out.append("\\\\")
        elif ch == "\t": out.append("\\t")
        elif ch == "\n": out.append("\\n")
        elif ch == "\r": out.append("\\r")
        elif 32 <= o < 127: out.append(ch)
        else: out.append("\\u%04X" % o)
    return "".join(out)

# ----------------------------------------------------------------------------------------------- numbers

def num(spec):
    if spec == "inf": return math.inf
    if spec == "-inf": return -math.inf
    if spec == "nan": return math.nan
    if spec == "-0": return -0.0
    m, e = spec.split(",")
    v = math.ldexp(int(m), int(e))
    assert Fraction(v) == Fraction(int(m)) * Fraction(2) ** int(e), spec   # exactly representable
    return v

def spec_of(x):
    if math.isnan(x): return "nan"
    if math.isinf(x): return "inf" if x > 0 else "-inf"
    if x == 0: return "-0" if math.copysign(1, x) < 0 else "0,0"
    p, q = Fraction(x).as_integer_ratio()
    e = 0
    while q > 1: q //= 2; e -= 1
    while p % 2 == 0: p //= 2; e += 1
    return "%d,%d" % (p, e)

def bits(x):
    """P.bits in probe.lua: exact value as <m>,<e> (m odd), or nan/inf/-inf/0/-0; nil → nil."""
    if x is None: return "nil"
    if isinstance(x, bool): return "true" if x else "false"
    if math.isnan(x): return "nan"
    if math.isinf(x): return "inf" if x > 0 else "-inf"
    if x == 0: return "-0" if math.copysign(1, x) < 0 else "0"
    s = "-" if x < 0 else ""
    sp = spec_of(abs(x))
    return s + sp

NONFINITE = {math.inf: "Infinity", -math.inf: "-Infinity"}

def nonfinite_text(x):
    if math.isnan(x): return "NaN"
    return "Infinity" if x > 0 else "-Infinity"

def lua_tostring(x):
    """tostring / .. : Lua 5.2 LUAI_NUMFFORMAT "%.14g"; ±inf/nan as MoonSharp's words (REQ-0030/0031 decision)."""
    if not math.isfinite(x): return nonfinite_text(x)
    return "%.14g" % x

# ----------------------------------------------------------------------------------------------- text → number

CSPACE = " \t\n\v\f\r"
DEC_RE = re.compile(r"^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$")
HEX_RE = re.compile(r"^([+-]?)0[xX]([0-9a-fA-F]*)(?:\.([0-9a-fA-F]*))?(?:[pP]([+-]?[0-9]+))?$")

def exact_to_float(fr):
    """Correctly rounded (ties to even); None on overflow."""
    if fr == 0: return 0.0
    try:
        v = float(fr)
    except OverflowError:
        return None
    return None if math.isinf(v) else v

def parse_hex(t, allow_sign):
    m = HEX_RE.match(t)
    if not m: return None
    sign, ip, fp, ex = m.group(1), m.group(2), m.group(3) or "", m.group(4)
    if sign and not allow_sign: return None
    if ip == "" and fp == "": return None
    mant = int((ip + fp) or "0", 16)
    e = (int(ex) if ex else 0) - 4 * len(fp)
    neg = sign == "-"
    if mant == 0:
        return -0.0 if neg else 0.0
    if mant.bit_length() + e > 1100: return None          # overflow
    if mant.bit_length() + e < -1200: return -0.0 if neg else 0.0
    v = exact_to_float(Fraction(mant) * Fraction(2) ** e)
    if v is None: return None
    return -v if neg else v

def parse_dec(t, allow_sign):
    if not DEC_RE.match(t): return None
    if not allow_sign and t[0] in "+-": return None
    v = float(t)            # correctly rounded; overflow → inf
    if math.isinf(v): return None   # REQ-0030/0031: a text too large for a double is not a number
    return v

def lua_str2number(s):
    """Lua 5.2 luaO_str2d: reject 'n'/'N', C-locale spaces around, hex if it has x/X, else strtod's decimal grammar."""
    if "n" in s or "N" in s: return None
    t = s.strip(CSPACE)
    if t == "": return None
    if "x" in t or "X" in t: return parse_hex(t, True)
    return parse_dec(t, True)

def lua_literal(tok):
    """A number token as MoonSharp's lexer cuts it: decimal, hex integer (≤ 64 bits, else malformed) or hex float."""
    if tok[:2] in ("0x", "0X"):
        body = tok[2:]
        if "." in body or "p" in body or "P" in body:
            v = parse_hex(tok, False)
            return "ERR" if v is None else bits(v)
        if body == "" or not re.match(r"^[0-9a-fA-F]+$", body): return "ERR"
        n = int(body, 16)
        if n > 2 ** 64 - 1: return "ERR"
        return bits(float(n))
    v = parse_dec(tok, False)
    return "ERR" if v is None else bits(v)

def lua_tonumber_base(s, base):
    """Lua 5.2 tonumber(s, base): ASCII digits/letters, optional '-', C spaces around, double accumulation."""
    if base < 2 or base > 36: return "ERR bad argument #2 to 'tonumber' (base out of range)"
    i, n = 0, len(s)
    while i < n and s[i] in CSPACE: i += 1
    neg = False
    if i < n and s[i] == "-": neg = True; i += 1
    def isalnum(c): return c.isascii() and c.isalnum()
    if i < n and isalnum(s[i]):
        acc = 0.0
        while i < n and isalnum(s[i]):
            c = s[i]
            d = ord(c) - 48 if c.isdigit() else ord(c.upper()) - 55
            if d >= base: break
            acc = acc * base + d
            i += 1
        while i < n and s[i] in CSPACE: i += 1
        if i == n: return bits(-acc if neg else acc)
    return "nil"

# ----------------------------------------------------------------------------------------------- string.format

def trunc_int(x):
    return int(x)   # toward zero; finite, |x| < 2^63 by construction of the cases

def fmt_int(flags, width, prec, conv, n):
    if conv in "di":
        neg = n < 0
        digits = str(abs(n))
    else:
        u = n % (2 ** 64)
        neg = False
        digits = {"u": str(u), "o": "%o" % u, "x": "%x" % u, "X": "%X" % u}[conv]
    if prec is not None:
        if prec == 0 and n == 0: digits = ""
        digits = digits.rjust(prec, "0")
    prefix = ""
    if conv == "o" and "#" in flags and not digits.startswith("0"): digits = "0" + digits
    if conv in "xX" and "#" in flags and n % (2 ** 64) != 0: prefix = "0x" if conv == "x" else "0X"
    sign = "-" if neg else ("+" if "+" in flags and conv in "di" else (" " if " " in flags and conv in "di" else ""))
    head = sign + prefix
    if "-" in flags: return (head + digits).ljust(width)
    if "0" in flags and prec is None: return head + digits.rjust(width - len(head), "0")
    return (head + digits).rjust(width)

def fmt_float(flags, width, prec, conv, x):
    if not math.isfinite(x):
        if math.isnan(x): body = "NaN"
        else: body = ("-" if x < 0 else ("+" if "+" in flags else (" " if " " in flags else ""))) + "Infinity"
        return body.ljust(width) if "-" in flags else body.rjust(width)
    spec = "%" + flags + (str(width) if width else "") + ("." + str(prec) if prec is not None else "") + conv
    return spec % x

class FormatError(Exception):
    pass

def lua_format(fmt, arg):
    out, i, used = [], 0, False
    while i < len(fmt):
        c = fmt[i]
        if c != "%": out.append(c); i += 1; continue
        if i + 1 < len(fmt) and fmt[i + 1] == "%": out.append("%"); i += 2; continue
        i += 1
        j = i
        while j < len(fmt) and fmt[j] in "-+ #0": j += 1
        if j - i >= 6: raise FormatError("invalid format (repeated flags)")
        flags = fmt[i:j]
        k = j
        while k < len(fmt) and k - j < 2 and fmt[k].isdigit(): k += 1
        width = int(fmt[j:k]) if k > j else 0
        prec = None
        if k < len(fmt) and fmt[k] == ".":
            k += 1; p0 = k
            while k < len(fmt) and k - p0 < 2 and fmt[k].isdigit(): k += 1
            prec = int(fmt[p0:k]) if k > p0 else 0
        if k < len(fmt) and fmt[k].isdigit(): raise FormatError("invalid format (width or precision too long)")
        conv = fmt[k]; i = k + 1
        if used: raise FormatError("bad argument #3 to 'format' (no value)")
        used = True
        if conv == "s":
            s = arg if isinstance(arg, str) else lua_tostring(arg)
            if prec is None and len(s) >= 100: out.append(s); continue
            if prec is not None: s = s[:prec]
            out.append(s.ljust(width) if "-" in flags else s.rjust(width)); continue
        x = arg if not isinstance(arg, str) else lua_str2number(arg)
        if x is None: raise FormatError("bad argument #2 to 'format' (number expected, got string)")
        if conv == "c":
            s = chr(trunc_int(x))
            out.append(s.ljust(width) if "-" in flags else s.rjust(width))
        elif conv in "dioux" or conv == "X":
            out.append(fmt_int(flags, width, prec, conv, trunc_int(x)))
        elif conv in "eEfgG":
            out.append(fmt_float(flags, width, prec, conv, x))
        else:
            raise FormatError("invalid option '%%%s' to 'format'" % conv)
    return "".join(out)

# ----------------------------------------------------------------------------------------------- bit32 (Lua 5.2 lbitlib)

M32 = 2 ** 32

def tou32(x):
    """MoonSharp/REQ-0031: r = IEEE remainder of x by 2^32 (quotient rounded to even), truncated, modulo 2^32."""
    fr = Fraction(x)
    q = round(fr / M32)           # Fraction round(): ties to even
    r = fr - q * M32
    return int(r) % M32           # int(): toward zero

def toint_sat(x):
    if math.isnan(x): return 0
    if x >= 2 ** 31: return 2 ** 31 - 1
    if x <= -2 ** 31: return -2 ** 31
    return int(x)

def b_shift(r, i):
    if i < 0:
        i = -i
        return 0 if i >= 32 else r >> i
    return 0 if i >= 32 else (r << i) % M32

def bit32(fn, args):
    try:
        if fn in ("band", "btest"):
            r = M32 - 1
            for a in args: r &= tou32(a)
            return ("true" if r != 0 else "false") if fn == "btest" else bits(float(r))
        if fn == "bor":
            r = 0
            for a in args: r |= tou32(a)
            return bits(float(r))
        if fn == "bxor":
            r = 0
            for a in args: r ^= tou32(a)
            return bits(float(r))
        if fn == "bnot": return bits(float((~tou32(args[0])) % M32))
        if fn == "lshift": return bits(float(b_shift(tou32(args[0]), toint_sat(args[1]))))
        if fn == "rshift": return bits(float(b_shift(tou32(args[0]), -toint_sat(args[1]))))
        if fn == "arshift":
            r, i = tou32(args[0]), toint_sat(args[1])
            if i < 0 or not (r & 0x80000000): return bits(float(b_shift(r, -i)))
            if i >= 32: return bits(float(M32 - 1))
            return bits(float(((r >> i) | ~((M32 - 1) >> i)) % M32))
        if fn in ("lrotate", "rrotate"):
            r, i = tou32(args[0]), toint_sat(args[1])
            if fn == "rrotate": i = -i
            i &= 31
            return bits(float(((r << i) | (r >> (32 - i))) % M32))
        if fn in ("extract", "replace"):
            r = tou32(args[0])
            fa = 1 if fn == "extract" else 2
            v = tou32(args[1]) if fn == "replace" else 0
            f = toint_sat(args[fa])
            w = toint_sat(args[fa + 1]) if len(args) > fa + 1 else 1
            if f < 0: return "ERR bad argument #%d to '%s' (field cannot be negative)" % (fa + 1, fn)
            if w <= 0: return "ERR bad argument #%d to '%s' (width must be positive)" % (fa + 2, fn)
            if f + w > 32: return "ERR trying to access non-existent bits"
            m = (M32 - 1) >> (32 - w)
            if fn == "extract": return bits(float((r >> f) & m))
            v &= m
            return bits(float((r & ~(m << f) % M32) | (v << f)))
    except IndexError:
        return "ERR"
    raise ValueError(fn)

# ----------------------------------------------------------------------------------------------- table.sort (.NET introsort)

class SortError(Exception):
    pass

def introsort(keys, cmp):
    """The algorithm MoonSharp's table.sort used on CoreCLR (.NET 8 ArraySortHelper<T> with a Comparison<T>), kept so that
    every Lua comparator sees the same calls in the same order; an index running off the partition (inconsistent order
    function) is Lua's 'invalid order function for sorting'."""
    n = len(keys)
    if n < 2: return
    def swap(i, j):
        keys[i], keys[j] = keys[j], keys[i]
    def swap_if_greater(lo, i, j):
        if cmp(keys[lo + i], keys[lo + j]) > 0: swap(lo + i, lo + j)
    def insertion(lo, size):
        for i in range(size - 1):
            t = keys[lo + i + 1]
            j = i
            while j >= 0 and cmp(t, keys[lo + j]) < 0:
                keys[lo + j + 1] = keys[lo + j]; j -= 1
            keys[lo + j + 1] = t
    def down_heap(lo, i, size):
        d = keys[lo + i - 1]
        while i <= size >> 1:
            child = 2 * i
            if child < size and cmp(keys[lo + child - 1], keys[lo + child]) < 0: child += 1
            if not cmp(d, keys[lo + child - 1]) < 0: break
            keys[lo + i - 1] = keys[lo + child - 1]; i = child
        keys[lo + i - 1] = d
    def heapsort(lo, size):
        for i in range(size >> 1, 0, -1): down_heap(lo, i, size)
        for i in range(size, 1, -1):
            swap(lo, lo + i - 1); down_heap(lo, 1, i - 1)
    def partition(lo, size):
        hi = size - 1
        mid = hi >> 1
        swap_if_greater(lo, 0, mid); swap_if_greater(lo, 0, hi); swap_if_greater(lo, mid, hi)
        pivot = keys[lo + mid]
        swap(lo + mid, lo + hi - 1)
        left, right = 0, hi - 1
        while left < right:
            while True:
                left += 1
                if left > hi: raise SortError()
                if not cmp(keys[lo + left], pivot) < 0: break
            while True:
                right -= 1
                if right < 0: raise SortError()
                if not cmp(pivot, keys[lo + right]) < 0: break
            if left >= right: break
            swap(lo + left, lo + right)
        if left != hi - 1: swap(lo + left, lo + hi - 1)
        return left
    def intro(lo, size, depth):
        while size > 1:
            if size <= 16:
                if size == 2: swap_if_greater(lo, 0, 1); return
                if size == 3:
                    swap_if_greater(lo, 0, 1); swap_if_greater(lo, 0, 2); swap_if_greater(lo, 1, 2); return
                insertion(lo, size); return
            if depth == 0: heapsort(lo, size); return
            depth -= 1
            p = partition(lo, size)
            intro(lo + p + 1, size - (p + 1), depth)
            size = p
    intro(0, n, 2 * (n.bit_length() - 1 + 1))

def lua_cmp(lt):
    def c(a, b):
        v1, v2 = lt(a, b), lt(b, a)
        if v1 and not v2: return -1
        if v2 and not v1: return 1
        if v1 or v2: raise SortError()
        return 0
    return c

def default_cmp(a, b):
    return (a > b) - (a < b)

# ----------------------------------------------------------------------------------------------- C-locale classes

def cls(c, o):
    alpha = 65 <= o <= 90 or 97 <= o <= 122
    digit = 48 <= o <= 57
    return {
        "a": alpha, "d": digit, "l": 97 <= o <= 122, "u": 65 <= o <= 90, "w": alpha or digit,
        "s": o == 32 or 9 <= o <= 13, "c": o < 32 or o == 127, "p": 33 <= o <= 47 or 58 <= o <= 64 or 91 <= o <= 96 or 123 <= o <= 126,
        "g": 33 <= o <= 126, "x": digit or 65 <= o <= 70 or 97 <= o <= 102,
    }[c]

def class_digest(c):
    lower = c.lower()
    cnt, h = 0, 0
    for blk in range(256):
        n = 0
        for j in range(256):
            o = blk * 256 + j
            if o == 0: continue
            r = cls(lower, o & 0xFF)   # KopiLua's matcher classifies the low byte of each UTF-16 code unit
            if c != lower: r = not r
            n += r
        cnt += n
        h = (h * 31 + n) % 1000000007
    return "%d:%d" % (cnt, h)

DOTNET_WS = set([9, 10, 11, 12, 13, 0x85])

def is_letter(o): return unicodedata.category(chr(o)) in ("Lu", "Ll", "Lt", "Lm", "Lo")
def is_digit(o): return unicodedata.category(chr(o)) == "Nd"
def is_ws(o): return o in DOTNET_WS or unicodedata.category(chr(o)) in ("Zs", "Zl", "Zp")

# ----------------------------------------------------------------------------------------------- the cases

def main():
    assert unicodedata.unidata_version == "15.0.0", unicodedata.unidata_version   # = .NET 8's Unicode version
    rnd = random.Random(20261204)
    cases = []   # (id, kind, [args], expected)
    def add(cid, kind, args, expected):
        cases.append((cid, kind, args, expected))

    # numbers
    core = []
    def n(x): core.append(spec_of(x))
    for x in [0.0, -0.0, 1.0, -1.0, 2.0, 3.0, 7.0, 10.0, 100.0, 12345.0, -12345.0, 65535.0, 65536.0,
              2.0 ** 31 - 1, 2.0 ** 31, -2.0 ** 31, 2.0 ** 32 - 1, 2.0 ** 32, 2.0 ** 52, 2.0 ** 53 - 1, 2.0 ** 53, 2.0 ** 53 + 2,
              -2.0 ** 53, 2.0 ** 62, 1e14 - 1, 1e14, 1e15, 1e16, 1e17, 123456789012345.0, 1e21, 1e22, 1e23,
              0.1, 0.2, 0.3, 0.1 + 0.2, 1 / 3, 2 / 3, -1 / 3, 0.5, 0.25, 0.125, 0.375, 1.5, 2.5, 3.5, -2.5, 1.005, 2.675,
              1.0000000000000002, 0.9999999999999999, 0.0001, 0.00001, 1e-7, 123.456, -0.0001, 1 / 7, 100 / 7,
              3.141592653589793, 2.718281828459045, 99.995, 9.5, 0.05, 0.015, 1234567.891, 5e-5, 1e100, 1e-100,
              1.7976931348623157e308, -1.7976931348623157e308, 2.2250738585072014e-308, 5e-324, 2.225073858507201e-308,
              1e-310, 123456789.0, 4294967295.5, 1e300, 0.30000000000000004, 1e-5 * 3, 9007199254740993.0, 3e10]:
        n(x)
    core = list(dict.fromkeys(core))
    specials = ["inf", "-inf", "nan"]
    randoms = []
    for _ in range(150):   # random bit patterns (finite)
        while True:
            b = rnd.getrandbits(64)
            import struct
            v = struct.unpack("<d", struct.pack("<Q", b))[0]
            if math.isfinite(v): break
        randoms.append(spec_of(v))
    for _ in range(150):   # "nice" decimals as a student would compute them
        v = rnd.randint(-100000, 100000) / rnd.choice([1, 2, 3, 4, 7, 10, 100, 1000, 3600])
        randoms.append(spec_of(v))
    allnums = core + specials + randoms

    k = 0
    def nid(prefix):
        nonlocal k
        k += 1
        return "%s.%05d" % (prefix, k)

    for s in allnums:
        x = num(s)
        add(nid("tostring"), "tostring", [s], lua_tostring(x))
        add(nid("concat"), "concat", [s], lua_tostring(x))
        add(nid("paths"), "paths", [s], "same")          # tostring, .., %s, table.concat and error() give one text

    float_fmts = ["%e", "%.0e", "%.3e", "%#.0e", "%E", "%12.4e", "%-12.4e", "%+e", "% e", "%f", "%.0f", "%.1f", "%.2f", "%.3f",
                  "%#.0f", "%10.3f", "%-10.3f", "%010.3f", "%+.2f", "% .2f", "%.20f", "%g", "%.0g", "%.1g", "%.3g", "%.10g",
                  "%.14g", "%.17g", "%#g", "%#.3g", "%G", "%10g", "%-10g", "%010g", "%+g", "%.99f", "%.99e", "<%5.1f>", "%s", "%5.3s"]
    int_fmts = ["%d", "%5d", "%-5d", "%05d", "%+d", "% d", "%.3d", "%8.3d", "%.0d", "%i", "%u", "%o", "%#o", "%x", "%X", "%#x",
                "%#X", "%08x", "%-8X|"]
    for s in core + specials:
        x = num(s)
        for f in float_fmts:
            if f == "%.99f" and math.isfinite(x) and abs(x) > 1e30: continue
            add(nid("fmt"), "fmt", [f, s], lua_format(f, x))
        if math.isfinite(x) and abs(x) < 2.0 ** 63:
            for f in int_fmts:
                add(nid("fmt"), "fmt", [f, s], lua_format(f, x))
            if x == int(x) and 32 <= x < 127:
                for f in ["%c", "%3c", "%-3c|"]:
                    add(nid("fmt"), "fmt", [f, s], lua_format(f, x))
    for s in randoms:
        x = num(s)
        for f in ["%.14g", "%.17g", "%.3f", "%e", "%g", "%.0f", "%.15g", "%.16g"]:
            add(nid("fmt"), "fmt", [f, s], lua_format(f, x))
        add(nid("rtrip"), "rtrip", [s], bits(x if True else None))                            # tonumber(%.17g) == x
        add(nid("rtrip14"), "rtrip14", [s], bits(lua_str2number(lua_tostring(x))))
    for f, a in [("%5.2f", "3.14159"), ("%d", "42"), ("%x", " 255 "), ("%.3f", "0x10"), ("%g", "1e3"), ("%5s", "ab"),
                 ("%-5s|", "ab"), ("%.1s", "abc"), ("%%%d%%", "7"), ("[%3d]", "-5")]:
        add(nid("fmtstr"), "fmtstr", [f, a], lua_format(f, a))

    # text → number
    strings = ["0", "1", "-1", "+1", " 1", "1 ", "\t1\n", "\v1\f", "\r1", "1.", ".5", "-.5", "+.5", "5e3", "5E3", "5e+3",
               "5e-3", "5e", "e5", ".", "-", "+", "", " ", "0x10", "0X1f", "-0x10", "+0x10", "0x", "0x.8", "0x1p4", "0x1P-2",
               "0x1.8p1", "0xg", "0x1p", "0x1p+", " 0x10 ", "1e999", "-1e999", "1e-999", "1e308", "1.7976931348623157e308",
               "1.7976931348623158e308", "1.7976931348623159e308", "2.2250738585072011e-308", "4.9e-324",
               "2.4703282292062327e-324", "2.4703282292062328e-324", "0.1", "0.30000000000000004", "0.3000000000000000444",
               "123456789012345678", "12345678901234567890", "123456789012345678901234567890", "9007199254740993",
               "9007199254740995", "1.0000000000000001", "1.00000000000000011102230246251565404236316680908203125",
               "1.00000000000000011102230246251565404236316680908203124", "1,000", "1_000", "(5)", "5-", "¤5",
               "Infinity", "-Infinity", "NaN", "inf", "nan", "1e5.5", "1..2", "１", "　1", "1 ", "0b101",
               "00012", "-00012.500", "1e0000000000000000000005", "1e-0000000000000000000005", "0." + "0" * 400 + "1",
               "1" + "0" * 400, "1" + "0" * 300 + "e-300", "1e+", "1e-", "--1", "+-1", " +1 ", "1 1", "0x1e", "0x1E+1",
               "0xffffffffffffffff", "0x10000000000000000", "0x1.fffffffffffff8p1023", "0x1p-1074", "0x1p-1075",
               "0x1.8p-1074", "-0", "-0.0", "-0x0", "1e400", "1e-400", "5e-324", "1.5e-323"]
    for s in strings:
        v = lua_str2number(s)
        add(nid("tonumber"), "tonumber", [s], bits(v))
        add(nid("coerce"), "coerce", [s], bits(v + 0.0) if v is not None else "ERR attempt to perform arithmetic on a string value")
    for s, b in [("ff", 16), ("FF", 16), ("-ff", 16), (" 10 ", 2), ("zz", 36), ("Zz", 36), ("0x10", 16), ("1.5", 10), ("777", 8),
                 ("8", 8), ("1" * 40, 2), ("z", 36), ("10", 1), ("10", 37), ("", 10), (" ", 10), ("-", 10), ("12a", 10),
                 ("12 ", 10), ("+12", 10), ("1e3", 10), ("ffffffffffffffffffff", 16), ("١", 10), ("aZ", 36)]:
        add(nid("tonumberb"), "tonumberb", [s, str(b)], lua_tonumber_base(s, b))
    for s, b in [("255,0", 16), ("3,-1", 10), ("10,0", 2), ("1,4", 16)]:
        add(nid("tonumberbn"), "tonumberbn", [s, str(b)], lua_tonumber_base(lua_tostring(num(s)), b))
    for tok in ["0", "1", "12345", "1.5", "1.", ".5", "1e5", "1E5", "1e+5", "1e-5", "0.1", "0.30000000000000004",
                "123456789012345678901234567890", "9007199254740993", "1.7976931348623157e308", "2.4703282292062328e-324",
                "4.9e-324", "1e-400", "1e", "0x10", "0xff", "0XFF", "0xffffffffffffffff", "0x10000000000000000", "0x1p4",
                "0x1.8p1", "0x.8", "0x1p-1074", "0x1p-1075", "0x1.8p-1074", "0x3p-1076", "0x1p1023", "0x1.fffffffffffffp1023",
                "0x20000000000001", "0x20000000000003", "0x1p", "0x1.", "00012", "0x0", "1" + "0" * 30]:
        add(nid("lit"), "lit", [tok], lua_literal(tok))

    # bit32
    bit_in = [0.0, 1.0, -1.0, -2.0, 2.0 ** 31, -2.0 ** 31, 2.0 ** 31 - 1, 2.0 ** 32, 2.0 ** 32 + 1, -2.0 ** 32, 2.0 ** 32 - 1,
              2.0 ** 52, 2.0 ** 53, -2.0 ** 53, 2.0 ** 60 + 2.0 ** 40, 1e15, 0.5, 1.5, -0.5, -1.5, 2.5, 4294967295.5,
              -4294967295.5, 2147483648.5, 1e300, -1e300, 5e-324, 0x12345678, 0xDEADBEEF, 6442450944.0, -6442450944.0]
    for x in bit_in:
        s = spec_of(x)
        for fn in ["band", "bnot", "btest"]:
            add(nid("bit32"), "bit32", [fn, s], bit32(fn, [x]))
        add(nid("bit32"), "bit32", ["bor", s, spec_of(2.0 ** 31)], bit32("bor", [x, 2.0 ** 31]))
        add(nid("bit32"), "bit32", ["bxor", s, spec_of(-1.0)], bit32("bxor", [x, -1.0]))
    disps = [0.0, 1.0, 4.0, 31.0, 32.0, 33.0, -1.0, -4.0, -31.0, -32.0, -33.0, 100.0, 1e10, -1e10, 2.0 ** 31, -2.0 ** 31, 1.5, -1.5]
    for x in [1.0, -1.0, 0x80000001, 0x12345678, -2.0 ** 31, 4294967295.5]:
        for d in disps:
            for fn in ["lshift", "rshift", "arshift", "lrotate", "rrotate"]:
                add(nid("bit32"), "bit32", [fn, spec_of(x), spec_of(d)], bit32(fn, [x, d]))
    for x in [0xDEADBEEF, -1.0]:
        for f, w in [(0, 1), (0, 32), (31, 1), (4, 8), (28, 4), (28, 5), (32, 1), (-1, 1), (0, 0), (0, -1), (1e10, 1), (1.5, 2.5)]:
            add(nid("bit32"), "bit32", ["extract", spec_of(x), spec_of(float(f)), spec_of(float(w))], bit32("extract", [x, float(f), float(w)]))
            add(nid("bit32"), "bit32", ["replace", spec_of(x), spec_of(5.0), spec_of(float(f)), spec_of(float(w))],
                bit32("replace", [x, 5.0, float(f), float(w)]))
        add(nid("bit32"), "bit32", ["extract", spec_of(x), spec_of(3.0)], bit32("extract", [x, 3.0]))
    add(nid("bit32"), "bit32", ["band"], bit32("band", []))
    add(nid("bit32"), "bit32", ["bor"], bit32("bor", []))
    add(nid("bit32"), "bit32", ["bxor"], bit32("bxor", []))
    add(nid("bit32"), "bit32", ["btest"], bit32("btest", []))

    # string ordering, table.sort, upper/lower, classes
    pairs_ = [("a", "B"), ("a", "b"), ("A", "a"), ("", "a"), ("a", "a"), ("abc", "abd"), ("é", "f"), ("あ", "ア"),
              ("10", "9"), ("a b", "a"), ("Z", "a"), ("_", "a"), ("-", "a"), ("ß", "ss"), ("ｱ", "ア"), ("a", "à"),
              ("co-op", "coop"), ("ı", "i"), ("I", "ı"), ("Å", "Å"), ("ab", "aB"), ("一", "あ"),
              ("1", "１"), ("á", "á")]
    for a, b in pairs_:
        add(nid("strlt"), "strlt", [a, b], "true" if a < b else "false")
        add(nid("strle"), "strle", [a, b], "true" if a <= b else "false")
    sort_lists = [["b", "a", "C", "B", "c", "A"], ["co-op", "coop", "co_op", "Coop"], ["あ", "ア", "一", "a", "Z"],
                  ["10", "9", "100", "1", "-1"], ["é", "e", "f", "E", "É"]]
    for lst in sort_lists:
        t = list(lst); introsort(t, default_cmp)
        add(nid("sort"), "sort", lst, "|".join(t))
    for seed, nrec, nkeys in [(1, 10, 3), (2, 17, 3), (3, 30, 4), (4, 50, 2), (5, 100, 5), (6, 200, 3), (7, 40, 40), (8, 64, 1)]:
        r = random.Random(seed)
        keys = [r.randint(1, nkeys) for _ in range(nrec)]
        recs = list(enumerate(keys, 1))
        t = list(recs)
        introsort(t, lua_cmp(lambda a, b: a[1] < b[1]))
        add(nid("sortk"), "sortk", [",".join(str(x) for x in keys)], ",".join(str(i) for i, _ in t))
        t = list(recs)
        try:
            introsort(t, lua_cmp(lambda a, b: a[1] <= b[1]))
            exp = ",".join(str(i) for i, _ in t)
        except SortError:
            exp = "ERR invalid order function for sorting"
        add(nid("sortkle"), "sortkle", [",".join(str(x) for x in keys)], exp)
    for s in ["abcXYZ", "àéîõü", "ÀÉ", "ﬀ", "ß", "ı", "İ", "Σσς",
              "ａｂｃ", "ＡＢＣ", "あア", "Ǆǅǆ", "ⓐ", "ǈ", "hp 100 MAX",
              "Ა", "ა", "i̇"]:
        add(nid("upper"), "upper", [s], "".join(chr(ord(c) - 32) if "a" <= c <= "z" else c for c in s))
        add(nid("lower"), "lower", [s], "".join(chr(ord(c) + 32) if "A" <= c <= "Z" else c for c in s))
    for c in "acdglpsuwxACDGLPSUWX":
        add(nid("class"), "class", [c], class_digest(c))
    idents = list(range(0x80, 0x100)) + [0x100, 0x370, 0x3A3, 0x3C3, 0x400, 0x5D0, 0x627, 0x660, 0x6F0, 0x860, 0x870, 0x8BE, 0x966,
              0x1680, 0x180E, 0x1C90, 0x1CBD, 0x2000, 0x200A, 0x200B, 0x2028, 0x2029, 0x202F, 0x205F, 0x2160, 0x2E50, 0x3000,
              0x3001, 0x3002, 0x3005, 0x3007, 0x3041, 0x3042, 0x30A2, 0x30FB, 0x30FC, 0x31BB, 0x4DB6, 0x4DBF, 0x4E00, 0x9FA5,
              0x9FCC, 0x9FD5, 0x9FD6, 0x9FEA, 0x9FEB, 0x9FEF, 0x9FF0, 0x9FFC, 0x9FFD, 0x9FFF, 0xA7C0, 0xA7CA, 0xA7D0, 0xA7F2,
              0xAB66, 0xAC00, 0xD7A3, 0xD800, 0xDC00, 0xE000, 0xF900, 0xFA70, 0xFB1D, 0xFE70, 0xFEFF, 0xFF10, 0xFF21, 0xFF41,
              0xFF61, 0xFF66, 0xFF70, 0xFF9E, 0xFFE5, 0xFFFD]
    for o in idents:
        exp = "L=%s P=%s W=%s" % ("y" if is_letter(o) else "n", "y" if (is_letter(o) or is_digit(o)) else "n", "y" if is_ws(o) else "n")
        add(nid("ident"), "ident", ["%04X" % o], exp)
    # pairs order: insertion order, a removed key re-inserted goes to the end, updating keeps the place
    seqs = ["s:a=1;s:b=1;s:c=1", "s:c=1;s:a=1;s:b=1;s:a=2", "s:a=1;s:b=1;d:s:a;s:a=1", "n:1=1;n:2=1;n:3=1;s:x=1",
            "s:x=1;n:3=1;n:1=1;n:2=1", "n:10=1;n:5=1;f:1.5=1;s:k=1;d:n:5;n:5=1", "s:z=1;s:y=1;s:x=1;s:w=1;d:s:y;d:s:w;s:y=1",
            ";".join("s:k%d=1" % i for i in range(40)), ";".join("s:k%d=1" % (i * 7 % 23) for i in range(23)) + ";d:s:k3;d:s:k11",
            ";".join("n:%d=1" % (i * 37 % 101) for i in range(101))]
    for seq in seqs:
        # MoonSharp's table: a linked list in insertion order (the hash maps only index it). Assigning nil leaves the
        # entry in place (skipped by next); the next insertion of a new non-nil value collects every nil entry; assigning
        # a key that still has its (nil) entry reuses that place.
        order, vals, dirty = [], {}, False
        for op in seq.split(";"):
            if op.startswith("d:"): key, val = op[2:], None
            else: key, val = op.split("=")[0], 1
            prev = vals.get(key)
            if key not in vals: order.append(key)
            vals[key] = val
            if dirty and val is not None and prev is None:
                order = [q for q in order if vals[q] is not None]
                for q in list(vals):
                    if vals[q] is None: del vals[q]
                dirty = False
            elif val is None:
                dirty = True
        order = [q for q in order if vals.get(q) is not None]
        def show(key):
            t, v = key.split(":", 1)
            return v if t in ("s", "n") else bits(float(v))
        add(nid("pairs"), "pairs", [seq], ",".join(show(key) for key in order))

    # informational: operators that use the runtime's maths library (not asserted)
    for a, b in [(2.0, 0.5), (2.0, 10.0), (10.0, -2.0), (1.0001, 10000.0), (7.0, 1 / 3), (0.5, 0.5), (3.0, 3.0), (1e10, 0.1),
                 (2.0, 1074.5), (123.456, 2.0), (-8.0, 1 / 3), (2.718281828459045, 3.0)]:
        try: pv = bits(math.pow(a, b))
        except OverflowError: pv = "inf"
        except ValueError: pv = "nan"
        add(nid("x.pow"), "pow", [spec_of(a), spec_of(b)], pv)
    for a, b in [(5.5, 2.0), (-5.5, 2.0), (5.5, -2.0), (1e300, 3.0), (0.3, 0.1), (7.0, 0.0), (-7.0, 1e-300)]:
        add(nid("x.mod"), "mod", [spec_of(a), spec_of(b)], bits(a - math.floor(a / b) * b) if b != 0 else "nan")
        add(nid("x.fmod"), "fmod", [spec_of(a), spec_of(b)], bits(math.fmod(a, b)) if b != 0 else "nan")
    for a in [2.0, 0.5, 1e-300, 1e300, 3.0, 12345.678]:
        add(nid("x.sqrt"), "sqrt", [spec_of(a)], bits(math.sqrt(a)))

    os.makedirs(OUT, exist_ok=True)
    with open(os.path.join(OUT, "cases.tsv"), "w", encoding="ascii", newline="\n") as f:
        f.write("# Lua number/text probe cases (REQ-0031). Generated by tools/lua_probe/gen_cases.py - do not edit.\n")
        for cid, kind, args, _ in cases:
            f.write("\t".join([cid, kind] + [esc(a) for a in args]) + "\n")
    with open(os.path.join(OUT, "expected.tsv"), "w", encoding="ascii", newline="\n") as f:
        f.write("# Expected results (REQ-0031). Generated by tools/lua_probe/gen_cases.py from Lua 5.2 semantics - do not edit.\n")
        for cid, _, _, exp in cases:
            f.write(cid + "\t" + esc(exp) + "\n")
    print("%d cases" % len(cases))

if __name__ == "__main__":
    sys.setrecursionlimit(10000)
    main()
