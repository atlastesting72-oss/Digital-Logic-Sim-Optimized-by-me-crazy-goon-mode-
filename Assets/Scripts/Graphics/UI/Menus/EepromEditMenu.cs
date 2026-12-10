using System;
using System.Collections.Generic;
using DLS.Game;
using DLS.Simulation;
using Seb.Helpers;
using Seb.Types;
using Seb.Vis;
using Seb.Vis.UI;
using UnityEngine;

namespace DLS.Graphics
{
	// Community-Edit polish: contents editor for the EEPROM 256x16 chip (256 x 16-bit words).
	// Follows the RAM/ROM edit menu pattern: staged edits applied on CONFIRM (CANCEL leaves contents
	// untouched), four display modes, CLEAR ALL bulk op, per-row focus navigation.
	// EEPROM contents are persistent: one 16-bit word per InternalData address, with the clock-edge
	// flag living at InternalData[256] and owned by the simulation (never edited here).
	public static class EepromEditMenu
	{
		const int WordCount = 256;
		const int DataBitCount = 16;

		static readonly string[] DataDisplayOptions =
		{
			"Unsigned Decimal",
			"Signed Decimal",
			"Binary",
			"HEX"
		};

		static DataDisplayMode[] allDisplayModes;
		static DataDisplayMode dataDisplayMode;

		static SubChipInstance eepromSubChip;
		static bool isReadOnly;
		static int focusedRowIndex;
		static float valueTextPad;

		static UIHandle ID_DataDisplayMode;
		static UIHandle ID_scrollbar;
		static UIHandle[] IDS_inputRow;
		static string[] rowNumberStrings;
		static uint[] loadedValues; // snapshot loaded into IDS_inputRow so edits are detected cleanly

		// Staged edits applied to the persistent InternalData on CONFIRM
		static readonly Dictionary<int, uint> stagedEdits = new();
		static bool pendingClearAll;

		static readonly UI.ScrollViewDrawElementFunc scrollViewDrawElementFunc = DrawScrollEntry;
		static readonly Func<string, bool> inputStringValidator = ValidateInputString;

		static Bounds2D scrollViewBounds;

		static float textPad => 0.52f;
		static float rowHeight => 2.5f;

		public static void DrawMenu()
		{
			MenuHelper.DrawBackgroundOverlay();

			// ---- Draw EEPROM contents (single page of 256 words) ----
			scrollViewBounds = Bounds2D.CreateFromCentreAndSize(UI.Centre + Vector2.left * (UI.Width * 0.04f), new Vector2(UI.Width * 0.42f, UI.Height * 0.8f));

			ScrollViewTheme scrollTheme = DrawSettings.ActiveUITheme.ScrollTheme;
			UI.DrawScrollView(ID_scrollbar, scrollViewBounds.TopLeft, scrollViewBounds.Size, 0, Anchor.TopLeft, scrollTheme, scrollViewDrawElementFunc, WordCount);

			// Focus navigation: confirm/enter or tab moves to the next row (shift + tab to previous)
			if (focusedRowIndex >= 0)
			{
				bool changeLine = KeyboardShortcuts.ConfirmShortcutTriggered || InputHelper.IsKeyDownThisFrame(KeyCode.Tab);
				if (changeLine)
				{
					bool goPrevLine = InputHelper.ShiftIsHeld;
					int nextIdx = Mathf.Clamp(focusedRowIndex + (goPrevLine ? -1 : 1), 0, WordCount - 1);
					if (nextIdx != focusedRowIndex)
					{
						CommitFocusedField(focusedRowIndex);
						UI.GetInputFieldState(IDS_inputRow[nextIdx]).SetFocus(true);
						focusedRowIndex = nextIdx;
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
				string chipLabel = eepromSubChip != null ? eepromSubChip.Description.Name : "EEPROM";
				string tag = isReadOnly ? " (VIEW)" : " (EEPROM)";
				MenuHelper.DrawCentredTextWithBackground(chipLabel + tag, pos, new Vector2(sidePanelSize.x, 2.6f), Anchor.TopLeft, Color.white, ColHelper.MakeCol(0.16f), true);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

				// Display mode selector
				DataDisplayMode modeNew = (DataDisplayMode)UI.WheelSelector(ID_DataDisplayMode, DataDisplayOptions, pos, new Vector2(sidePanelSize.x, DrawSettings.SelectorWheelHeight), MenuHelper.Theme.OptionsWheel, Anchor.TopLeft);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * spacing;

				// Bulk operation: clear all (staged until CONFIRM)
				bool clearAll = UI.Button("CLEAR ALL", MenuHelper.Theme.ButtonTheme, pos, new Vector2(sidePanelSize.x, 0), !isReadOnly, false, true, Anchor.TopLeft);
				pos = UI.PrevBounds.BottomLeft + Vector2.down * (spacing * 1.3f);

				// Status hint if staged edits exist
				if (pendingClearAll || stagedEdits.Count > 0)
				{
					string pendingMsg = pendingClearAll
						? (stagedEdits.Count > 0 ? $"CLEAR + {stagedEdits.Count} EDIT(S)" : "PENDING: CLEAR ALL")
						: $"EDITED: {stagedEdits.Count} WORD(S)";
					MenuHelper.DrawCentredTextWithBackground(pendingMsg, pos, new Vector2(sidePanelSize.x, 2.0f), Anchor.TopLeft, new Color(0.85f, 0.95f, 0.72f), ColHelper.MakeCol(0.15f), false);
					pos = UI.PrevBounds.BottomLeft + Vector2.down * (spacing * 0.8f);
				}

				MenuHelper.CancelConfirmResult result = MenuHelper.DrawCancelConfirmButtons(pos, sidePanelSize.x, false, false, true, !isReadOnly);

				MenuHelper.DrawReservedMenuPanel(sidePanelID, UI.GetCurrentBoundsScope());

				// ---- Handle actions ----
				if (clearAll && !isReadOnly) StageClearAll();

				if (result == MenuHelper.CancelConfirmResult.Cancel || KeyboardShortcuts.CancelShortcutTriggered)
				{
					stagedEdits.Clear();
					pendingClearAll = false;
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
				}
				else if (result == MenuHelper.CancelConfirmResult.Confirm)
				{
					CommitAllFields();
					ApplyStagedChangesToEeprom();
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
				}

				if (dataDisplayMode != modeNew)
				{
					CommitAllFields();
					dataDisplayMode = modeNew;
					RebuildRowLabels();
					LoadAllIntoFields(focusedRowIndex);
				}
			}
		}

		static void CommitFocusedField(int rowIndex)
		{
			if (isReadOnly || rowIndex < 0 || rowIndex >= WordCount) return;
			InputFieldState field = UI.GetInputFieldState(IDS_inputRow[rowIndex]);
			uint val = ParseWithFallback(field.text) & 0xFFFFu;
			field.SetText(WordToDisplayString(val, dataDisplayMode), focus: false);
			if (val != loadedValues[rowIndex])
			{
				stagedEdits[rowIndex] = val;
				loadedValues[rowIndex] = val;
			}
		}

		static void CommitAllFields()
		{
			if (isReadOnly) return;
			for (int i = 0; i < WordCount; i++)
			{
				CommitFocusedField(i);
			}
		}

		static void LoadAllIntoFields(int focusRow)
		{
			focusedRowIndex = (focusRow >= 0 && focusRow < WordCount) ? focusRow : -1;
			for (int i = 0; i < WordCount; i++)
			{
				uint word = GetEffectiveWord(i);
				loadedValues[i] = word;
				InputFieldState state = UI.GetInputFieldState(IDS_inputRow[i]);
				state.SetText(WordToDisplayString(word, dataDisplayMode), i == focusedRowIndex);
			}
		}

		static void RebuildRowLabels()
		{
			bool hex = dataDisplayMode == DataDisplayMode.HEX;
			int digits = hex ? 2 : 3;
			valueTextPad = Mathf.Max(5f, 1.8f + digits * 1.05f);

			for (int i = 0; i < WordCount; i++)
			{
				rowNumberStrings[i] = hex
					? i.ToString("X").PadLeft(digits, '0') + ":"
					: i.ToString().PadLeft(digits, '0') + ":";
			}
		}

		static void StageClearAll()
		{
			stagedEdits.Clear();
			pendingClearAll = true;
			LoadAllIntoFields(focusedRowIndex);
		}

		static uint GetEffectiveWord(int addr)
		{
			if (stagedEdits.TryGetValue(addr, out uint edited)) return edited;
			if (pendingClearAll) return 0;
			if (eepromSubChip != null && eepromSubChip.InternalData != null && addr < eepromSubChip.InternalData.Length)
			{
				return eepromSubChip.InternalData[addr] & 0xFFFFu;
			}
			return 0;
		}

		static void ApplyStagedChangesToEeprom()
		{
			if (isReadOnly || eepromSubChip == null || eepromSubChip.InternalData == null)
			{
				stagedEdits.Clear();
				pendingClearAll = false;
				return;
			}

			if (pendingClearAll)
			{
				// Clear data words only; the clock-edge flag at [256] belongs to the simulation
				for (int a = 0; a < WordCount && a < eepromSubChip.InternalData.Length; a++)
				{
					eepromSubChip.InternalData[a] = 0;
				}
			}

			foreach (KeyValuePair<int, uint> kv in stagedEdits)
			{
				if (kv.Key >= 0 && kv.Key < WordCount && kv.Key < eepromSubChip.InternalData.Length) // truncated/hand-edited saves
				{
					eepromSubChip.InternalData[kv.Key] = kv.Value & 0xFFFFu;
				}
			}

			stagedEdits.Clear();
			pendingClearAll = false;

			// Push the persistent contents into the live simulation (same path as ROM edits)
			if (Project.ActiveProject != null)
			{
				Project.ActiveProject.NotifyRomContentsEdited(eepromSubChip);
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
			if (text.Length > 18) return false;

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

		static string WordToDisplayString(uint raw, DataDisplayMode displayFormat)
		{
			raw &= 0xFFFFu;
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
						raw = signedValue < 0 ? (uint)(signedValue + 65536) : (uint)signedValue;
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

				if (raw > 65535u)
				{
					raw = 65535u;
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

				bool isEdited = stagedEdits.ContainsKey(index);

				Color col = index % 2 == 0 ? ColHelper.MakeCol(0.17f) : ColHelper.MakeCol(0.13f);
				if (isEdited) col = new Color(0.28f, 0.27f, 0.16f);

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
					: ColHelper.MakeCol(0.36f);
				UI.DrawText(rowNumberStrings[index], MenuHelper.Theme.FontBold, MenuHelper.Theme.FontSizeRegular, entryBounds.CentreLeft + Vector2.right * textPad, Anchor.TextCentreLeft, lineNumCol);
			}

			UI.OverridePreviousBounds(entryBounds);
		}

		public static void OnMenuOpened()
		{
			eepromSubChip = ContextMenu.interactionContext as SubChipInstance;
			isReadOnly = eepromSubChip == null || Project.ActiveProject == null || !Project.ActiveProject.CanEditViewedChip;
			// Show what the circuit has actually written (live sim state), not the contents from the last load
			Project.ActiveProject?.SyncEepromFromSim(eepromSubChip);

			stagedEdits.Clear();
			pendingClearAll = false;

			int chipId = eepromSubChip != null ? eepromSubChip.ID : 0;
			ID_DataDisplayMode = new UIHandle("EEPROM_DataDisplayMode", chipId);
			ID_scrollbar = new UIHandle("EEPROM_EditScrollbar", chipId);

			allDisplayModes = (DataDisplayMode[])Enum.GetValues(typeof(DataDisplayMode));
			dataDisplayMode = (DataDisplayMode)UI.GetWheelSelectorState(ID_DataDisplayMode).index;

			IDS_inputRow = new UIHandle[WordCount];
			rowNumberStrings = new string[WordCount];
			loadedValues = new uint[WordCount];
			for (int i = 0; i < WordCount; i++)
			{
				IDS_inputRow[i] = new UIHandle("EEPROM_rowInputField", i);
			}

			UI.GetScrollbarState(ID_scrollbar).scrollY = 0;

			RebuildRowLabels();
			LoadAllIntoFields(0);
		}

		public static void Reset()
		{
			eepromSubChip = null;
			isReadOnly = false;
			stagedEdits.Clear();
			pendingClearAll = false;
		}

		enum DataDisplayMode
		{
			DecimalUnsigned,
			DecimalSigned,
			Binary,
			HEX
		}
	}
}
