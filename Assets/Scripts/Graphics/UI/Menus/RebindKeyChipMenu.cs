using System;
using System.Linq;
using DLS.Game;
using DLS.Simulation;
using Seb.Helpers;
using Seb.Vis;
using Seb.Vis.UI;
using UnityEngine;

namespace DLS.Graphics
{
	// Community-Edit port: rebind a KEY chip by capturing a physical key (KeyCode), scroll input,
	// or the "No Key" option (= output high when no keys are pressed).
	public static class RebindKeyChipMenu
	{
		static SubChipInstance keyChip;
		static KeyCode chosenKey;

		public static void DrawMenu()
		{
			MenuHelper.DrawBackgroundOverlay();
			Draw.ID panelID = UI.ReservePanel();
			DrawSettings.UIThemeDLS theme = DrawSettings.ActiveUITheme;

			Vector2 pos = UI.Centre + Vector2.up * (UI.HalfHeight * 0.25f);

			using (UI.BeginBoundsScope(true))
			{
				// Draw the text instructions
				UI.DrawText("Press a key to rebind\n (Alphanumeric, Symbols/Punctuation (Physical keys), and numpad keys only)", theme.FontBold, theme.FontSizeRegular, pos, Anchor.TextCentre, Color.white * 0.8f);

				string chosenKeyName = InputHelper.UintToKeyName((uint)chosenKey);
				float nameUILengthMultiplier = 1.2f;
				float panelWidth = 3.5f + (chosenKeyName?.Length ?? 0) * nameUILengthMultiplier;

				UI.DrawPanel(UI.PrevBounds.CentreBottom + Vector2.down, new Vector2(panelWidth, 3.5f), new Color(0.1f, 0.1f, 0.1f), Anchor.CentreTop);
				UI.DrawText(chosenKeyName, theme.FontBold, theme.FontSizeRegular * 1.5f, UI.PrevBounds.Centre, Anchor.TextCentre, Color.white);

				MenuHelper.CancelConfirmResult result = MenuHelper.DrawCancelConfirmButtons(UI.GetCurrentBoundsScope().BottomLeft, UI.GetCurrentBoundsScope().Width, true, false); // Can't use keybinds to select anymore

				// Check if hovering over buttons
				bool hoveringOverButtons = UI.MouseInsideBounds(UI.PrevBounds);

				MenuHelper.DrawReservedMenuPanel(panelID, UI.GetCurrentBoundsScope());

				// Draw no key pressed option (and check if clicked)
				bool noKeyButtonUsed = false;
				if (UI.Button("No Key", theme.ButtonTheme, new Vector2(UI.Centre.x, UI.GetCurrentBoundsScope().Bottom + 0.75f), new Vector2(7f, 1.6f), anchor: Anchor.Centre))
				{
					chosenKey = KeyCode.None;
					noKeyButtonUsed = true;
				}

				hoveringOverButtons = hoveringOverButtons || UI.MouseInsideBounds(UI.PrevBounds);

				// Check if scrolling
				float scrollInput = InputHelper.MouseScrollDelta.y;
				bool scrolling = scrollInput != 0f;

				// Check for key input or scrolling only if not hovering over buttons
				if ((InputHelper.AnyKeyOrMouseDownThisFrame || scrolling) && !hoveringOverButtons && !noKeyButtonUsed)
				{
					if (scrolling)
					{
						// 0 -> 99998 (unused), negative -> 99997 (Scroll Down), positive -> 99999 (Scroll Up)
						uint scrollType = 99998;
						if (scrollInput < 0f) scrollType = InputHelper.KeyCodeScrollDown;
						else if (scrollInput > 0f) scrollType = InputHelper.KeyCodeScrollUp;

						if (scrollType != 99998) chosenKey = (KeyCode)scrollType;
					}
					else
					{
						KeyCode activeKeyCode = InputHelper.GetKeyCodePressedThisFrame();
						if (activeKeyCode != KeyCode.None && InputHelper.ValidInputKeys.Contains(activeKeyCode))
						{
							chosenKey = activeKeyCode;
						}
					}
				}

				if (result == MenuHelper.CancelConfirmResult.Cancel)
				{
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
				}
				else if (result == MenuHelper.CancelConfirmResult.Confirm)
				{
					Project.ActiveProject.NotifyKeyChipBindingChanged(keyChip, (uint)chosenKey);
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
				}
			}
		}

		public static void OnMenuOpened()
		{
			keyChip = (SubChipInstance)ContextMenu.interactionContext;
			chosenKey = (KeyCode)keyChip.InternalData[0];
		}
	}
}
