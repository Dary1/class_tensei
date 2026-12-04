// Disable warnings about XML documentation
#pragma warning disable 1591

using System;
using lua_Integer = System.Int32;

namespace MoonSharp.Interpreter.Interop.LuaStateInterop
{
	public partial class LuaBase
	{
		protected static lua_Integer memcmp(CharPtr ptr1, CharPtr ptr2, uint size)
		{
			return memcmp(ptr1, ptr2, (int)size);
		}

		protected static int memcmp(CharPtr ptr1, CharPtr ptr2, int size)
		{
			for (int i = 0; i < size; i++)
				if (ptr1[i] != ptr2[i])
				{
					if (ptr1[i] < ptr2[i])
						return -1;
					else
						return 1;
				}
			return 0;
		}

		protected static CharPtr memchr(CharPtr ptr, char c, uint count)
		{
			for (uint i = 0; i < count; i++)
				if (ptr[i] == c)
					return new CharPtr(ptr.chars, (int)(ptr.index + i));
			return null;
		}

		protected static CharPtr strpbrk(CharPtr str, CharPtr charset)
		{
			for (int i = 0; str[i] != '\0'; i++)
				for (int j = 0; charset[j] != '\0'; j++)
					if (str[i] == charset[j])
						return new CharPtr(str.chars, str.index + i);
			return null;
		}

		// TENSEI PATCH (REQ-0031): C-locale character classes (ASCII), as Lua 5.2 in the C locale. Upstream used char.IsLetter,
		// IsUpper, IsPunctuation … — Unicode tables that differ between runtimes — and culture-aware char.ToLower/ToUpper.
		protected static bool isalpha(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }
		protected static bool iscntrl(char c) { return c < 32 || c == 127; }
		protected static bool isdigit(char c) { return c >= '0' && c <= '9'; }
		protected static bool islower(char c) { return c >= 'a' && c <= 'z'; }
		protected static bool ispunct(char c) { return (c >= 33 && c <= 47) || (c >= 58 && c <= 64) || (c >= 91 && c <= 96) || (c >= 123 && c <= 126); }
		protected static bool isspace(char c) { return (c == ' ') || (c >= (char)0x09 && c <= (char)0x0D); }
		protected static bool isupper(char c) { return c >= 'A' && c <= 'Z'; }
		protected static bool isalnum(char c) { return isalpha(c) || isdigit(c); }
		protected static bool isxdigit(char c) { return "0123456789ABCDEFabcdef".IndexOf(c) >= 0; }
		protected static bool isgraph(char c) { return c >= 33 && c <= 126; }

		protected static bool isalpha(int c) { return isalpha((char)c); }
		protected static bool iscntrl(int c) { return iscntrl((char)c); }
		protected static bool isdigit(int c) { return isdigit((char)c); }
		protected static bool islower(int c) { return islower((char)c); }
		protected static bool ispunct(int c) { return ispunct((char)c); }
		protected static bool isspace(int c) { return isspace((char)c); }
		protected static bool isupper(int c) { return isupper((char)c); }
		protected static bool isalnum(int c) { return isalnum((char)c); }
		protected static bool isgraph(int c) { return isgraph((char)c); }

		protected static char tolower(char c) { return (c >= 'A' && c <= 'Z') ? (char)(c + 32) : c; }
		protected static char toupper(char c) { return (c >= 'a' && c <= 'z') ? (char)(c - 32) : c; }
		protected static char tolower(int c) { return tolower((char)c); }
		protected static char toupper(int c) { return toupper((char)c); }


		// find c in str
		protected static CharPtr strchr(CharPtr str, char c)
		{
			for (int index = str.index; str.chars[index] != 0; index++)
				if (str.chars[index] == c)
					return new CharPtr(str.chars, index);
			return null;
		}

		protected static CharPtr strcpy(CharPtr dst, CharPtr src)
		{
			int i;
			for (i = 0; src[i] != '\0'; i++)
				dst[i] = src[i];
			dst[i] = '\0';
			return dst;
		}

		protected static CharPtr strncpy(CharPtr dst, CharPtr src, int length)
		{
			int index = 0;
			while ((src[index] != '\0') && (index < length))
			{
				dst[index] = src[index];
				index++;
			}
			while (index < length)
				dst[index++] = '\0';
			return dst;
		}

		protected static int strlen(CharPtr str)
		{
			int index = 0;
			while (str[index] != '\0')
				index++;
			return index;
		}

		public static void sprintf(CharPtr buffer, CharPtr str, params object[] argv)
		{
			string temp = Tools.sprintf(str.ToString(), argv);
			strcpy(buffer, temp);
		}

	}
}
