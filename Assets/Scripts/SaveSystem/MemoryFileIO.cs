using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DLS.SaveSystem
{
	// Cross-platform binary (.bin/.rom/.dat), Intel HEX (.hex/.ihx/.ihex),
	// and plain hex text (.mem/.txt, Verilog $readmemh-style) loader/saver
	// for both 8-bit RAM/ROM chips and 16-bit ROM 256x16.
	public static class MemoryFileIO
	{
		public const long MaxFileSizeBytes = 16L * 1024L * 1024L; // 16 MB safety guard

		public readonly struct ByteEntry
		{
			public readonly int Address;
			public readonly byte Value;

			public ByteEntry(int address, byte value)
			{
				Address = address;
				Value = value;
			}
		}

		public readonly struct Word16Entry
		{
			public readonly int Address;
			public readonly ushort Value;

			public Word16Entry(int address, ushort value)
			{
				Address = address;
				Value = value;
			}
		}

		public static bool IsMemoryExtension(string fileName)
		{
			if (string.IsNullOrEmpty(fileName)) return false;
			string ext = Path.GetExtension(fileName);
			if (string.IsNullOrEmpty(ext)) return false;
			return ext.Equals(".bin", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".hex", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".ihx", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".ihex", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".rom", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".mem", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".dat", StringComparison.OrdinalIgnoreCase);
		}

		public static string ExpandPath(string rawPath, string baseDir)
		{
			if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;
			string p = rawPath.Trim().Trim('"');
			if (p.StartsWith("~/") || p.StartsWith("~\\") || p == "~")
			{
				string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
				if (!string.IsNullOrEmpty(home))
				{
					p = p == "~" ? home : Path.Combine(home, p.Substring(2));
				}
			}
			else if (!Path.IsPathRooted(p) && !string.IsNullOrEmpty(baseDir))
			{
				p = Path.Combine(baseDir, p);
			}

			return p;
		}

		public static bool TryParseAddress(string text, out int address)
		{
			address = 0;
			if (string.IsNullOrWhiteSpace(text)) return true;
			string s = text.Trim().Replace("_", "").Replace(" ", "");
			if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
				return int.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address) && address >= 0;
			if (s.StartsWith("$"))
				return int.TryParse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address) && address >= 0;
			if (s.EndsWith("h", StringComparison.OrdinalIgnoreCase) && s.Length > 1)
				return int.TryParse(s.Substring(0, s.Length - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address) && address >= 0;
			if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out address) && address >= 0)
				return true;
			return int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address) && address >= 0;
		}

		public static bool ImportBytes(string path, int baseOffset, int capacityBytes, out List<ByteEntry> entries, out int skippedOutOfRange, out string formatLabel, out string error)
		{
			entries = null;
			skippedOutOfRange = 0;
			formatLabel = string.Empty;
			error = string.Empty;

			if (!ValidateReadableFile(path, out error)) return false;

			try
			{
				string ext = Path.GetExtension(path) ?? string.Empty;
				bool extIsIntelHex = ext.Equals(".hex", StringComparison.OrdinalIgnoreCase)
					|| ext.Equals(".ihx", StringComparison.OrdinalIgnoreCase)
					|| ext.Equals(".ihex", StringComparison.OrdinalIgnoreCase);
				bool extIsPlainHex = ext.Equals(".mem", StringComparison.OrdinalIgnoreCase)
					|| ext.Equals(".txt", StringComparison.OrdinalIgnoreCase);
				bool extIsBinary = ext.Equals(".bin", StringComparison.OrdinalIgnoreCase)
					|| ext.Equals(".rom", StringComparison.OrdinalIgnoreCase)
					|| ext.Equals(".dat", StringComparison.OrdinalIgnoreCase);

				if (extIsIntelHex)
				{
					string text = File.ReadAllText(path);
					if (LooksLikeIntelHex(text))
					{
						formatLabel = "Intel HEX";
						return ParseIntelHexBytes(text, baseOffset, capacityBytes, out entries, out skippedOutOfRange, out error);
					}
					// Some tools save plain whitespace hex under .hex
					formatLabel = "Plain HEX";
					return ParsePlainHexBytes(text, baseOffset, capacityBytes, out entries, out skippedOutOfRange, out error);
				}

				if (extIsPlainHex)
				{
					string text = File.ReadAllText(path);
					if (LooksLikeIntelHex(text))
					{
						formatLabel = "Intel HEX";
						return ParseIntelHexBytes(text, baseOffset, capacityBytes, out entries, out skippedOutOfRange, out error);
					}
					formatLabel = "Plain HEX";
					return ParsePlainHexBytes(text, baseOffset, capacityBytes, out entries, out skippedOutOfRange, out error);
				}

				byte[] raw = File.ReadAllBytes(path);
				if (!extIsBinary && raw.Length > 0 && raw[0] == (byte)':')
				{
					string maybeHex = Encoding.UTF8.GetString(raw);
					if (LooksLikeIntelHex(maybeHex) && ParseIntelHexBytes(maybeHex, baseOffset, capacityBytes, out entries, out skippedOutOfRange, out _))
					{
						formatLabel = "Intel HEX";
						return true;
					}
				}

				formatLabel = "Binary";
				int usable = Math.Max(0, Math.Min(raw.Length, capacityBytes - baseOffset));
				entries = new List<ByteEntry>(usable);
				for (int i = 0; i < raw.Length; i++)
				{
					long addr = (long)baseOffset + i;
					if (addr >= 0 && addr < capacityBytes) entries.Add(new ByteEntry((int)addr, raw[i]));
					else skippedOutOfRange++;
				}
				return true;
			}
			catch (Exception ex)
			{
				error = ex.Message;
				return false;
			}
		}

		public static bool ImportWords16(string path, int baseWordOffset, int capacityWords, bool littleEndian, out List<Word16Entry> entries, out int skippedOutOfRange, out string formatLabel, out string error)
		{
			entries = null;
			skippedOutOfRange = 0;
			formatLabel = string.Empty;
			error = string.Empty;

			if (!ValidateReadableFile(path, out error)) return false;

			try
			{
				string ext = Path.GetExtension(path) ?? string.Empty;
				bool extIsIntelHex = ext.Equals(".hex", StringComparison.OrdinalIgnoreCase)
					|| ext.Equals(".ihx", StringComparison.OrdinalIgnoreCase)
					|| ext.Equals(".ihex", StringComparison.OrdinalIgnoreCase);
				bool extIsPlainHex = ext.Equals(".mem", StringComparison.OrdinalIgnoreCase)
					|| ext.Equals(".txt", StringComparison.OrdinalIgnoreCase);

				if (extIsIntelHex || extIsPlainHex)
				{
					string text = File.ReadAllText(path);
					if (LooksLikeIntelHex(text))
					{
						if (!ParseIntelHexBytes(text, 0, capacityWords * 2, out List<ByteEntry> byteEntries, out int skippedB, out error))
							return false;
						formatLabel = littleEndian ? "Intel HEX (LE)" : "Intel HEX (BE)";
						PairBytesToWords16(byteEntries, baseWordOffset, capacityWords, littleEndian, out entries, out skippedOutOfRange);
						skippedOutOfRange += (skippedB + 1) / 2;
						return true;
					}

					formatLabel = "Plain HEX (16-bit)";
					return ParsePlainHexWords16(text, baseWordOffset, capacityWords, out entries, out skippedOutOfRange, out error);
				}

				byte[] raw = File.ReadAllBytes(path);
				formatLabel = littleEndian ? "Binary (LE)" : "Binary (BE)";
				int wordCount = (raw.Length + 1) / 2;
				entries = new List<Word16Entry>(Math.Min(wordCount, capacityWords));
				for (int w = 0; w < wordCount; w++)
				{
					byte b0 = raw[w * 2];
					byte b1 = (w * 2 + 1 < raw.Length) ? raw[w * 2 + 1] : (byte)0;
					ushort val = littleEndian ? (ushort)(b0 | (b1 << 8)) : (ushort)((b0 << 8) | b1);
					long addr = (long)baseWordOffset + w;
					if (addr >= 0 && addr < capacityWords) entries.Add(new Word16Entry((int)addr, val));
					else skippedOutOfRange++;
				}
				return true;
			}
			catch (Exception ex)
			{
				error = ex.Message;
				return false;
			}
		}

		public static bool ExportBinaryBytes(string path, Func<int, byte> readByte, int count, out string error)
		{
			error = string.Empty;
			try
			{
				EnsureParentDir(path);
				byte[] buf = new byte[count];
				for (int i = 0; i < count; i++) buf[i] = readByte(i);
				File.WriteAllBytes(path, buf);
				return true;
			}
			catch (Exception ex)
			{
				error = ex.Message;
				return false;
			}
		}

		public static bool ExportIntelHexBytes(string path, Func<int, byte> readByte, int count, bool trimTrailingZeros, out int writtenBytes, out string error)
		{
			writtenBytes = 0;
			error = string.Empty;
			try
			{
				EnsureParentDir(path);
				int end = count;
				if (trimTrailingZeros)
				{
					while (end > 0 && readByte(end - 1) == 0) end--;
				}

				const int recordSize = 16;
				using StreamWriter sw = new(path, false, Encoding.ASCII);
				int currentUpper = -1;
				byte[] row = new byte[recordSize];

				for (int addr = 0; addr < end; addr += recordSize)
				{
					int len = Math.Min(recordSize, end - addr);
					bool allZero = trimTrailingZeros && end > 256;
					for (int i = 0; i < len; i++)
					{
						byte b = readByte(addr + i);
						row[i] = b;
						if (b != 0) allZero = false;
					}
					if (allZero) continue;

					int upper = (addr >> 16) & 0xFFFF;
					if (upper != currentUpper && (upper != 0 || currentUpper != -1))
					{
						currentUpper = upper;
						WriteIntelHexRecord(sw, 0, 0x04, new[] { (byte)(upper >> 8), (byte)(upper & 0xFF) }, 2);
					}
					else if (currentUpper == -1)
					{
						currentUpper = 0;
					}

					WriteIntelHexRecord(sw, addr & 0xFFFF, 0x00, row, len);
					writtenBytes += len;
				}

				sw.WriteLine(":00000001FF");
				return true;
			}
			catch (Exception ex)
			{
				error = ex.Message;
				return false;
			}
		}

		public static bool ExportBinaryWords16(string path, Func<int, ushort> readWord, int count, bool littleEndian, out string error)
		{
			return ExportBinaryBytes(path, byteIdx =>
			{
				ushort w = readWord(byteIdx >> 1);
				bool isSecond = (byteIdx & 1) == 1;
				if (littleEndian) return isSecond ? (byte)(w >> 8) : (byte)(w & 0xFF);
				return isSecond ? (byte)(w & 0xFF) : (byte)(w >> 8);
			}, count * 2, out error);
		}

		public static bool ExportIntelHexWords16(string path, Func<int, ushort> readWord, int count, bool littleEndian, bool trimTrailingZeros, out int writtenBytes, out string error)
		{
			return ExportIntelHexBytes(path, byteIdx =>
			{
				ushort w = readWord(byteIdx >> 1);
				bool isSecond = (byteIdx & 1) == 1;
				if (littleEndian) return isSecond ? (byte)(w >> 8) : (byte)(w & 0xFF);
				return isSecond ? (byte)(w & 0xFF) : (byte)(w >> 8);
			}, count * 2, trimTrailingZeros, out writtenBytes, out error);
		}

		public static string FormatFileSize(long bytes)
		{
			if (bytes < 1024) return $"{bytes} B";
			if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
			return $"{bytes / (1024.0 * 1024.0):0.##} MB";
		}

		static bool ValidateReadableFile(string path, out string error)
		{
			error = string.Empty;
			if (string.IsNullOrWhiteSpace(path))
			{
				error = "Enter a file path.";
				return false;
			}
			if (!File.Exists(path))
			{
				error = "File not found.";
				return false;
			}
			FileInfo fi = new(path);
			if (fi.Length > MaxFileSizeBytes)
			{
				error = $"File too large ({FormatFileSize(fi.Length)} > 16 MB).";
				return false;
			}
			return true;
		}

		static void EnsureParentDir(string path)
		{
			string dir = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
		}

		static void WriteIntelHexRecord(StreamWriter sw, int address, byte recType, byte[] data, int length)
		{
			int sum = length + ((address >> 8) & 0xFF) + (address & 0xFF) + recType;
			sw.Write(':');
			sw.Write(length.ToString("X2"));
			sw.Write(address.ToString("X4"));
			sw.Write(recType.ToString("X2"));
			for (int i = 0; i < length; i++)
			{
				byte b = data[i];
				sum += b;
				sw.Write(b.ToString("X2"));
			}
			byte checksum = (byte)((-sum) & 0xFF);
			sw.WriteLine(checksum.ToString("X2"));
		}

		static bool LooksLikeIntelHex(string text)
		{
			using StringReader sr = new(text);
			string line;
			while ((line = sr.ReadLine()) != null)
			{
				string t = line.Trim();
				if (t.Length == 0) continue;
				return t[0] == ':' && t.Length >= 11;
			}
			return false;
		}

		static bool ParseIntelHexBytes(string text, int baseOffset, int capacityBytes, out List<ByteEntry> entries, out int skippedOutOfRange, out string error)
		{
			entries = new List<ByteEntry>();
			skippedOutOfRange = 0;
			error = string.Empty;
			long upperAddr = 0;
			int lineNo = 0;

			using StringReader sr = new(text);
			string line;
			while ((line = sr.ReadLine()) != null)
			{
				lineNo++;
				string t = line.Trim();
				if (t.Length == 0) continue;
				if (t[0] != ':')
				{
					error = $"Intel HEX line {lineNo}: expected ':'.";
					return false;
				}
				if (t.Length < 11 || ((t.Length - 1) & 1) != 0)
				{
					error = $"Intel HEX line {lineNo}: invalid length.";
					return false;
				}

				if (!TryParseHexByte(t, 1, out byte byteCount)
					|| !TryParseHexByte(t, 3, out byte addrHi)
					|| !TryParseHexByte(t, 5, out byte addrLo)
					|| !TryParseHexByte(t, 7, out byte recType))
				{
					error = $"Intel HEX line {lineNo}: invalid header hex.";
					return false;
				}

				int expectedLen = 1 + (4 + byteCount + 1) * 2;
				if (t.Length != expectedLen)
				{
					error = $"Intel HEX line {lineNo}: byte count mismatch.";
					return false;
				}

				int sum = byteCount + addrHi + addrLo + recType;
				int recAddr = (addrHi << 8) | addrLo;

				if (recType == 0x00) // Data
				{
					for (int i = 0; i < byteCount; i++)
					{
						if (!TryParseHexByte(t, 9 + i * 2, out byte b))
						{
							error = $"Intel HEX line {lineNo}: bad data hex.";
							return false;
						}
						sum += b;
						long fullAddr = upperAddr + recAddr + i + baseOffset;
						if (fullAddr >= 0 && fullAddr < capacityBytes) entries.Add(new ByteEntry((int)fullAddr, b));
						else skippedOutOfRange++;
					}
				}
				else if (recType == 0x01) // EOF
				{
					if (!TryParseHexByte(t, 9 + byteCount * 2, out byte cks) || ((sum + cks) & 0xFF) != 0)
					{
						error = $"Intel HEX line {lineNo}: bad EOF checksum.";
						return false;
					}
					break;
				}
				else if (recType == 0x02 && byteCount == 2) // Extended Segment Address
				{
					if (!TryParseHexByte(t, 9, out byte sHi) || !TryParseHexByte(t, 11, out byte sLo))
					{
						error = $"Intel HEX line {lineNo}: bad segment address.";
						return false;
					}
					sum += sHi + sLo;
					upperAddr = (long)((sHi << 8) | sLo) << 4;
				}
				else if (recType == 0x04 && byteCount == 2) // Extended Linear Address
				{
					if (!TryParseHexByte(t, 9, out byte lHi) || !TryParseHexByte(t, 11, out byte lLo))
					{
						error = $"Intel HEX line {lineNo}: bad linear address.";
						return false;
					}
					sum += lHi + lLo;
					upperAddr = (long)((lHi << 8) | lLo) << 16;
				}
				else
				{
					// Skip Start Segment/Linear Address records (0x03 / 0x05) after validating checksum
					for (int i = 0; i < byteCount; i++)
					{
						if (!TryParseHexByte(t, 9 + i * 2, out byte b))
						{
							error = $"Intel HEX line {lineNo}: bad hex.";
							return false;
						}
						sum += b;
					}
				}

				if (!TryParseHexByte(t, 9 + byteCount * 2, out byte checksum) || ((sum + checksum) & 0xFF) != 0)
				{
					error = $"Intel HEX line {lineNo}: checksum error.";
					return false;
				}
			}

			return true;
		}

		static bool ParsePlainHexBytes(string text, int baseOffset, int capacityBytes, out List<ByteEntry> entries, out int skippedOutOfRange, out string error)
		{
			entries = new List<ByteEntry>();
			skippedOutOfRange = 0;
			error = string.Empty;
			long cursor = baseOffset;
			int lineNo = 0;

			using StringReader sr = new(text);
			string line;
			while ((line = sr.ReadLine()) != null)
			{
				lineNo++;
				string stripped = StripLineComment(line);
				string[] tokens = stripped.Split(new[] { ' ', '\t', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
				for (int i = 0; i < tokens.Length; i++)
				{
					string tok = tokens[i].Trim();
					if (tok.Length == 0) continue;
					if (tok[0] == '@')
					{
						if (!int.TryParse(tok.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int newAddr))
						{
							error = $"Line {lineNo}: invalid address '{tok}'.";
							return false;
						}
						cursor = (long)baseOffset + newAddr;
						continue;
					}
					if (tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) tok = tok.Substring(2);
					if (tok.Length > 2 && (tok.Length & 1) == 0)
					{
						// Packed hex string like A1B2C3D4
						for (int k = 0; k < tok.Length; k += 2)
						{
							if (!TryParseHexByte(tok, k, out byte pb))
							{
								error = $"Line {lineNo}: invalid hex '{tokens[i]}'.";
								return false;
							}
							if (cursor >= 0 && cursor < capacityBytes) entries.Add(new ByteEntry((int)cursor, pb));
							else skippedOutOfRange++;
							cursor++;
						}
						continue;
					}
					if (!byte.TryParse(tok, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte val))
					{
						error = $"Line {lineNo}: invalid hex byte '{tokens[i]}'.";
						return false;
					}
					if (cursor >= 0 && cursor < capacityBytes) entries.Add(new ByteEntry((int)cursor, val));
					else skippedOutOfRange++;
					cursor++;
				}
			}
			return true;
		}

		static bool ParsePlainHexWords16(string text, int baseWordOffset, int capacityWords, out List<Word16Entry> entries, out int skippedOutOfRange, out string error)
		{
			entries = new List<Word16Entry>();
			skippedOutOfRange = 0;
			error = string.Empty;
			long cursor = baseWordOffset;
			int lineNo = 0;

			using StringReader sr = new(text);
			string line;
			while ((line = sr.ReadLine()) != null)
			{
				lineNo++;
				string stripped = StripLineComment(line);
				string[] tokens = stripped.Split(new[] { ' ', '\t', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
				for (int i = 0; i < tokens.Length; i++)
				{
					string tok = tokens[i].Trim();
					if (tok.Length == 0) continue;
					if (tok[0] == '@')
					{
						if (!int.TryParse(tok.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int newAddr))
						{
							error = $"Line {lineNo}: invalid address '{tok}'.";
							return false;
						}
						cursor = (long)baseWordOffset + newAddr;
						continue;
					}
					if (tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) tok = tok.Substring(2);
					tok = tok.Replace("_", "");
					if (!ushort.TryParse(tok, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort val))
					{
						error = $"Line {lineNo}: invalid 16-bit hex '{tokens[i]}'.";
						return false;
					}
					if (cursor >= 0 && cursor < capacityWords) entries.Add(new Word16Entry((int)cursor, val));
					else skippedOutOfRange++;
					cursor++;
				}
			}
			return true;
		}

		static void PairBytesToWords16(List<ByteEntry> byteEntries, int baseWordOffset, int capacityWords, bool littleEndian, out List<Word16Entry> words, out int skipped)
		{
			Dictionary<int, (byte b0, byte b1)> map = new();
			for (int i = 0; i < byteEntries.Count; i++)
			{
				int wIdx = byteEntries[i].Address >> 1;
				map.TryGetValue(wIdx, out var pair);
				if ((byteEntries[i].Address & 1) == 0) pair.b0 = byteEntries[i].Value;
				else pair.b1 = byteEntries[i].Value;
				map[wIdx] = pair;
			}

			words = new List<Word16Entry>(map.Count);
			skipped = 0;
			foreach (var kv in map)
			{
				long dst = (long)baseWordOffset + kv.Key;
				if (dst >= 0 && dst < capacityWords)
				{
					ushort v = littleEndian
						? (ushort)(kv.Value.b0 | (kv.Value.b1 << 8))
						: (ushort)((kv.Value.b0 << 8) | kv.Value.b1);
					words.Add(new Word16Entry((int)dst, v));
				}
				else
				{
					skipped++;
				}
			}
		}

		static string StripLineComment(string line)
		{
			int iSlash = line.IndexOf("//", StringComparison.Ordinal);
			int iHash = line.IndexOf('#');
			int cut = -1;
			if (iSlash >= 0) cut = iSlash;
			if (iHash >= 0 && (cut < 0 || iHash < cut)) cut = iHash;
			return cut >= 0 ? line.Substring(0, cut) : line;
		}

		static bool TryParseHexByte(string s, int index, out byte value)
		{
			value = 0;
			int hi = HexNibble(s[index]);
			int lo = HexNibble(s[index + 1]);
			if (hi < 0 || lo < 0) return false;
			value = (byte)((hi << 4) | lo);
			return true;
		}

		static int HexNibble(char c)
		{
			if (c >= '0' && c <= '9') return c - '0';
			if (c >= 'a' && c <= 'f') return c - 'a' + 10;
			if (c >= 'A' && c <= 'F') return c - 'A' + 10;
			return -1;
		}
	}
}
