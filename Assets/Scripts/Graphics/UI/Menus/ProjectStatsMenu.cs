using System;
using System.Collections.Generic;
using System.Globalization;
using DLS.Description;
using DLS.Game;
using Seb.Types;
using Seb.Vis;
using Seb.Vis.UI;
using UnityEngine;

namespace DLS.Graphics
{
	// Community-Edit port: whole-project statistics
	public static class ProjectStatsMenu
	{
		const float entrySpacing = 0.5f;
		const float menuWidth = 55;
		const float verticalOffset = 22;

		static readonly Vector2 entrySize = new(menuWidth, DrawSettings.SelectorWheelHeight);
		public static readonly Vector2 settingFieldSize = new(entrySize.x / 3, entrySize.y);

		// ---- Stats ----
		static readonly string srscLabel = "Steps ran since created";
		static readonly string tsscLabel = "Time spent since created";
		static readonly string createdOnLabel = "Created on";
		static readonly string chipsLabel = "Chips";
		static readonly string chipsUsedLabel = "Chips used";
		static readonly string chipsUsedTotalLabel = "Total chips used";

		// Cached stats (computed once when the menu opens)
		static long cachedChipsUsed;
		static long cachedTotalChipsUsed;

		public static void OnMenuOpened()
		{
			cachedChipsUsed = GetChipsUsed();
			cachedTotalChipsUsed = GetTotalChipsUsed();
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

			// Steps ran counter updates while the simulation runs, so read it live
			ulong stepsRan = Project.ActiveProject.description.StepsRanSinceCreated;
			string timeSpent = FormatTime(Project.ActiveProject.description.TimeSpentSinceCreated.Elapsed);
			string createdOn = FormatTime(Project.ActiveProject.description.CreationTime);
			int chipsCount = Project.ActiveProject.chipLibrary.allChips.Count;

			using (UI.BeginBoundsScope(true))
			{
				// Draw stats
				Vector2 srscLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, srscLabel, labelCol * 0.75f, true);
				UI.DrawPanel(srscLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(stepsRan.ToString(), theme.FontBold, theme.FontSizeRegular, srscLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);
				AddSpacing();

				Vector2 tsscLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, tsscLabel, labelCol * 0.75f, true);
				UI.DrawPanel(tsscLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(timeSpent, theme.FontBold, theme.FontSizeRegular, tsscLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);
				AddSpacing();

				Vector2 createdOnLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, createdOnLabel, labelCol * 0.75f, true);
				UI.DrawPanel(createdOnLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(createdOn, theme.FontBold, theme.FontSizeRegular, createdOnLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);
				AddSpacing();

				Vector2 chipsLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, chipsLabel, labelCol * 0.75f, true);
				UI.DrawPanel(chipsLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(chipsCount.ToString(), theme.FontBold, theme.FontSizeRegular, chipsLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);
				AddSpacing();

				Vector2 chipsUsedLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, chipsUsedLabel, labelCol * 0.75f, true);
				UI.DrawPanel(chipsUsedLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(cachedChipsUsed.ToString(), theme.FontBold, theme.FontSizeRegular, chipsUsedLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);
				AddSpacing();

				Vector2 chipsUsedTotalLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, chipsUsedTotalLabel, labelCol * 0.75f, true);
				UI.DrawPanel(chipsUsedTotalLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(cachedTotalChipsUsed.ToString(), theme.FontBold, theme.FontSizeRegular, chipsUsedTotalLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, Color.white);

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

		// Total number of chip instances placed (direct subchip placements across all custom chips)
		static long GetChipsUsed()
		{
			long uses = 0;
			foreach (ChipDescription chip in Project.ActiveProject.chipLibrary.allChips)
				uses += chip.SubChips.Length;

			return uses;
		}

		// Transitive: expanded instance count across the whole hierarchy (a custom chip counts
		// as the expanded count of its contents; builtin chips count as one each)
		static long GetTotalChipsUsed()
		{
			Dictionary<string, long> expandedCounts = new();
			long total = 0;
			foreach (ChipDescription chip in Project.ActiveProject.chipLibrary.allChips)
				total += CountChipExpanded(chip, expandedCounts, 0);
			return total;
		}

		static long CountChipExpanded(ChipDescription chip, Dictionary<string, long> expandedCounts, int depth)
		{
			if (chip == null || depth > 100) return 1;
			if (expandedCounts.TryGetValue(chip.Name, out long cached)) return cached;

			long count = 0;
			foreach (SubChipDescription sub in chip.SubChips)
			{
				bool isCustom = !Project.ActiveProject.chipLibrary.IsBuiltinChip(sub.Name);
				count += isCustom ? CountChipExpanded(Project.ActiveProject.chipLibrary.GetChipDescription(sub.Name), expandedCounts, depth + 1) : 1;
			}

			expandedCounts[chip.Name] = count;
			return count;
		}

		static string FormatTime(TimeSpan time)
		{
			if (time.Days == 0 && time.Hours == 0 && time.Minutes == 0)
				return $"{time.Seconds}s";
			else if (time.Days == 0 && time.Hours == 0)
				return $"{time.Minutes}m {time.Seconds}s";
			else if (time.Days == 0)
				return $"{time.Hours}h {time.Minutes}m {time.Seconds}s";
			else
				return $"{time.Days}d {time.Hours}h {time.Minutes}m {time.Seconds}s";
		}

		static string FormatTime(DateTime time)
		{
			return time.ToString(@"MMM dd\, yyyy", CultureInfo.InvariantCulture);
		}
	}
}
