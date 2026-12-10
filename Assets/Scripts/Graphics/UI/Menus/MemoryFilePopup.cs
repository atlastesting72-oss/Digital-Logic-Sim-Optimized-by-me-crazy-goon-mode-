using System;
using System.Collections.Generic;
using System.IO;
using DLS.Game;
using DLS.SaveSystem;
using Seb.Helpers;
using Seb.Types;
using Seb.Vis;
using Seb.Vis.UI;
using UnityEngine;

namespace DLS.Graphics
{
	// Shared in-app cross-platform file browser & importer/exporter overlay for .bin / .hex / .mem / .txt.
	// Used inside RamEditMenu (8-bit RAM & ROM 4K/64K) and RomEditMenu (16-bit ROM 256x16) with zero native plugins.
	public static class MemoryFilePopup
	{
		struct DirEntry
		{
			public string Name;
			public string FullPath;
			public string SizeLabel;
			public bool IsDir;
		}

		static bool isOpen;
		static bool is16BitMode;
		static bool allowImport;
		static bool filterMemoryExts = true;
		static int capacityItems;
		static string titleLabel = "FILE I/O";
		static string currentDir = string.Empty;
		static string statusMessage = string.Empty;
		static bool statusIsError;
		static int selectedIndex = -1;

		static readonly List<DirEntry> entries = new();

		static Func<int, byte> readByteCallback;
		static Action<List<MemoryFileIO.ByteEntry>> applyBytesCallback;
		static Func<int, ushort> readWord16Callback;
		static Action<List<MemoryFileIO.Word16Entry>> applyWords16Callback;

		static readonly UIHandle ID_FileListScroll = new("MemFilePopup_Scroll");
		static readonly UIHandle ID_PathInput = new("MemFilePopup_Path");
		static readonly UIHandle ID_OffsetInput = new("MemFilePopup_Offset");
		static readonly UIHandle ID_EndianWheel = new("MemFilePopup_Endian");
		static readonly string[] EndianOptions = { "BIG ENDIAN", "LITTLE ENDIAN" };
		static readonly UI.ScrollViewDrawElementFunc drawEntryFunc = DrawDirEntry;

		static Bounds2D listBounds;
		const float RowHeight = 2.4f;

		public static bool IsOpen => isOpen;

		public static void OpenForBytes(
			string title,
			int byteCapacity,
			bool canImport,
			Func<int, byte> readByte,
			Action<List<MemoryFileIO.ByteEntry>> onImportBytes)
		{
			is16BitMode = false;
			allowImport = canImport;
			capacityItems = byteCapacity;
			titleLabel = title;
			readByteCallback = readByte;
			applyBytesCallback = onImportBytes;
			readWord16Callback = null;
			applyWords16Callback = null;
			InitOpenState(SanitizeDefaultFileName(title) + ".bin");
		}

		public static void OpenForWords16(
			string title,
			int wordCapacity,
			bool canImport,
			Func<int, ushort> readWord,
			Action<List<MemoryFileIO.Word16Entry>> onImportWords)
		{
			is16BitMode = true;
			allowImport = canImport;
			capacityItems = wordCapacity;
			titleLabel = title;
			readWord16Callback = readWord;
			applyWords16Callback = onImportWords;
			readByteCallback = null;
			applyBytesCallback = null;
			InitOpenState(SanitizeDefaultFileName(title) + ".bin");
		}

		public static void Close()
		{
			isOpen = false;
			readByteCallback = null;
			applyBytesCallback = null;
			readWord16Callback = null;
			applyWords16Callback = null;
		}

		static void InitOpenState(string defaultFileName)
		{
			isOpen = true;
			statusMessage = "Formats: .bin/.rom (raw), .hex (Intel HEX), .mem/.txt (hex text)";
			statusIsError = false;
			selectedIndex = -1;

			string projDir = GetProjectMemoryDir(createIfMissing: true);
			if (string.IsNullOrEmpty(currentDir) || !Directory.Exists(currentDir))
			{
				currentDir = !string.IsNullOrEmpty(projDir) && Directory.Exists(projDir)
					? projDir
					: GetHomeDir();
			}

			UI.GetInputFieldState(ID_PathInput).SetText(defaultFileName, focus: false);
			UI.GetInputFieldState(ID_OffsetInput).SetText("0x0", focus: false);
			UI.GetScrollbarState(ID_FileListScroll).scrollY = 0;
			RefreshDirectoryListing();
		}

		public static void Draw()
		{
			if (!isOpen) return;

			MenuHelper.DrawBackgroundOverlay();

			float panelW = UI.Width * 0.68f;
			float listH = UI.Height * 0.44f;
			float spacing = 0.7f;
			Vector2 topLeft = new(UI.Centre.x - panelW * 0.5f, UI.Centre.y + UI.Height * 0.39f);

			Draw.ID panelID = UI.ReservePanel();
			using (UI.BeginBoundsScope(true))
			{
				Vector2 pos = topLeft;

				// Header
				MenuHelper.DrawCentredTextWithBackground($"{titleLabel}  —  IMPORT / EXPORT (.BIN / .HEX)", pos, new Vector2(panelW, 2.7f), Anchor.TopLeft, Color.white, ColHelper.MakeCol(0.16f), true);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

				// Quick navigation row: PROJECT | HOME | UP .. | FILTER toggle
				float navW = (panelW - spacing * 3f) * 0.25f;
				bool goProj = UI.Button("PROJECT DIR", MenuHelper.Theme.ButtonTheme, pos, new Vector2(navW, 2.5f), true, false, false, Anchor.TopLeft);
				bool goHome = UI.Button("HOME", MenuHelper.Theme.ButtonTheme, pos + Vector2.right * (navW + spacing), new Vector2(navW, 2.5f), true, false, false, Anchor.TopLeft);
				bool goUp = UI.Button("UP ..", MenuHelper.Theme.ButtonTheme, pos + Vector2.right * ((navW + spacing) * 2f), new Vector2(navW, 2.5f), true, false, false, Anchor.TopLeft);
				string filterLabel = filterMemoryExts ? "FILTER: MEM" : "FILTER: ALL";
				bool toggleFilter = UI.Button(filterLabel, MenuHelper.Theme.ButtonTheme, pos + Vector2.right * ((navW + spacing) * 3f), new Vector2(navW, 2.5f), true, false, false, Anchor.TopLeft);
				pos = new Vector2(topLeft.x, pos.y - 2.5f - spacing * 0.7f);

				// Current directory bar (truncated from left if very long)
				string dirDisplay = TruncateLeft(currentDir, 68);
				MenuHelper.DrawCentredTextWithBackground(dirDisplay, pos, new Vector2(panelW, 2.0f), Anchor.TopLeft, ColHelper.MakeCol(0.75f), ColHelper.MakeCol(0.12f), false);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * (spacing * 0.7f);

				// Directory listing scroll view
				listBounds = Bounds2D.CreateFromTopLeftAndSize(pos, new Vector2(panelW, listH));
				UI.DrawScrollView(ID_FileListScroll, listBounds.TopLeft, listBounds.Size, 0, Anchor.TopLeft, DrawSettings.ActiveUITheme.ScrollTheme, drawEntryFunc, entries.Count);
				pos = new Vector2(topLeft.x, listBounds.Bottom - spacing);

				// File path / filename input + Load Offset input (and Endian wheel for 16-bit ROM)
				InputFieldTheme fieldTheme = MenuHelper.Theme.ChipNameInputField;
				fieldTheme.fontSize = MenuHelper.Theme.FontSizeRegular;

				float offsetW = is16BitMode ? panelW * 0.18f : panelW * 0.24f;
				float endianW = is16BitMode ? panelW * 0.25f : 0f;
				float pathW = panelW - offsetW - spacing - (is16BitMode ? endianW + spacing : 0f);

				UI.DrawText("FILE OR PATH:", MenuHelper.Theme.FontBold, MenuHelper.Theme.FontSizeRegular * 0.85f, pos + Vector2.down * 0.1f, Anchor.TopLeft, ColHelper.MakeCol(0.75f));
				UI.DrawText("LOAD OFFSET:", MenuHelper.Theme.FontBold, MenuHelper.Theme.FontSizeRegular * 0.85f, pos + new Vector2(pathW + spacing, -0.1f), Anchor.TopLeft, ColHelper.MakeCol(0.75f));
				if (is16BitMode)
				{
					UI.DrawText("BYTE ORDER:", MenuHelper.Theme.FontBold, MenuHelper.Theme.FontSizeRegular * 0.85f, pos + new Vector2(pathW + offsetW + spacing * 2f, -0.1f), Anchor.TopLeft, ColHelper.MakeCol(0.75f));
				}
				pos += Vector2.down * 1.45f;

				InputFieldState pathField = UI.InputField(ID_PathInput, fieldTheme, pos, new Vector2(pathW, 2.8f), "filename.bin or /full/path.hex", Anchor.TopLeft, 0.7f);
				InputFieldState offsetField = UI.InputField(ID_OffsetInput, fieldTheme, pos + Vector2.right * (pathW + spacing), new Vector2(offsetW, 2.8f), "0x0", Anchor.TopLeft, 0.6f);
				bool littleEndian = false;
				if (is16BitMode)
				{
					int eIdx = UI.WheelSelector(ID_EndianWheel, EndianOptions, pos + Vector2.right * (pathW + offsetW + spacing * 2f), new Vector2(endianW, 2.8f), MenuHelper.Theme.OptionsWheel, Anchor.TopLeft);
					littleEndian = eIdx == 1;
				}
				pos = new Vector2(topLeft.x, pos.y - 2.8f - spacing);

				// Status line
				Color statusCol = statusIsError ? new Color(1f, 0.45f, 0.42f) : new Color(0.76f, 0.94f, 0.72f);
				MenuHelper.DrawCentredTextWithBackground(statusMessage, pos, new Vector2(panelW, 2.1f), Anchor.TopLeft, statusCol, ColHelper.MakeCol(0.13f), false);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

				// Action buttons: IMPORT | EXPORT .BIN | EXPORT .HEX | CLOSE
				float btnW = (panelW - spacing * 3f) * 0.25f;
				bool doImport = UI.Button("IMPORT", MenuHelper.Theme.ButtonTheme, pos, new Vector2(btnW, 2.9f), allowImport, false, false, Anchor.TopLeft);
				bool doExportBin = UI.Button("EXPORT .BIN", MenuHelper.Theme.ButtonTheme, pos + Vector2.right * (btnW + spacing), new Vector2(btnW, 2.9f), true, false, false, Anchor.TopLeft);
				bool doExportHex = UI.Button("EXPORT .HEX", MenuHelper.Theme.ButtonTheme, pos + Vector2.right * ((btnW + spacing) * 2f), new Vector2(btnW, 2.9f), true, false, false, Anchor.TopLeft);
				bool doClose = UI.Button("CLOSE", MenuHelper.Theme.ButtonTheme, pos + Vector2.right * ((btnW + spacing) * 3f), new Vector2(btnW, 2.9f), true, false, false, Anchor.TopLeft);
				UI.OverridePreviousBounds(Bounds2D.CreateFromTopLeftAndSize(pos, new Vector2(panelW, 2.9f)));

				MenuHelper.DrawReservedMenuPanel(panelID, UI.GetCurrentBoundsScope());

				// ---- Handle navigation ----
				if (goProj)
				{
					string p = GetProjectMemoryDir(createIfMissing: true);
					if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) NavigateTo(p);
				}
				else if (goHome)
				{
					NavigateTo(GetHomeDir());
				}
				else if (goUp)
				{
					try
					{
						DirectoryInfo parent = Directory.GetParent(currentDir);
						if (parent != null && parent.Exists) NavigateTo(parent.FullName);
					}
					catch (Exception) { }
				}
				else if (toggleFilter)
				{
					filterMemoryExts = !filterMemoryExts;
					RefreshDirectoryListing();
				}

				// ---- Handle import/export ----
				if (doImport && allowImport)
				{
					HandleImport(pathField.text, offsetField.text, littleEndian);
				}
				else if (doExportBin)
				{
					HandleExport(pathField.text, asIntelHex: false, littleEndian);
				}
				else if (doExportHex)
				{
					HandleExport(pathField.text, asIntelHex: true, littleEndian);
				}
				else if (doClose || KeyboardShortcuts.CancelShortcutTriggered)
				{
					Close();
				}
			}
		}

		static void DrawDirEntry(Vector2 topLeft, float width, int index, bool isLayoutPass)
		{
			Bounds2D rowBounds = Bounds2D.CreateFromTopLeftAndSize(topLeft, new Vector2(width, RowHeight));
			if (!isLayoutPass && rowBounds.Overlaps(listBounds) && index >= 0 && index < entries.Count)
			{
				DirEntry e = entries[index];
				bool isSel = index == selectedIndex;
				Color bg = isSel
					? new Color(0.24f, 0.42f, 0.34f)
					: (index % 2 == 0 ? ColHelper.MakeCol(0.16f) : ColHelper.MakeCol(0.135f));

				ButtonTheme rowTheme = MenuHelper.Theme.ButtonTheme;
				if (UI.Button(string.Empty, rowTheme, topLeft, new Vector2(width, RowHeight), true, false, false, Anchor.TopLeft))
				{
					if (e.IsDir)
					{
						NavigateTo(e.FullPath);
					}
					else
					{
						selectedIndex = index;
						UI.GetInputFieldState(ID_PathInput).SetText(e.Name, focus: false);
						statusMessage = $"Selected {e.Name} ({e.SizeLabel})";
						statusIsError = false;
					}
				}

				// Paint clean row background overlay + crisp text so alternating/selected colors read clearly
				UI.DrawPanel(rowBounds, bg);
				Color nameCol = e.IsDir ? new Color(0.62f, 0.85f, 1f) : Color.white;
				string label = e.IsDir ? $"[DIR]  {e.Name}" : e.Name;
				if (label.Length > 52) label = label.Substring(0, 49) + "...";
				UI.DrawText(label, MenuHelper.Theme.FontBold, MenuHelper.Theme.FontSizeRegular * 0.92f, rowBounds.CentreLeft + Vector2.right * 0.8f, Anchor.TextCentreLeft, nameCol);

				if (!e.IsDir && !string.IsNullOrEmpty(e.SizeLabel))
				{
					UI.DrawText(e.SizeLabel, MenuHelper.Theme.FontBold, MenuHelper.Theme.FontSizeRegular * 0.85f, rowBounds.CentreRight + Vector2.left * 0.8f, Anchor.TextCentreRight, ColHelper.MakeCol(0.65f));
				}
			}

			UI.OverridePreviousBounds(rowBounds);
		}

		static void HandleImport(string rawPath, string rawOffset, bool littleEndian)
		{
			string fullPath = MemoryFileIO.ExpandPath(rawPath, currentDir);
			if (Directory.Exists(fullPath))
			{
				NavigateTo(fullPath);
				return;
			}

			if (!MemoryFileIO.TryParseAddress(rawOffset, out int offset))
			{
				SetStatus($"Invalid offset '{rawOffset}' (use decimal or 0xHEX).", isError: true);
				return;
			}

			if (offset >= capacityItems)
			{
				SetStatus($"Offset 0x{offset:X} is past end of memory ({capacityItems}).", isError: true);
				return;
			}

			if (is16BitMode)
			{
				if (!MemoryFileIO.ImportWords16(fullPath, offset, capacityItems, littleEndian, out List<MemoryFileIO.Word16Entry> words, out int skipped, out string fmt, out string err))
				{
					SetStatus(err, isError: true);
					return;
				}
				applyWords16Callback?.Invoke(words);
				string clipNote = skipped > 0 ? $" ({skipped} clipped)" : string.Empty;
				SetStatus($"Staged {words.Count} word(s) [{fmt}] @ 0x{offset:X}{clipNote}. Press CONFIRM to apply.", isError: false);
			}
			else
			{
				if (!MemoryFileIO.ImportBytes(fullPath, offset, capacityItems, out List<MemoryFileIO.ByteEntry> bytes, out int skipped, out string fmt, out string err))
				{
					SetStatus(err, isError: true);
					return;
				}
				applyBytesCallback?.Invoke(bytes);
				string clipNote = skipped > 0 ? $" ({skipped} clipped)" : string.Empty;
				SetStatus($"Staged {bytes.Count:N0} B [{fmt}] @ 0x{offset:X}{clipNote}. Press CONFIRM to apply.", isError: false);
			}
		}

		static void HandleExport(string rawPath, bool asIntelHex, bool littleEndian)
		{
			string trimmed = string.IsNullOrWhiteSpace(rawPath)
				? SanitizeDefaultFileName(titleLabel) + (asIntelHex ? ".hex" : ".bin")
				: rawPath.Trim();

			// Automatically adjust extension when user toggles between .bin and .hex export buttons
			string desiredExt = asIntelHex ? ".hex" : ".bin";
			string curExt = Path.GetExtension(trimmed);
			if (string.IsNullOrEmpty(curExt))
			{
				trimmed += desiredExt;
			}
			else if (asIntelHex && curExt.Equals(".bin", StringComparison.OrdinalIgnoreCase))
			{
				trimmed = Path.ChangeExtension(trimmed, ".hex");
			}
			else if (!asIntelHex && curExt.Equals(".hex", StringComparison.OrdinalIgnoreCase))
			{
				trimmed = Path.ChangeExtension(trimmed, ".bin");
			}

			string fullPath = MemoryFileIO.ExpandPath(trimmed, currentDir);
			bool ok;
			string err;
			int writtenBytes;

			if (is16BitMode)
			{
				if (asIntelHex)
				{
					// Complete image (no zero-row skipping / trailing trim): imports overlay only the addresses present in the
					// file, so a sparse export could not restore zeroed bytes on re-import
					ok = MemoryFileIO.ExportIntelHexWords16(fullPath, readWord16Callback, capacityItems, littleEndian, false, out writtenBytes, out err);
				}
				else
				{
					ok = MemoryFileIO.ExportBinaryWords16(fullPath, readWord16Callback, capacityItems, littleEndian, out err);
					writtenBytes = capacityItems * 2;
				}
			}
			else
			{
				if (asIntelHex)
				{
					// Complete image so export -> edit -> import round-trips exactly (see the 16-bit case above)
					ok = MemoryFileIO.ExportIntelHexBytes(fullPath, readByteCallback, capacityItems, false, out writtenBytes, out err);
				}
				else
				{
					ok = MemoryFileIO.ExportBinaryBytes(fullPath, readByteCallback, capacityItems, out err);
					writtenBytes = capacityItems;
				}
			}

			if (!ok)
			{
				SetStatus(err, isError: true);
				return;
			}

			UI.GetInputFieldState(ID_PathInput).SetText(Path.GetFileName(fullPath), focus: false);
			RefreshDirectoryListing();
			string kind = asIntelHex ? "Intel HEX" : "Binary";
			SetStatus($"Exported {writtenBytes:N0} B ({kind}) -> {Path.GetFileName(fullPath)}", isError: false);
		}

		static void NavigateTo(string dirPath)
		{
			if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath)) return;
			currentDir = dirPath;
			selectedIndex = -1;
			UI.GetScrollbarState(ID_FileListScroll).scrollY = 0;
			RefreshDirectoryListing();
		}

		static void RefreshDirectoryListing()
		{
			entries.Clear();
			if (string.IsNullOrEmpty(currentDir) || !Directory.Exists(currentDir)) return;

			try
			{
				string[] dirs = Directory.GetDirectories(currentDir);
				Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
				for (int i = 0; i < dirs.Length; i++)
				{
					string name = Path.GetFileName(dirs[i]);
					if (string.IsNullOrEmpty(name) || name.StartsWith(".")) continue;
					entries.Add(new DirEntry { Name = name, FullPath = dirs[i], IsDir = true });
				}

				string[] files = Directory.GetFiles(currentDir);
				Array.Sort(files, StringComparer.OrdinalIgnoreCase);
				for (int i = 0; i < files.Length; i++)
				{
					string name = Path.GetFileName(files[i]);
					if (string.IsNullOrEmpty(name) || name.StartsWith(".")) continue;
					if (filterMemoryExts && !MemoryFileIO.IsMemoryExtension(name)) continue;
					long len = 0;
					try { len = new FileInfo(files[i]).Length; } catch (Exception) { }
					entries.Add(new DirEntry
					{
						Name = name,
						FullPath = files[i],
						SizeLabel = MemoryFileIO.FormatFileSize(len),
						IsDir = false
					});
				}
			}
			catch (Exception ex)
			{
				SetStatus("Cannot read folder: " + ex.Message, isError: true);
			}
		}

		static string GetProjectMemoryDir(bool createIfMissing)
		{
			try
			{
				string projName = Project.ActiveProject != null ? Project.ActiveProject.description.ProjectName : null;
				if (string.IsNullOrEmpty(projName)) return string.Empty;
				string dir = SavePaths.GetProjectMemoryPath(projName);
				if (createIfMissing && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
				return dir;
			}
			catch (Exception)
			{
				return string.Empty;
			}
		}

		static string GetHomeDir()
		{
			string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			return !string.IsNullOrEmpty(home) && Directory.Exists(home) ? home : Directory.GetCurrentDirectory();
		}

		static string SanitizeDefaultFileName(string name)
		{
			if (string.IsNullOrWhiteSpace(name)) return "memory";
			char[] chars = name.Trim().ToLowerInvariant().ToCharArray();
			for (int i = 0; i < chars.Length; i++)
			{
				char c = chars[i];
				if (c == '\u00d7') chars[i] = 'x';
				else if (!char.IsLetterOrDigit(c) && c != '-' && c != '_') chars[i] = '_';
			}
			return new string(chars);
		}

		static string TruncateLeft(string s, int maxLen)
		{
			if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return s ?? string.Empty;
			return "..." + s.Substring(s.Length - (maxLen - 3));
		}

		static void SetStatus(string msg, bool isError)
		{
			statusMessage = msg;
			statusIsError = isError;
		}
	}
}
