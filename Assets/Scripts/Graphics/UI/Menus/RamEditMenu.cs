using System;
using System.Collections.Generic;
using System.Text;
using DLS.Description;
using DLS.Game;
using DLS.SaveSystem;
using DLS.Simulation;
using Seb.Helpers;
using Seb.Types;
using Seb.Vis;
using Seb.Vis.UI;
using UnityEngine;

namespace DLS.Graphics
{
	// Live paged inspector / editor for volatile built-in byte RAM chips (256B, 4KB, 128KB, 1MB, and dev.RAM-8).
	// Allocates at most 256 row UIHandles at a time so even 1 MB (1,048,576 bytes) opens instantaneously.
	// Edits are staged in a sparse overlay until CONFIRM (CANCEL leaves live RAM untouched).
	// RAM contents are volatile and are never serialized into chip save files.
	public static class RamEditMenu
	{
		const int PageSize = 256;
		const int DataBitCount = 8;

		static readonly string[] DataDisplayOptions =
		{
			"Unsigned Decimal",
			"Signed Decimal",
			"Binary",
			"HEX"
		};

		static DataDisplayMode[] allDisplayModes;
		static DataDisplayMode dataDisplayMode;

		static SubChipInstance ramSubChip;
		static SimChip ramSimChip;
		static bool isPersistentRom;
		static bool isReadOnly;
		static int totalBytes;
		static int totalPages;
		static int currentPage;
		static int pageRowCount;
		static int hexAddrDigits;
		static int decAddrDigits;
		static float valueTextPad;
		static int liveHighlightAddr = -1;

		static UIHandle ID_scrollbar;
		static UIHandle ID_DataDisplayMode;
		static UIHandle ID_JumpAddrInput;
		static int focusedRowIndex;
		static UIHandle[] IDS_inputRow;
		static string[] rowNumberStrings;
		static byte[] pageLoadedValues; // snapshot loaded into IDS_inputRow so we detect actual edits cleanly

		// Sparse staged edits so switching pages keeps unsaved edits without copying 1 MB of RAM
		static readonly Dictionary<int, byte> stagedEdits = new();
		static PendingBulkOp pendingBulkOp;
		static uint pendingRandomSeed;

		static readonly UI.ScrollViewDrawElementFunc scrollViewDrawElementFunc = DrawScrollEntry;
		static readonly Func<string, bool> inputStringValidator = ValidateInputString;
		static readonly Func<string, bool> addrStringValidator = ValidateAddressString;

		static Bounds2D scrollViewBounds;

		static float textPad => 0.52f;
		static float rowHeight => 2.5f;

		public static void DrawMenu()
		{
			if (MemoryFilePopup.IsOpen)
			{
				MemoryFilePopup.Draw();
				return;
			}

			MenuHelper.DrawBackgroundOverlay();

			// If chip was just placed and SimThread hadn't materialized it when menu opened, resolve lazily
			if (ramSimChip == null && ramSubChip != null && Project.ActiveProject != null)
			{
				if (Project.ActiveProject.TryGetViewedSubSimChip(ramSubChip.ID, out SimChip resolved) && resolved?.InternalState != null)
				{
					ramSimChip = resolved;
					LoadCurrentPageIntoFields(focusedRowIndex);
				}
			}

			liveHighlightAddr = (ramSimChip != null && Simulator.TryGetRamCurrentAddress(ramSimChip, out int curAddr)) ? curAddr : -1;

			// ---- Draw paged RAM contents ----
			scrollViewBounds = Bounds2D.CreateFromCentreAndSize(UI.Centre + Vector2.left * (UI.Width * 0.04f), new Vector2(UI.Width * 0.42f, UI.Height * 0.8f));

			ScrollViewTheme scrollTheme = DrawSettings.ActiveUITheme.ScrollTheme;
			UI.DrawScrollView(ID_scrollbar, scrollViewBounds.TopLeft, scrollViewBounds.Size, 0, Anchor.TopLeft, scrollTheme, scrollViewDrawElementFunc, pageRowCount);

			InputFieldState jumpState = UI.GetInputFieldState(ID_JumpAddrInput);

			// Keyboard page switching (when multi-page)
			if (totalPages > 1)
			{
				if (InputHelper.IsKeyDownThisFrame(KeyCode.PageDown) && currentPage + 1 < totalPages)
				{
					SwitchPage(currentPage + 1, 0);
				}
				else if (InputHelper.IsKeyDownThisFrame(KeyCode.PageUp) && currentPage > 0)
				{
					SwitchPage(currentPage - 1, 0);
				}
			}

			if (jumpState.focused)
			{
				if (KeyboardShortcuts.ConfirmShortcutTriggered)
				{
					JumpToInputAddress(jumpState.text);
				}
			}
			else if (focusedRowIndex >= 0)
			{
				bool changeLine = KeyboardShortcuts.ConfirmShortcutTriggered || InputHelper.IsKeyDownThisFrame(KeyCode.Tab);

				if (changeLine)
				{
					bool goPrevLine = InputHelper.ShiftIsHeld;
					int nextIdx = focusedRowIndex + (goPrevLine ? -1 : 1);

					if (nextIdx >= 0 && nextIdx < pageRowCount)
					{
						CommitFocusedField(focusedRowIndex);
						UI.GetInputFieldState(IDS_inputRow[nextIdx]).SetFocus(true);
						focusedRowIndex = nextIdx;
					}
					else if (nextIdx >= pageRowCount && currentPage + 1 < totalPages)
					{
						SwitchPage(currentPage + 1, 0);
					}
					else if (nextIdx < 0 && currentPage > 0)
					{
						SwitchPage(currentPage - 1, PageSize - 1);
					}
				}
			}

			// ---- Draw side panel ----
			Vector2 sidePanelSize = new(UI.Width * 0.24f, UI.Height * 0.8f);
			Vector2 sidePanelTopLeft = scrollViewBounds.TopRight + Vector2.right * (UI.Width * 0.04f);
			Draw.ID sidePanelID = UI.ReservePanel();

			using (UI.BeginBoundsScope(true))
			{
				const float spacing = 0.75f;
				Vector2 pos = sidePanelTopLeft;

				// Header showing chip name + mode tag
				string chipLabel = ramSubChip != null ? ramSubChip.Description.Name : "RAM";
				string tag = isPersistentRom ? (isReadOnly ? " (VIEW)" : " (ROM)") : " (LIVE)";
				MenuHelper.DrawCentredTextWithBackground(chipLabel + tag, pos, new Vector2(sidePanelSize.x, 2.6f), Anchor.TopLeft, Color.white, ColHelper.MakeCol(0.16f), true);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

				// Display mode selector
				DataDisplayMode modeNew = (DataDisplayMode)UI.WheelSelector(ID_DataDisplayMode, DataDisplayOptions, pos, new Vector2(sidePanelSize.x, DrawSettings.SelectorWheelHeight), MenuHelper.Theme.OptionsWheel, Anchor.TopLeft);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

				// Multi-page navigation + address jump
				bool goPrev = false;
				bool goNext = false;
				bool goJump = false;
				if (totalPages > 1)
				{
					string pageInfo = $"PAGE {currentPage + 1} / {totalPages}";
					MenuHelper.DrawCentredTextWithBackground(pageInfo, pos, new Vector2(sidePanelSize.x, 2.2f), Anchor.TopLeft, ColHelper.MakeCol(0.82f), ColHelper.MakeCol(0.14f), false);
					pos = UI.PrevBounds.BottomLeft + Vector2.down * (spacing * 0.65f);

					int pageBtn = MenuHelper.DrawButtonPair("< PREV", "NEXT >", pos, sidePanelSize.x, false, currentPage > 0, currentPage + 1 < totalPages);
					goPrev = pageBtn == 0;
					goNext = pageBtn == 1;
					pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

					float goBtnW = sidePanelSize.x * 0.28f;
					float gap = 0.5f;
					float inputW = sidePanelSize.x - goBtnW - gap;
					InputFieldTheme jumpTheme = MenuHelper.Theme.ChipNameInputField;
					jumpTheme.fontSize = MenuHelper.Theme.FontSizeRegular;
					string hint = dataDisplayMode == DataDisplayMode.HEX ? "0x0" : "Addr";
					UI.InputField(ID_JumpAddrInput, jumpTheme, pos, new Vector2(inputW, 2.8f), hint, Anchor.TopLeft, 0.7f, addrStringValidator);
					goJump = UI.Button("GO", MenuHelper.Theme.ButtonTheme, pos + Vector2.right * (inputW + gap), new Vector2(goBtnW, 2.8f), true, false, false, Anchor.TopLeft);
					pos = new Vector2(sidePanelTopLeft.x, pos.y - 2.8f - spacing);
				}

				// Active live address readout / jump
				string liveText = liveHighlightAddr >= 0
					? (dataDisplayMode == DataDisplayMode.HEX
						? $"ADDR: 0x{liveHighlightAddr.ToString("X").PadLeft(hexAddrDigits, '0')}"
						: $"ADDR: {liveHighlightAddr}")
					: "ADDR: --";
				bool jumpLive = UI.Button(liveText + (totalPages > 1 ? "  [FIND]" : ""), MenuHelper.Theme.ButtonTheme, pos, new Vector2(sidePanelSize.x, 0), liveHighlightAddr >= 0, false, true, Anchor.TopLeft);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

				// Copy / Paste (page-scoped for >256B chips)
				string copyLabel = totalPages > 1 ? "COPY PAGE" : "COPY ALL";
				string pasteLabel = totalPages > 1 ? "PASTE PAGE" : "PASTE ALL";
				int copyPasteIdx = MenuHelper.DrawButtonPair(copyLabel, pasteLabel, pos, sidePanelSize.x, false, true, !isReadOnly);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

				// File Import / Export (.bin / .hex / .mem / .txt)
				bool openFileIO = UI.Button("IMPORT / EXPORT", MenuHelper.Theme.ButtonTheme, pos, new Vector2(sidePanelSize.x, 0), true, false, true, Anchor.TopLeft);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

				// Live RAM refresh (volatile RAM only)
				bool refresh = false;
				if (!isPersistentRom)
				{
					refresh = UI.Button("REFRESH LIVE", MenuHelper.Theme.ButtonTheme, pos, new Vector2(sidePanelSize.x, 0), true, false, true, Anchor.TopLeft);
					pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;
				}

				// Bulk operations: zero / randomize (staged until CONFIRM)
				int bulkIdx = -1;
				if (isPersistentRom)
				{
					if (UI.Button("CLEAR ALL", MenuHelper.Theme.ButtonTheme, pos, new Vector2(sidePanelSize.x, 0), !isReadOnly, false, true, Anchor.TopLeft)) bulkIdx = 0;
				}
				else
				{
					bulkIdx = MenuHelper.DrawButtonPair("CLEAR ALL", "RANDOMIZE", pos, sidePanelSize.x, false);
				}
				pos = UI.PrevBounds.BottomLeft + Vector2.down * (spacing * 1.3f);

				// Status hint if staged edits exist
				if (pendingBulkOp != PendingBulkOp.None || stagedEdits.Count > 0)
				{
					string pendingMsg = pendingBulkOp == PendingBulkOp.ZeroAll
						? (stagedEdits.Count > 0 ? $"CLEAR + {stagedEdits.Count} EDIT(S)" : "PENDING: CLEAR ALL")
						: pendingBulkOp == PendingBulkOp.RandomizeAll
							? (stagedEdits.Count > 0 ? $"RAND + {stagedEdits.Count} EDIT(S)" : "PENDING: RANDOMIZE")
							: $"EDITED: {stagedEdits.Count} BYTE(S)";
					MenuHelper.DrawCentredTextWithBackground(pendingMsg, pos, new Vector2(sidePanelSize.x, 2.0f), Anchor.TopLeft, new Color(0.85f, 0.95f, 0.72f), ColHelper.MakeCol(0.15f), false);
					pos = UI.PrevBounds.BottomLeft + Vector2.down * (spacing * 0.8f);
				}

				MenuHelper.CancelConfirmResult result = MenuHelper.DrawCancelConfirmButtons(pos, sidePanelSize.x, false, false, true, !isReadOnly);

				MenuHelper.DrawReservedMenuPanel(sidePanelID, UI.GetCurrentBoundsScope());

				// ---- Handle actions ----
				if (goPrev && currentPage > 0) SwitchPage(currentPage - 1, 0);
				else if (goNext && currentPage + 1 < totalPages) SwitchPage(currentPage + 1, 0);
				else if (goJump) JumpToInputAddress(UI.GetInputFieldState(ID_JumpAddrInput).text);
				else if (jumpLive && liveHighlightAddr >= 0) JumpToAddress(liveHighlightAddr);
				else if (copyPasteIdx == 0) CopyPage();
				else if (copyPasteIdx == 1 && !isReadOnly) PastePage();
				else if (openFileIO) OpenFilePopup();
				else if (refresh) RefreshFromLive();
				else if (bulkIdx == 0 && !isReadOnly) StageBulkOp(PendingBulkOp.ZeroAll);
				else if (bulkIdx == 1 && !isReadOnly) StageBulkOp(PendingBulkOp.RandomizeAll);

				if (result == MenuHelper.CancelConfirmResult.Cancel || KeyboardShortcuts.CancelShortcutTriggered)
				{
					stagedEdits.Clear();
					pendingBulkOp = PendingBulkOp.None;
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
				}
				else if (result == MenuHelper.CancelConfirmResult.Confirm)
				{
					CommitCurrentPageEdits();
					ApplyStagedChangesToLiveRAM();
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
				}

				if (dataDisplayMode != modeNew)
				{
					CommitCurrentPageEdits();
					dataDisplayMode = modeNew;
					RebuildRowLabels();
					LoadCurrentPageIntoFields(focusedRowIndex);
				}
			}
		}

		static void SwitchPage(int newPage, int focusRow)
		{
			CommitCurrentPageEdits();
			currentPage = Mathf.Clamp(newPage, 0, totalPages - 1);
			pageRowCount = Mathf.Min(PageSize, totalBytes - currentPage * PageSize);
			RebuildRowLabels();
			int clampedFocus = Mathf.Clamp(focusRow, 0, pageRowCount - 1);
			LoadCurrentPageIntoFields(clampedFocus);
			UI.GetScrollbarState(ID_scrollbar).scrollY = Mathf.Max(0, clampedFocus * rowHeight - scrollViewBounds.Height * 0.4f);
		}

		static void JumpToInputAddress(string text)
		{
			if (string.IsNullOrWhiteSpace(text)) return;
			string trimmed = text.Trim().Replace(" ", string.Empty);
			bool parsed = false;
			int addr = 0;

			try
			{
				if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
				{
					addr = Convert.ToInt32(trimmed.Substring(2), 16);
					parsed = true;
				}
				else if (dataDisplayMode == DataDisplayMode.HEX || ContainsHexLetter(trimmed))
				{
					addr = Convert.ToInt32(trimmed, 16);
					parsed = true;
				}
				else
				{
					addr = int.Parse(trimmed);
					parsed = true;
				}
			}
			catch (Exception)
			{
				parsed = false;
			}

			if (!parsed) return;
			JumpToAddress(Mathf.Clamp(addr, 0, totalBytes - 1));
		}

		static bool ContainsHexLetter(string s)
		{
			for (int i = 0; i < s.Length; i++)
			{
				char c = s[i];
				if ((c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')) return true;
			}
			return false;
		}

		static void JumpToAddress(int addr)
		{
			addr = Mathf.Clamp(addr, 0, totalBytes - 1);
			int targetPage = addr / PageSize;
			int targetRow = addr % PageSize;
			UI.GetInputFieldState(ID_JumpAddrInput).SetFocus(false);
			SwitchPage(targetPage, targetRow);
		}

		static byte GetEffectiveByte(int addr)
		{
			if (stagedEdits.TryGetValue(addr, out byte edited)) return edited;
			if (pendingBulkOp == PendingBulkOp.ZeroAll) return 0;
			if (pendingBulkOp == PendingBulkOp.RandomizeAll) return DeterministicPreviewByte(pendingRandomSeed, addr);
			if (isPersistentRom && ramSubChip != null && ramSubChip.InternalData != null)
			{
				int wIdx = addr >> 2;
				return wIdx < ramSubChip.InternalData.Length ? SimChip.ReadPackedByte(ramSubChip.InternalData, addr) : (byte)0;
			}
			if (ramSimChip == null || ramSimChip.InternalState == null) return 0;
			return SimChip.ReadRamByte(ramSimChip, addr);
		}

		static void OpenFilePopup()
		{
			CommitCurrentPageEdits();
			string title = ramSubChip != null ? ramSubChip.Description.Name : "MEMORY";
			MemoryFilePopup.OpenForBytes(
				title,
				totalBytes,
				!isReadOnly,
				GetEffectiveByte,
				imported =>
				{
					for (int i = 0; i < imported.Count; i++)
					{
						stagedEdits[imported[i].Address] = imported[i].Value;
					}
					LoadCurrentPageIntoFields(focusedRowIndex);
				});
		}

		static byte DeterministicPreviewByte(uint seed, int addr)
		{
			uint x = unchecked(seed ^ ((uint)addr * 0x9E3779B9u));
			x ^= x >> 16;
			x = unchecked(x * 0x85EBCA6Bu);
			x ^= x >> 13;
			x = unchecked(x * 0xC2B2AE35u);
			x ^= x >> 16;
			return (byte)(x & 0xFFu);
		}

		static void CommitFocusedField(int rowIndex)
		{
			if (isReadOnly || rowIndex < 0 || rowIndex >= pageRowCount) return;
			InputFieldState field = UI.GetInputFieldState(IDS_inputRow[rowIndex]);
			uint val = ParseWithFallback(field.text);
			field.SetText(UIntToDisplayString(val, dataDisplayMode), focus: false);
			byte b = (byte)(val & 0xFFu);
			if (b != pageLoadedValues[rowIndex])
			{
				stagedEdits[currentPage * PageSize + rowIndex] = b;
				pageLoadedValues[rowIndex] = b;
			}
		}

		static void CommitCurrentPageEdits()
		{
			if (isReadOnly) return;
			int baseAddr = currentPage * PageSize;
			for (int i = 0; i < pageRowCount; i++)
			{
				InputFieldState field = UI.GetInputFieldState(IDS_inputRow[i]);
				uint val = ParseWithFallback(field.text);
				byte b = (byte)(val & 0xFFu);
				if (b != pageLoadedValues[i])
				{
					stagedEdits[baseAddr + i] = b;
					pageLoadedValues[i] = b;
				}
			}
		}

		static void LoadCurrentPageIntoFields(int focusRow)
		{
			int baseAddr = currentPage * PageSize;
			focusedRowIndex = (focusRow >= 0 && focusRow < pageRowCount) ? focusRow : -1;
			for (int i = 0; i < pageRowCount; i++)
			{
				byte b = GetEffectiveByte(baseAddr + i);
				pageLoadedValues[i] = b;
				InputFieldState state = UI.GetInputFieldState(IDS_inputRow[i]);
				state.SetText(UIntToDisplayString(b, dataDisplayMode), i == focusedRowIndex);
			}
		}

		static void RebuildRowLabels()
		{
			int baseAddr = currentPage * PageSize;
			bool hex = dataDisplayMode == DataDisplayMode.HEX;
			int digits = hex ? hexAddrDigits : decAddrDigits;
			valueTextPad = Mathf.Max(5f, 1.8f + digits * 1.05f);

			for (int i = 0; i < pageRowCount; i++)
			{
				int addr = baseAddr + i;
				rowNumberStrings[i] = hex
					? addr.ToString("X").PadLeft(hexAddrDigits, '0') + ":"
					: addr.ToString().PadLeft(decAddrDigits, '0') + ":";
			}
		}

		static void RefreshFromLive()
		{
			stagedEdits.Clear();
			pendingBulkOp = PendingBulkOp.None;
			LoadCurrentPageIntoFields(focusedRowIndex);
		}

		static void StageBulkOp(PendingBulkOp op)
		{
			stagedEdits.Clear();
			pendingBulkOp = op;
			if (op == PendingBulkOp.RandomizeAll)
			{
				// Not Simulator.NextRandomUInt(): that PCG state belongs to the sim thread (unsynchronized from here)
				lock (Simulator.rng)
				{
					pendingRandomSeed = (uint)Simulator.rng.Next() ^ ((uint)Simulator.rng.Next() << 16);
				}
			}
			LoadCurrentPageIntoFields(focusedRowIndex);
		}

		static void ApplyStagedChangesToLiveRAM()
		{
			if (isPersistentRom)
			{
				if (isReadOnly || ramSubChip == null || ramSubChip.InternalData == null)
				{
					stagedEdits.Clear();
					pendingBulkOp = PendingBulkOp.None;
					return;
				}

				bool romChanged = false;
				if (pendingBulkOp == PendingBulkOp.ZeroAll)
				{
					Array.Clear(ramSubChip.InternalData, 0, ramSubChip.InternalData.Length);
					romChanged = true;
				}

				if (stagedEdits.Count > 0)
				{
					foreach (KeyValuePair<int, byte> kv in stagedEdits)
					{
						if (kv.Key >= 0 && kv.Key < totalBytes)
						{
							SimChip.WritePackedByte(ramSubChip.InternalData, kv.Key, kv.Value);
						}
					}
					romChanged = true;
				}

				stagedEdits.Clear();
				pendingBulkOp = PendingBulkOp.None;

				if (romChanged && Project.ActiveProject != null)
				{
					Project.ActiveProject.NotifyRomContentsEdited(ramSubChip);
				}
				return;
			}

			if (ramSimChip == null || ramSimChip.InternalState == null) return;

			// The sim thread may be writing this RAM right now (packed 4 bytes/word): hold the live-state lock so a
			// read-modify-write here can't undo a circuit write to a neighbouring byte, or vice versa.
			lock (Simulator.LiveStateLock)
			{
				ApplyStagedChangesToLiveRamLocked();
			}
		}

		static void ApplyStagedChangesToLiveRamLocked()
		{
			bool changed = false;
			if (pendingBulkOp == PendingBulkOp.ZeroAll)
			{
				SimChip.ClearPackedRam(ramSimChip.InternalState);
				changed = true;
			}
			else if (pendingBulkOp == PendingBulkOp.RandomizeAll)
			{
				if (ramSimChip.ChipType == ChipType.dev_Ram_8Bit)
				{
					for (int a = 0; a < totalBytes; a++)
					{
						ramSimChip.InternalState[a] = DeterministicPreviewByte(pendingRandomSeed, a);
					}
				}
				else
				{
					uint[] st = ramSimChip.InternalState;
					int wordCount = st.Length - 1;
					uint seed = pendingRandomSeed;
					for (int w = 0; w < wordCount; w++)
					{
						int a0 = w << 2;
						st[w] = (uint)DeterministicPreviewByte(seed, a0)
							| ((uint)DeterministicPreviewByte(seed, a0 + 1) << 8)
							| ((uint)DeterministicPreviewByte(seed, a0 + 2) << 16)
							| ((uint)DeterministicPreviewByte(seed, a0 + 3) << 24);
					}
				}
				changed = true;
			}

			if (stagedEdits.Count > 0)
			{
				foreach (KeyValuePair<int, byte> kv in stagedEdits)
				{
					if (kv.Key >= 0 && kv.Key < totalBytes)
					{
						SimChip.WriteRamByte(ramSimChip, kv.Key, kv.Value);
					}
				}
				changed = true;
			}

			stagedEdits.Clear();
			pendingBulkOp = PendingBulkOp.None;

			if (changed && Project.ActiveProject != null)
			{
				Project.ActiveProject.NotifyRamContentsEdited(ramSimChip);
			}
		}

		static void CopyPage()
		{
			StringBuilder sb = new();
			for (int i = 0; i < pageRowCount; i++)
			{
				sb.AppendLine(UI.GetInputFieldState(IDS_inputRow[i]).text);
			}
			InputHelper.CopyToClipboard(sb.ToString());
		}

		static void PastePage()
		{
			string[] pasteStrings = StringHelper.SplitByLine(InputHelper.GetClipboardContents());
			int count = Mathf.Min(pageRowCount, pasteStrings.Length);
			int baseAddr = currentPage * PageSize;
			for (int i = 0; i < count; i++)
			{
				uint val = ParseWithFallback(pasteStrings[i]);
				byte b = (byte)(val & 0xFFu);
				InputFieldState state = UI.GetInputFieldState(IDS_inputRow[i]);
				state.SetText(UIntToDisplayString(b, dataDisplayMode), state.focused);
				if (b != pageLoadedValues[i])
				{
					stagedEdits[baseAddr + i] = b;
					pageLoadedValues[i] = b;
				}
			}
		}

		static uint ParseWithFallback(string input)
		{
			if (!TryParseDisplayStringToUInt(input, dataDisplayMode, out uint uintValue))
			{
				foreach (DataDisplayMode fallbackMode in allDisplayModes)
				{
					if (TryParseDisplayStringToUInt(input, fallbackMode, out uint fallbackVal))
					{
						return fallbackVal;
					}
				}
			}
			return uintValue;
		}

		static bool ValidateInputString(string text)
		{
			if (string.IsNullOrEmpty(text)) return true;
			if (text.Length > 16) return false;

			foreach (char c in text)
			{
				if (c == ' ') continue;
				if (dataDisplayMode == DataDisplayMode.Binary && c is not ('0' or '1')) return false;
				if (c == '-') continue;
				if (dataDisplayMode == DataDisplayMode.HEX && Uri.IsHexDigit(c)) continue;
				if (!char.IsDigit(c)) return false;
			}
			return true;
		}

		static bool ValidateAddressString(string text)
		{
			if (string.IsNullOrEmpty(text)) return true;
			if (text.Length > 12) return false;
			for (int i = 0; i < text.Length; i++)
			{
				char c = text[i];
				if (c == ' ') continue;
				if ((c == 'x' || c == 'X') && i == 1 && text[0] == '0') continue;
				if (Uri.IsHexDigit(c)) continue;
				return false;
			}
			return true;
		}

		static string UIntToDisplayString(uint raw, DataDisplayMode displayFormat)
		{
			raw &= 0xFFu;
			return displayFormat switch
			{
				DataDisplayMode.Binary => Convert.ToString(raw, 2).PadLeft(DataBitCount, '0'),
				DataDisplayMode.DecimalSigned => Maths.TwosComplement(raw, DataBitCount) + "",
				DataDisplayMode.DecimalUnsigned => raw + "",
				DataDisplayMode.HEX => raw.ToString("X").PadLeft(DataBitCount / 4, '0'),
				_ => raw + ""
			};
		}

		static bool TryParseDisplayStringToUInt(string displayString, DataDisplayMode stringFormat, out uint raw)
		{
			try
			{
				displayString = displayString.Replace(" ", string.Empty);
				switch (stringFormat)
				{
					case DataDisplayMode.Binary:
						raw = Convert.ToUInt32(displayString, 2);
						break;
					case DataDisplayMode.DecimalSigned:
					{
						int signedValue = int.Parse(displayString);
						raw = signedValue < 0 ? (uint)(signedValue + 256) : (uint)signedValue;
						break;
					}
					case DataDisplayMode.DecimalUnsigned:
						raw = uint.Parse(displayString);
						break;
					case DataDisplayMode.HEX:
						raw = (uint)Convert.ToInt32(displayString, 16);
						break;
					default:
						raw = 0;
						return false;
				}

				if (raw > 255u)
				{
					raw = 255u;
					return false;
				}
				return true;
			}
			catch (Exception)
			{
				raw = 0;
				return false;
			}
		}

		static void DrawScrollEntry(Vector2 topLeft, float width, int index, bool isLayoutPass)
		{
			Vector2 panelSize = new(width, rowHeight);
			Bounds2D entryBounds = Bounds2D.CreateFromTopLeftAndSize(topLeft, panelSize);

			if (entryBounds.Overlaps(scrollViewBounds) && !isLayoutPass)
			{
				UIHandle inputFieldID = IDS_inputRow[index];
				InputFieldState inputFieldState = UI.GetInputFieldState(inputFieldID);

				int absAddr = currentPage * PageSize + index;
				bool isLive = absAddr == liveHighlightAddr;
				bool isEdited = stagedEdits.ContainsKey(absAddr);

				Color col = index % 2 == 0 ? ColHelper.MakeCol(0.17f) : ColHelper.MakeCol(0.13f);
				if (isLive) col = new Color(0.18f, 0.34f, 0.42f);
				else if (isEdited) col = new Color(0.28f, 0.27f, 0.16f);

				if (inputFieldState.focused)
				{
					if (focusedRowIndex != index)
					{
						CommitFocusedField(focusedRowIndex);
						focusedRowIndex = index;
					}
					col = new Color(0.33f, 0.55f, 0.34f);
				}

				InputFieldTheme inputTheme = MenuHelper.Theme.ChipNameInputField;
				inputTheme.fontSize = MenuHelper.Theme.FontSizeRegular;
				inputTheme.bgCol = col;
				inputTheme.focusBorderCol = Color.clear;

				UI.InputField(inputFieldID, inputTheme, topLeft, panelSize, "0", Anchor.TopLeft, valueTextPad, inputStringValidator);

				Color lineNumCol = inputFieldState.focused
					? new Color(0.58f, 0.86f, 0.62f)
					: isLive
						? new Color(0.52f, 0.84f, 0.96f)
						: ColHelper.MakeCol(0.36f);
				UI.DrawText(rowNumberStrings[index], MenuHelper.Theme.FontBold, MenuHelper.Theme.FontSizeRegular, entryBounds.CentreLeft + Vector2.right * textPad, Anchor.TextCentreLeft, lineNumCol);
			}

			UI.OverridePreviousBounds(entryBounds);
		}

		public static void OnMenuOpened()
		{
			MemoryFilePopup.Close();
			ramSubChip = (SubChipInstance)ContextMenu.interactionContext;
			ramSimChip = null;
			isPersistentRom = ramSubChip != null && ChipTypeHelper.IsByteRomType(ramSubChip.ChipType);
			isReadOnly = isPersistentRom && Project.ActiveProject != null && !Project.ActiveProject.CanEditViewedChip;

			if (ramSubChip != null && Project.ActiveProject != null)
			{
				Project.ActiveProject.TryGetViewedSubSimChip(ramSubChip.ID, out ramSimChip);
			}

			totalBytes = ramSubChip != null ? ChipTypeHelper.GetByteMemorySize(ramSubChip.ChipType) : 256;
			if (totalBytes <= 0) totalBytes = 256;

			totalPages = (totalBytes + PageSize - 1) / PageSize;
			currentPage = 0;
			pageRowCount = Mathf.Min(PageSize, totalBytes);
			decAddrDigits = (totalBytes - 1).ToString().Length;
			hexAddrDigits = (totalBytes - 1).ToString("X").Length;

			stagedEdits.Clear();
			pendingBulkOp = PendingBulkOp.None;

			int chipId = ramSubChip != null ? ramSubChip.ID : 0;
			ID_DataDisplayMode = new UIHandle("RAM_DataDisplayMode", chipId);
			ID_scrollbar = new UIHandle("RAM_EditScrollbar", chipId);
			ID_JumpAddrInput = new UIHandle("RAM_JumpAddrInput", chipId);

			allDisplayModes = (DataDisplayMode[])Enum.GetValues(typeof(DataDisplayMode));
			dataDisplayMode = (DataDisplayMode)UI.GetWheelSelectorState(ID_DataDisplayMode).index;

			IDS_inputRow = new UIHandle[PageSize];
			rowNumberStrings = new string[PageSize];
			pageLoadedValues = new byte[PageSize];
			for (int i = 0; i < PageSize; i++)
			{
				IDS_inputRow[i] = new UIHandle("RAM_rowInputField", i);
			}

			UI.GetInputFieldState(ID_JumpAddrInput).SetText(string.Empty, focus: false);
			UI.GetScrollbarState(ID_scrollbar).scrollY = 0;

			RebuildRowLabels();
			LoadCurrentPageIntoFields(0);
		}

		public static void Reset()
		{
			MemoryFilePopup.Close();
			ramSubChip = null;
			ramSimChip = null;
			isPersistentRom = false;
			isReadOnly = false;
			stagedEdits.Clear();
			pendingBulkOp = PendingBulkOp.None;
		}

		enum DataDisplayMode
		{
			DecimalUnsigned,
			DecimalSigned,
			Binary,
			HEX
		}

		enum PendingBulkOp
		{
			None,
			ZeroAll,
			RandomizeAll
		}
	}
}
