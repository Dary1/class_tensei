// class_tensei patch (REQ-0031) — not part of upstream MoonSharp. See TENSEI-PATCHES.md.
namespace MoonSharp.Interpreter.Tensei
{
	/// <summary>string.lower / string.upper of Lua 5.2 in the C locale: only A–Z / a–z change. Upstream used the
	/// runtime's culture-aware String.ToLower/ToUpper, whose Unicode casing differs between runtimes and cultures.</summary>
	public static class LuaCase
	{
		public static string Lower(string s) => Map(s, 'A', 'Z', 32);
		public static string Upper(string s) => Map(s, 'a', 'z', -32);

		static string Map(string s, char from, char to, int delta)
		{
			char[] a = null;
			for (int i = 0; i < s.Length; i++)
			{
				char c = s[i];
				if (c >= from && c <= to)
				{
					if (a == null) a = s.ToCharArray();
					a[i] = (char)(c + delta);
				}
			}
			return a == null ? s : new string(a);
		}
	}
}
