using System;
using DLS.Description;
using Seb.Helpers;
using UnityEngine;

namespace DLS.Game
{
	public static class KeyboardShortcuts
	{
		// Community-Edit port: all shortcuts are evaluated from Main.ActiveShortcutSettings and can be
		// rebound in the controls screen (ControlsScreen). The property API is kept so call sites are unchanged.

		// ---- Main Menu shortcuts
		public static bool MainMenu_NewProjectShortcutTriggered => Triggered(Main.ActiveShortcutSettings.MainMenu_NewProjectShortcutTriggered);
		public static bool MainMenu_OpenProjectShortcutTriggered => Triggered(Main.ActiveShortcutSettings.MainMenu_OpenProjectShortcutTriggered);
		public static bool MainMenu_SettingsShortcutTriggered => Triggered(Main.ActiveShortcutSettings.MainMenu_SettingsShortcutTriggered);
		public static bool MainMenu_QuitShortcutTriggered => Triggered(Main.ActiveShortcutSettings.MainMenu_QuitShortcutTriggered);

		// ---- Bottom Bar Menu shortcuts ----
		public static bool SaveShortcutTriggered => Triggered(Main.ActiveShortcutSettings.SaveShortcutTriggered);
		public static bool LibraryShortcutTriggered => Triggered(Main.ActiveShortcutSettings.LibraryShortcutTriggered);
		public static bool PreferencesShortcutTriggered => Triggered(Main.ActiveShortcutSettings.PreferencesShortcutTriggered);
		public static bool CreateNewChipShortcutTriggered => Triggered(Main.ActiveShortcutSettings.CreateNewChipShortcutTriggered);
		public static bool QuitToMainMenuShortcutTriggered => Triggered(Main.ActiveShortcutSettings.QuitToMainMenuShortcutTriggered);
		public static bool SearchShortcutTriggered => Triggered(Main.ActiveShortcutSettings.SearchShortcutTriggered);
		public static bool StatsShortcutTriggered => Triggered(Main.ActiveShortcutSettings.StatsShortcutTriggered); // Community-Edit port: project stats
		public static bool SpecialChipsShortcutTriggered => Triggered(Main.ActiveShortcutSettings.SpecialChipsShortcutTriggered); // Community-Edit port: special chip maker menu

		// ---- Misc shortcuts ----
		public static bool DuplicateShortcutTriggered => Triggered(Main.ActiveShortcutSettings.DuplicateShortcutTriggered);
		public static bool ToggleGridShortcutTriggered => Triggered(Main.ActiveShortcutSettings.ToggleGridShortcutTriggered);
		public static bool ResetCameraShortcutTriggered => Triggered(Main.ActiveShortcutSettings.ResetCameraShortcutTriggered);
		public static bool UndoShortcutTriggered => Triggered(Main.ActiveShortcutSettings.UndoShortcutTriggered);
		public static bool RedoShortcutTriggered => Triggered(Main.ActiveShortcutSettings.RedoShortcutTriggered);
		public static bool LockModeShortcutTriggered => Triggered(Main.ActiveShortcutSettings.LockModeShortcutTriggered); // Community-Edit port: lock mode

		// ---- Single key shortcuts ----
		public static bool CancelShortcutTriggered => Triggered(Main.ActiveShortcutSettings.CancelShortcutTriggered);
		public static bool ConfirmShortcutTriggered => Triggered(Main.ActiveShortcutSettings.ConfirmShortcutTriggered);
		public static bool DeleteShortcutTriggered => Triggered(Main.ActiveShortcutSettings.DeleteShortcutTriggered);
		public static bool SimNextStepShortcutTriggered => Triggered(Main.ActiveShortcutSettings.SimNextStepShortcutTriggered);
		public static bool SimPauseToggleShortcutTriggered => Triggered(Main.ActiveShortcutSettings.SimPauseToggleShortcutTriggered);

		// ---- Dev shortcuts ----
		public static bool OpenSaveDataFolderShortcutTriggered => Triggered(Main.ActiveShortcutSettings.OpenSaveDataFolderShortcutTriggered);

		// ---- Modifiers ----
		public static bool SnapModeHeld => InputHelper.CtrlIsHeld;

		// In "Multi-mode", placed chips will be duplicated once placed to allow placing again; selecting a chip will add it to the current selection; etc.
		public static bool MultiModeHeld => InputHelper.AltIsHeld || InputHelper.ShiftIsHeld;
		public static bool StraightLineModeHeld => InputHelper.ShiftIsHeld;
		public static bool StraightLineModeTriggered => InputHelper.IsKeyDownThisFrame(KeyCode.LeftShift);
		public static bool CameraActionKeyHeld => InputHelper.AltIsHeld;
		public static bool TakeFirstFromCollectionModifierHeld => InputHelper.CtrlIsHeld || InputHelper.AltIsHeld || InputHelper.ShiftIsHeld;

		// ---- Settings-driven evaluation (mirrors CE KeyboardShortcuts semantics) ----

		// Settings are applied live via Main.ActiveShortcutSettings, so no per-shortcut Funcs are needed.
		// Kept for CE-parity call shape (Main.SaveAndApplyShortcutSettings calls this).
		public static void LoadShortcutSettings(ShortcutSettings settings) { }

		static bool Triggered(Shortcut shortcut)
		{
			if (shortcut == null) return false; // missing entry in an old/corrupt settings file (Loader also fills these)

			if (shortcut.ForbiddenModifier == ShortcutModifier.None && shortcut.AlternativeKeyCode == KeyCode.None && shortcut.AlternativeModifier == ShortcutModifier.None)
			{
				return ModifierHeld(shortcut.Modifier) && InputHelper.IsKeyDownThisFrame(shortcut.KeyCode);
			}

			bool modifier = ModifierHeld(shortcut.Modifier);
			bool alternativeModifier = ModifierHeld(shortcut.AlternativeModifier, false);
			bool forbiddenModifier = ModifierHeld(shortcut.ForbiddenModifier, false);
			bool keys = InputHelper.IsKeyDownThisFrame(shortcut.KeyCode) ||
			(shortcut.AlternativeKeyCode == KeyCode.None ? false : InputHelper.IsKeyDownThisFrame(shortcut.AlternativeKeyCode));

			return (modifier || alternativeModifier) && !forbiddenModifier && keys;
		}

		// Evaluated directly (was a Func<bool> factory: every shortcut poll allocated a closure, dozens per frame)
		static bool ModifierHeld(ShortcutModifier modifier, bool isStandardModifier = true)
		{
			switch (modifier)
			{
				case ShortcutModifier.None:
					return isStandardModifier;
				case ShortcutModifier.Ctrl:
					return InputHelper.CtrlIsHeld && !(InputHelper.ShiftIsHeld || InputHelper.AltIsHeld);
				case ShortcutModifier.Shift:
					return InputHelper.ShiftIsHeld && !(InputHelper.CtrlIsHeld || InputHelper.AltIsHeld);
				case ShortcutModifier.Alt:
					return InputHelper.AltIsHeld && !(InputHelper.CtrlIsHeld || InputHelper.ShiftIsHeld);
				case ShortcutModifier.CtrlAndShift:
					return InputHelper.CtrlIsHeld && InputHelper.ShiftIsHeld && !InputHelper.AltIsHeld;
				case ShortcutModifier.CtrlShiftAlt:
					return InputHelper.CtrlIsHeld && InputHelper.ShiftIsHeld && InputHelper.AltIsHeld;
				case ShortcutModifier.RightAlt:
					return InputHelper.RightAltIsHeld && !(InputHelper.CtrlIsHeld || InputHelper.ShiftIsHeld);
				default:
					return false;
			}
		}
	}
}
