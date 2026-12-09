using System;
using System.Runtime.CompilerServices;

namespace Seb.Helpers
{
	public static class StringHelper
	{
		static readonly string[] newLineStrings = { "\r\n", "\r", "\n" };

		public static string[] SplitByLine(string text, bool removeEmptyEntries = false)
		{
			StringSplitOptions options = removeEmptyEntries ? StringSplitOptions.RemoveEmptyEntries : StringSplitOptions.None;
			return text.Split(newLineStrings, options);
		}

		public static string CreateBinaryString(uint value, bool removeLeadingZeroes = false)
		{
			int bitCount = 32;
			if (removeLeadingZeroes)
			{
				int activeBits = 1;
				uint v = value;
				while (v > 1) { v >>= 1; activeBits++; }
				bitCount = (activeBits + 7) / 8 * 8;
			}

			int groups = bitCount / 8;
			char[] buf = new char[bitCount + groups - 1];
			int w = 0;
			for (int i = bitCount - 1; i >= 0; i--)
			{
				buf[w++] = ((value >> i) & 1u) != 0 ? '1' : '0';
				if (i > 0 && (i & 7) == 0) buf[w++] = ' ';
			}

			return new string(buf);
		}

		// Allocation-free integer formatting without Math.Log10 floating-point overhead (also handles int.MinValue safely)
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int CreateIntegerStringNonAlloc(char[] charArray, int value)
		{
			bool isNegative = value < 0;
			uint u = isNegative ? (uint)(-(long)value) : (uint)value;

			int start = 0;
			if (isNegative)
			{
				charArray[0] = '-';
				start = 1;
			}

			int end = start;
			do
			{
				uint q = u / 10u;
				charArray[end++] = (char)('0' + (u - q * 10u));
				u = q;
			} while (u > 0u);

			// Reverse digits in-place
			int lo = start;
			int hi = end - 1;
			while (lo < hi)
			{
				char tmp = charArray[lo];
				charArray[lo++] = charArray[hi];
				charArray[hi--] = tmp;
			}

			return end;
		}

		// Unsigned 32-bit integer string (for wide dev-pin value display; 0xFFFFFFFF -> "4294967295")
		public static int CreateUIntegerStringNonAlloc(char[] charArray, uint value)
		{
			int end = 0;
			do
			{
				uint q = value / 10u;
				charArray[end++] = (char)('0' + (value - q * 10u));
				value = q;
			} while (value > 0u);

			int lo = 0;
			int hi = end - 1;
			while (lo < hi)
			{
				char tmp = charArray[lo];
				charArray[lo++] = charArray[hi];
				charArray[hi--] = tmp;
			}

			return end;
		}

		public static int CreateHexStringNonAlloc(char[] charArray, int value, bool upperCase = true)
		{
			const string hexDigits = "0123456789ABCDEF";
			const string hexDigitsLower = "0123456789abcdef";
			string table = upperCase ? hexDigits : hexDigitsLower;

			int charCount = 0;
			uint uValue = (uint)value;
			do
			{
				charArray[charCount++] = table[(int)(uValue & 0xFu)];
				uValue >>= 4;
			} while (uValue > 0u);

			int lo = 0;
			int hi = charCount - 1;
			while (lo < hi)
			{
				char tmp = charArray[lo];
				charArray[lo++] = charArray[hi];
				charArray[hi--] = tmp;
			}

			return charCount;
		}
	}
}