using Seb.Vis.UI;
using Seb.Vis;
using UnityEngine;
using static DLS.Graphics.DrawSettings;
using System;
using System.Collections.Generic;
using DLS.Description;
using DLS.Game;
using System.Linq;

namespace DLS.Graphics
{
	// Community-Edit port: menu for creating custom pin widths (var-width IN/OUT/BUS builtins)
	// and merge/split pairs at runtime. Edits Project.CustomPinBitCounts / Project.SplitMergePairs.
	// Note: our engine caps var-width pins at 32 bits (CE allows more), so validation clamps to 32.
	public static class SpecialChipMakerMenu
	{
		public static List<int> PinBitCountsMade = new();
		public static List<KeyValuePair<int, int>> MergeSplitsMade = new();

		public static List<int> PinBitCountsAwaitingSave = new();
		public static List<KeyValuePair<int, int>> MergeSplitsAwaitingSave = new();

		public static bool saved;

		const float textSpacing = 0.25f;
		const float entrySpacing = 0.5f;
		const float menuWidth = 55;
		const float verticalOffset = 22;

		static readonly Vector2 entrySize = new(menuWidth, DrawSettings.SelectorWheelHeight);
		public static readonly Vector2 settingFieldSize = new(entrySize.x / 3, entrySize.y);

		static int previousValue;
		public static bool changeToBeAdded;
		public static bool displayDone;

		static readonly string[] SpecialChipTypes =
		{
			"Pins",
			"Merge/Split"
		};
		const int OPTION_PIN = 0;
		const int OPTION_MERGE_SPLIT = 1;

		static readonly UIHandle ID_SpecialChipTypes = new("SPEC_SpecialChipTypes");
		static readonly UIHandle ID_PinSize = new("SPEC_PinSize");

		static readonly UIHandle ID_FirstMergeSplit = new("SPEC_MergeSplitA");
		static readonly UIHandle ID_SecondMergeSplit = new("SPEC_MergeSplitB");

		static readonly Func<string, bool> pinSizeInputValidator = ValidatePinSizeInput;

		static bool canAddChip;
		static int currentlyAddingPinBitOfSize;

		static KeyValuePair<int, int> currentlyAddingMergeSplit;

		public static void DrawMenu()
		{
			UI.DrawFullscreenPanel(ActiveUITheme.MenuBackgroundOverlayCol);

			UIThemeDLS theme = ActiveUITheme;
			InputFieldTheme inputTheme = ActiveUITheme.ChipNameInputField;
			Draw.ID panelID = UI.ReservePanel();

			const float headerSpacing = 1.5f;
			Vector2 topLeft = UI.Centre + new Vector2(-menuWidth / 2, verticalOffset);
			Vector2 labelPosCurr = topLeft;
			Color labelCol = Color.white;
			Color headerCol = new(0.46f, 1, 0.54f);
			Color errorCol = new(1, 0.4f, 0.45f);
			Color doneCol = new(128, 128, 0);


			using (UI.BeginBoundsScope(true))
			{
				DrawHeader("SPECIAL CHIPS:");
				int mainPinNamesMode = DrawNextWheel("Special chip type:", SpecialChipTypes, ID_SpecialChipTypes);

				if (mainPinNamesMode == OPTION_PIN)
				{
					DrawSpecialPinMenu();
				}
				else if (mainPinNamesMode == OPTION_MERGE_SPLIT)
				{
					DrawSpecialMergeSplitMenu();
				}

				AddSpacing();
				DrawDoneSection(displayDone);

				Vector2 buttonTopLeft = new(labelPosCurr.x, UI.PrevBounds.Bottom - 2f);
				int addOrClose = UI.VerticalButtonGroup(new[] { "Add special chip", "Save", "Close" }, new[] { canAddChip && !displayDone, !saved, true },
				ActiveUITheme.ButtonTheme, buttonTopLeft + (menuWidth / 2) * Vector2.right, entrySize, false, false, entrySpacing);

				if (mainPinNamesMode == OPTION_PIN && canAddChip && addOrClose == 0)
				{
					AddNewBitSize(currentlyAddingPinBitOfSize);
					changeToBeAdded = false;
				}
				if (mainPinNamesMode == OPTION_MERGE_SPLIT && canAddChip && addOrClose == 0)
				{
					AddNewMergeSplit(currentlyAddingMergeSplit.Key, currentlyAddingMergeSplit.Value);
					changeToBeAdded = false;
				}

				if (addOrClose == 1)
				{
					SaveChanges();
					Project.ActiveProject.SaveCurrentProjectDescription();
					saved = true;
				}

				if (addOrClose == 2)
				{
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
				}

				MenuHelper.DrawReservedMenuPanel(panelID, UI.GetCurrentBoundsScope());
			}

			if (KeyboardShortcuts.CancelShortcutTriggered)
			{
				UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
			}

			void DrawSpecialMergeSplitMenu()
			{
				DrawHeader("NEW MERGE/SPLIT CHIP:");
				InputFieldState firstPinSize = MenuHelper.LabeledInputField("First pin size:", labelCol, labelPosCurr, entrySize, ID_FirstMergeSplit, pinSizeInputValidator, settingFieldSize.x);
				AddSpacing();
				InputFieldState secondPinSize = MenuHelper.LabeledInputField("Second pin size:", labelCol, labelPosCurr, entrySize, ID_SecondMergeSplit, pinSizeInputValidator, settingFieldSize.x);
				int firstPinSizeAttempt = int.TryParse(firstPinSize.text, out int a) ? a : -1;
				int secondPinSizeAttempt = int.TryParse(secondPinSize.text, out int b) ? b : -1;
				(bool valid, string reason) confirmation = RealMergeSplitConfirmation(firstPinSizeAttempt, secondPinSizeAttempt);


				if (firstPinSizeAttempt != -1 && secondPinSizeAttempt != -1 && !confirmation.valid && !displayDone)
				{
					AddSpacing();
					DrawErrorSection(confirmation.reason);
					canAddChip = false;
				}

				else if (firstPinSizeAttempt != -1 && secondPinSizeAttempt != -1 && confirmation.valid)
				{
					canAddChip = true;
					currentlyAddingMergeSplit = new(Math.Max(firstPinSizeAttempt, secondPinSizeAttempt), Math.Min(firstPinSizeAttempt, secondPinSizeAttempt));
					displayDone = DisplayDone(false);
					return;
				}
				displayDone = DisplayDone(firstPinSizeAttempt == -1 && secondPinSizeAttempt == -1);
				canAddChip = false;
			}

			void DrawSpecialPinMenu()
			{
				DrawHeader("NEW PIN:");
				InputFieldState pinSizeInput = MenuHelper.LabeledInputField("Size of new pin:", labelCol, labelPosCurr, entrySize, ID_PinSize, pinSizeInputValidator, settingFieldSize.x);
				int pinSizeAttempt = int.TryParse(pinSizeInput.text, out int a) ? a : -1;
				(bool valid, string reason) confirmation = RealSizeConfirmation(pinSizeAttempt);
				if (!confirmation.valid && pinSizeAttempt != -1 && !displayDone)
				{
					AddSpacing();
					DrawErrorSection(confirmation.reason);
					canAddChip = false;
				}
				else if (confirmation.valid && pinSizeAttempt != -1)
				{
					canAddChip = true;
					currentlyAddingPinBitOfSize = pinSizeAttempt;
					displayDone = DisplayDone(false);
					return;
				}
				displayDone = DisplayDone(pinSizeAttempt == -1);
				canAddChip = false;
			}

			void DrawDoneSection(bool done)
			{
				if (!done) { return; }
				AddHeaderSpacing();
				UI.DrawText("DONE !", theme.FontBold, theme.FontSizeRegular, labelPosCurr, Anchor.TextCentreLeft, doneCol);
				AddHeaderSpacing();

			}

			void DrawErrorSection(string reason)
			{
				AddHeaderSpacing();
				UI.DrawText("ERROR", theme.FontBold, theme.FontSizeRegular, labelPosCurr, Anchor.TextCentreLeft, errorCol);
				AddHeaderSpacing();

				AddTextSpacing();
				UI.DrawText("   " + reason, theme.FontRegular, theme.FontSizeRegular, labelPosCurr, Anchor.TextCentreLeft, errorCol);
				AddTextSpacing();
			}

			int DrawNextWheel(string label, string[] options, UIHandle id)
			{
				int index = MenuHelper.LabeledOptionsWheel(label, labelCol, labelPosCurr, entrySize, id, options, settingFieldSize.x, true);
				AddSpacing();
				return index;
			}

			void DrawHeader(string text)
			{
				AddHeaderSpacing();
				UI.DrawText(text, theme.FontBold, theme.FontSizeRegular, labelPosCurr, Anchor.TextCentreLeft, headerCol);
				AddHeaderSpacing();
			}

			void AddSpacing()
			{
				labelPosCurr.y -= entrySize.y + entrySpacing;
			}

			void AddHeaderSpacing()
			{
				labelPosCurr.y -= headerSpacing;
			}

			void AddTextSpacing()
			{
				labelPosCurr.y -= textSpacing;
			}

		}

		public static void OnMenuOpened()
		{
			PinBitCountsAwaitingSave = new();
			MergeSplitsAwaitingSave = new();

			RefreshPinBitCounts();
			RefreshMergeSplits();
			saved = true;
			changeToBeAdded = true;
			displayDone = false;
			previousValue = -1;
		}

		public static void RefreshPinBitCounts()
		{
			PinBitCountsMade = new();
			// Base fixed widths + default var widths, then player-created custom widths
			PinBitCountsMade.Add(1);
			PinBitCountsMade.Add(4);
			PinBitCountsMade.Add(8);
			PinBitCountsMade.Add(16);
			PinBitCountsMade.Add(32);
			List<int> custom = Project.ActiveProject.description.CustomPinBitCounts;
			if (custom != null)
			{
				foreach (int pinBit in custom)
				{
					// Widths the loader drops (saved by older builds) don't exist in the library: don't offer them
					if (BuiltinChipCreator.IsValidVarBitWidth(pinBit)) PinBitCountsMade.Add(pinBit);
				}
			}
			foreach (int pinBit in PinBitCountsAwaitingSave)
			{
				PinBitCountsMade.Add(pinBit);
			}
		}

		public static void RefreshMergeSplits()
		{
			MergeSplitsMade = new();
			List<SplitMergePair> pairs = Project.ActiveProject.description.SplitMergePairs;
			if (pairs != null)
			{
				foreach (SplitMergePair pinBitPair in pairs)
				{
					MergeSplitsMade.Add(new KeyValuePair<int, int>(pinBitPair.Big, pinBitPair.Small));
				}
			}

			foreach (KeyValuePair<int, int> pair in MergeSplitsAwaitingSave)
			{
				MergeSplitsMade.Add(pair);
			}
		}

		public static bool ValidatePinSizeInput(string s)
		{
			if (string.IsNullOrEmpty(s)) { changeToBeAdded = false; return true; }
			if (s.Contains(" ")) return false;
			if (int.TryParse(s, out int a))
			{
				if (a < 0) return false;
				if (a > 65536) return false;
				changeToBeAdded = previousValue != a;
				previousValue = a;
				return true;
			}
			return false;
		}

		public static (bool valid, string reason) RealSizeConfirmation(int a)
		{
			// Custom widths must match what the loader rebuilds (BuiltinChipCreator.CreateVarBuiltins keeps 9-32 only):
			// accepting e.g. 5 used to create chips that silently vanished -- with their placed instances -- on reload.
			if (a < BuiltinChipCreator.MinVarBitWidth) { return (false, $"Custom pin size must be at least {BuiltinChipCreator.MinVarBitWidth} bits (1, 4 and 8 are built in)."); }
			if (a > BuiltinChipCreator.MaxVarBitWidth) { return (false, $"Pin size is limited to {BuiltinChipCreator.MaxVarBitWidth} bits."); }
			if (PinBitCountsMade.Contains(a)) { return (false, "Pins with this count already exist."); }

			return (true, "");
		}

		public static (bool valid, string reason) RealMergeSplitConfirmation(int a, int b)
		{
			if (MergeSplitsMade.Any(k => (k.Key == a && k.Value == b) || (k.Value == a && k.Key == b))) { return (false, "These Merge/Split chips already exist."); }
			if (a > 32 || b > 32) { return (false, "Pin size is limited to 32 bits."); }
			if (!PinBitCountsMade.Contains(a) && !PinBitCountsMade.Contains(b)) { return (false, $"No pins with pinsize {a} and {b} exist. Create them first."); }
			if (!PinBitCountsMade.Contains(a)) { return (false, $"No pin with pinsize {a} exist. Create it first, if valid."); }
			if (!PinBitCountsMade.Contains(b)) { return (false, $"No pin with pinsize {b} exist. Create it first, if valid."); }
			if (a == b) { return (false, "This seems useless..."); }
			int bigger = Math.Max(a, b);
			int smaller = Math.Min(a, b);
			if (bigger % smaller != 0) { return (false, $"{bigger} / {smaller} isn't an integer."); }
			if (bigger < BuiltinChipCreator.MinVarBitWidth) { return (false, $"The larger side must be at least {BuiltinChipCreator.MinVarBitWidth} bits (smaller splits/merges are built in)."); }

			return (true, "");
		}

		public static void AddNewBitSize(int a)
		{
			PinBitCountsAwaitingSave.Add(a);
			RefreshPinBitCounts();
			saved = false;
		}

		public static void AddNewMergeSplit(int a, int b)
		{
			MergeSplitsAwaitingSave.Add(new(a, b));
			RefreshMergeSplits();
			saved = false;
		}

		public static bool DisplayDone(bool empty)
		{
			return !changeToBeAdded && !empty;
		}

		public static void SaveChanges()
		{
			if (!saved)
			{
				foreach (int a in PinBitCountsAwaitingSave)
				{
					Project.ActiveProject.AddNewPinSize(a);
				}
				foreach (KeyValuePair<int, int> pair in MergeSplitsAwaitingSave)
				{
					Project.ActiveProject.AddNewMergeSplit(pair.Key, pair.Value);
				}
				saved = true;
				PinBitCountsAwaitingSave = new();
				MergeSplitsAwaitingSave = new();
			}
		}
	}
}
