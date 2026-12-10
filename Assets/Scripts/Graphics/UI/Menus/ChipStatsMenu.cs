using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.Game;
using Seb.Types;
using Seb.Vis;
using Seb.Vis.UI;
using UnityEngine;

namespace DLS.Graphics
{
	// Community-Edit port: per-chip usage statistics
	public static class ChipStatsMenu
	{
		const float entrySpacing = 0.5f;
		const float menuWidth = 55;
		const float verticalOffset = 22;

		static readonly Vector2 entrySize = new(menuWidth, DrawSettings.SelectorWheelHeight);
		public static readonly Vector2 settingFieldSize = new(entrySize.x / 3, entrySize.y);

		static string chip;
		static bool isChipBuiltIn;

		// Cached stats (computed once when the menu opens)
		static uint cachedUses;
		static int cachedUsedBy;
		static long cachedUsesTotal;
		static int cachedNumOfChipsInChip;

		// ---- Stats labels ----
		static readonly string usesLabel = "Uses";
		static readonly string totalUsesLabel = "Total uses";
		static readonly string usedByLabel = "Used by";
		static readonly string numOfChipsInChipLabel = "Number of chips in this chip";

		public static void SetChip(string chip)
		{
			ChipStatsMenu.chip = chip;
			isChipBuiltIn = Project.ActiveProject.chipLibrary.IsBuiltinChip(chip);
		}

		public static void OnMenuOpened()
		{
			cachedUses = GetChipUses();
			cachedUsedBy = GetChipUsedBy();
			cachedUsesTotal = GetChipUsesTotal();
			cachedNumOfChipsInChip = GetNumOfChipsInChip();
		}

		public static void DrawMenu()
		{
			DrawSettings.UIThemeDLS theme = DrawSettings.ActiveUITheme;
			MenuHelper.DrawBackgroundOverlay();
			Draw.ID panelID = UI.ReservePanel();

			const int inputTextPad = 1;
			Color labelCol = Color.white;
			Vector2 topLeft = UI.Centre + new Vector2(-menuWidth / 2, verticalOffset);
			Vector2 labelPosCurr = topLeft;

			using (UI.BeginBoundsScope(true))
			{
				// Draw stats
				Vector2 usesLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, usesLabel, labelCol * 0.75f, true);
				UI.DrawPanel(usesLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(cachedUses.ToString(), theme.FontBold, theme.FontSizeRegular, usesLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);
				AddSpacing();

				Vector2 usedByLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, usedByLabel, labelCol * 0.75f, true);
				UI.DrawPanel(usedByLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(cachedUsedBy.ToString(), theme.FontBold, theme.FontSizeRegular, usedByLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);
				AddSpacing();

				Vector2 totalUsesLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, totalUsesLabel, labelCol * 0.75f, true);
				UI.DrawPanel(totalUsesLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(cachedUsesTotal.ToString(), theme.FontBold, theme.FontSizeRegular, totalUsesLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);

				if (!isChipBuiltIn)
				{
					AddSpacing();
					Vector2 numOfChipsInChipLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, numOfChipsInChipLabel, labelCol * 0.75f, true);
					UI.DrawPanel(numOfChipsInChipLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
					UI.DrawText(cachedNumOfChipsInChip.ToString(), theme.FontBold, theme.FontSizeRegular, numOfChipsInChipLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);
				}

				// Draw close
				Vector2 buttonTopLeft = new(50, UI.PrevBounds.Bottom - 1 * (DrawSettings.DefaultButtonSpacing * 6));
				bool result = UI.Button("CLOSE", MenuHelper.Theme.ButtonTheme, buttonTopLeft, new Vector2(menuWidth / 1.118f, 0));

				// Draw menu background
				Bounds2D menuBounds = UI.GetCurrentBoundsScope();
				MenuHelper.DrawReservedMenuPanel(panelID, menuBounds);

				// Close
				if (result)
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
			}

			// Community-Edit port: respond to escape shortcut
			if (KeyboardShortcuts.CancelShortcutTriggered)
			{
				UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
			}

			return;

			void AddSpacing()
			{
				labelPosCurr.y -= entrySize.y + entrySpacing;
			}
		}

		// Number of direct placements of this chip across all custom chips (self-references excluded)
		static uint GetChipUses()
		{
			uint uses = 0;
			foreach (ChipDescription chip in Project.ActiveProject.chipLibrary.allChips)
				if (chip.Name != ChipStatsMenu.chip)
					foreach (SubChipDescription subChip in chip.SubChips)
						if (subChip.Name == ChipStatsMenu.chip) uses++;

			return uses;
		}

		// Transitive usage: how many instances of this chip exist when every top-level custom chip (one not used inside
		// any other chip) is fully expanded. (This used to count the leaf chips INSIDE the selected chip instead, so
		// builtins always showed 0.) Counting only top-level chips avoids counting a chip's definition and its
		// placements twice.
		static long GetChipUsesTotal()
		{
			ChipLibrary library = Project.ActiveProject.chipLibrary;
			HashSet<string> usedAsSubchip = new(ChipDescription.NameComparer);
			foreach (ChipDescription c in library.allChips)
			{
				if (c?.SubChips == null) continue;
				foreach (SubChipDescription s in c.SubChips) usedAsSubchip.Add(s.Name);
			}

			Dictionary<string, long> memo = new(ChipDescription.NameComparer);
			HashSet<string> path = new(ChipDescription.NameComparer);
			long total = 0;
			foreach (ChipDescription c in library.allChips)
			{
				if (c == null || c.ChipType != ChipType.Custom || usedAsSubchip.Contains(c.Name)) continue;
				total += CountOccurrences(c, memo, path);
			}
			return total;
		}

		// Number of instances of the selected chip inside the full expansion of 'container' (memoized, cycle-safe)
		static long CountOccurrences(ChipDescription container, Dictionary<string, long> memo, HashSet<string> path)
		{
			if (memo.TryGetValue(container.Name, out long cached)) return cached;
			if (!path.Add(container.Name)) return 0; // corrupt self-referencing chip: don't recurse forever

			long count = 0;
			foreach (SubChipDescription sub in container.SubChips)
			{
				if (ChipDescription.NameMatch(sub.Name, chip)) count++;
				else if (IsCustomSubChip(sub.Name) && Project.ActiveProject.chipLibrary.TryGetChipDescription(sub.Name, out ChipDescription subDesc) && subDesc != null)
				{
					count += CountOccurrences(subDesc, memo, path);
				}
			}

			path.Remove(container.Name);
			memo[container.Name] = count;
			return count;
		}

		static bool IsCustomSubChip(string name) => !Project.ActiveProject.chipLibrary.IsBuiltinChip(name);

		static int GetChipUsedBy() =>
			Project.ActiveProject.chipLibrary.GetDirectParentChips(chip).Length;

		static int GetNumOfChipsInChip() =>
			Project.ActiveProject.chipLibrary.GetChipDescription(chip).SubChips.Length;
	}
}
