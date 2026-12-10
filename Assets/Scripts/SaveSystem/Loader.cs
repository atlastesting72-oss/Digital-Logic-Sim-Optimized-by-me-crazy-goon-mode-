using System;
using System.Collections.Generic;
using System.IO;
using DLS.Description;
using DLS.Game;

namespace DLS.SaveSystem
{
	public static class Loader
	{
		public static ShortcutSettings LoadShortcutSettings() // Community-Edit port
		{
			ShortcutSettings defaults = ShortcutSettings.Default();
			if (!File.Exists(SavePaths.ShortcutSettingsPath)) return defaults;

			try
			{
				string shortcutsString = File.ReadAllText(SavePaths.ShortcutSettingsPath);
				return FillMissingShortcuts(Serializer.DeserializeShortcutSettings(shortcutsString), defaults);
			}
			catch (Exception e)
			{
				UnityEngine.Debug.LogWarning("Failed to load shortcut settings, using defaults: " + e.Message);
				return defaults;
			}
		}

		// A shortcuts file from an older build (missing newer fields) or a corrupt one deserializes with null
		// Shortcut entries; KeyboardShortcuts.Triggered(null) then threw every frame, and the broken settings were
		// immediately saved back. Fill every missing entry from the defaults.
		static ShortcutSettings FillMissingShortcuts(ShortcutSettings loaded, ShortcutSettings defaults)
		{
			object boxed = loaded; // box so FieldInfo.SetValue mutates this copy of the struct
			foreach (System.Reflection.FieldInfo field in typeof(ShortcutSettings).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
			{
				if (field.FieldType == typeof(Shortcut) && field.GetValue(boxed) == null)
				{
					field.SetValue(boxed, field.GetValue(defaults));
				}
			}
			return (ShortcutSettings)boxed;
		}

		public static AppSettings LoadAppSettings()
		{
			if (File.Exists(SavePaths.AppSettingsPath))
			{
				return Serializer.DeserializeAppSettingsFromFile(SavePaths.AppSettingsPath);
			}

			return AppSettings.Default();
		}

		public static Project LoadProject(string projectName)
		{
			ProjectDescription projectDescription = LoadProjectDescription(projectName);
			NormalizeProjectDescriptionLists(ref projectDescription);
			// Community-Edit port: stats fields are absent in older saves (null/default) -- initialize them
			if (projectDescription.TimeSpentSinceCreated == null) projectDescription.TimeSpentSinceCreated = new CustomStopwatch();
			if (projectDescription.CreationTime == default) projectDescription.CreationTime = DateTime.Now;
			ChipLibrary chipLibrary = LoadChipLibrary(projectDescription);
			EnsureNewBuiltinsInCollections(projectDescription, chipLibrary);
			return new Project(projectDescription, chipLibrary);
		}

		// Older saves predate the variable-width lists; normalize to empty so defaults are used and
		// save-state comparisons don't flag phantom "unsaved changes".
		public static void NormalizeProjectDescriptionLists(ref ProjectDescription desc)
		{
			if (desc.CustomPinBitCounts == null) desc.CustomPinBitCounts = new List<int>();
			if (desc.SplitMergePairs == null) desc.SplitMergePairs = new List<SplitMergePair>();
		}

		// Ensure newly added built-in chips appear in the expected collections of existing saved projects
		// (skips any chip already placed in a collection or shadowed by a player custom chip of the same name).
		public static void EnsureNewBuiltinsInCollections(ProjectDescription desc, ChipLibrary lib)
		{
			if (desc.ChipCollections == null) return;

			(string colName, ChipType type)[] additions =
			{
				("BASIC", ChipType.Keyboard),
				("BASIC", ChipType.Rng_8Bit),
				("BASIC", ChipType.Halt),
				("BASIC", ChipType.Const_Low),
				("BASIC", ChipType.Const_High),
				("BASIC", ChipType.Const_8Bit),
				("BASIC", ChipType.Detector),
				("BASIC", ChipType.SPS),
				("BASIC", ChipType.RTC),
				("IN/OUT", ChipType.Button),
				// ("IN/OUT", ChipType.Toggle) removed — Community-Edit polish: DIP switch no longer offered (redundant with button + IN pins)
				("MEMORY", ChipType.EEPROM_256x16),
				("DISPLAY", ChipType.DisplayDot_128x64),
				("DISPLAY", ChipType.DisplayRGB_64x64),
				("DISPLAY", ChipType.DisplayRGBTouch),
				("AUDIO", ChipType.Buzzer),
				("MEMORY", ChipType.Rom_4Kx8),
				("MEMORY", ChipType.Rom_64Kx8),
				("MEMORY", ChipType.Ram_256x8),
				("MEMORY", ChipType.Ram_4Kx8),
				("MEMORY", ChipType.Ram_128Kx8),
				("MEMORY", ChipType.Ram_1Mx8)
			};

			HashSet<string> existing = new(ChipDescription.NameComparer);
			Dictionary<string, ChipCollection> colByName = new(ChipDescription.NameComparer);

			for (int i = 0; i < desc.ChipCollections.Count; i++)
			{
				ChipCollection col = desc.ChipCollections[i];
				colByName[col.Name] = col;
				for (int j = 0; j < col.Chips.Count; j++) existing.Add(col.Chips[j]);
			}

			HashSet<ChipCollection> modified = new();
			for (int i = 0; i < additions.Length; i++)
			{
				string name = ChipTypeHelper.GetName(additions[i].type);
				if (!lib.IsBuiltinChip(name) || existing.Contains(name)) continue;

				if (!colByName.TryGetValue(additions[i].colName, out ChipCollection target))
				{
					target = new ChipCollection(additions[i].colName);
					desc.ChipCollections.Add(target);
					colByName[target.Name] = target;
				}

				target.Chips.Add(name);
				existing.Add(name);
				modified.Add(target);
			}

			// Variable-width builtins: instance names are width-specific (IN-16, BUS-32, 16-8BIT, ...)
			(string colName, string name)[] varAdditions =
			{
				("IN/OUT", ChipTypeHelper.VarPinName(true, 16)),
				("IN/OUT", ChipTypeHelper.VarPinName(true, 32)),
				("IN/OUT", ChipTypeHelper.VarPinName(false, 16)),
				("IN/OUT", ChipTypeHelper.VarPinName(false, 32)),
				("MERGE/SPLIT", ChipTypeHelper.VarMergeName(8, 16)),
				("MERGE/SPLIT", ChipTypeHelper.VarMergeName(16, 32)),
				("MERGE/SPLIT", ChipTypeHelper.VarSplitName(16, 8)),
				("MERGE/SPLIT", ChipTypeHelper.VarSplitName(32, 16)),
				("BUS", ChipTypeHelper.VarBusName(16)),
				("BUS", ChipTypeHelper.VarBusName(32))
			};

			for (int i = 0; i < varAdditions.Length; i++)
			{
				string name = varAdditions[i].name;
				if (!lib.IsBuiltinChip(name) || existing.Contains(name)) continue;

				if (!colByName.TryGetValue(varAdditions[i].colName, out ChipCollection target))
				{
					target = new ChipCollection(varAdditions[i].colName);
					desc.ChipCollections.Add(target);
					colByName[target.Name] = target;
				}

				target.Chips.Add(name);
				existing.Add(name);
				modified.Add(target);
			}

			foreach (ChipCollection col in modified)
			{
				col.UpdateDisplayStrings();
			}
		}

		public static bool ProjectExists(string projectName)
		{
			string path = SavePaths.GetProjectDescriptionPath(projectName);
			return File.Exists(path);
		}

		public static ProjectDescription LoadProjectDescription(string projectName)
		{
			string path = SavePaths.GetProjectDescriptionPath(projectName);
			if (!File.Exists(path)) throw new Exception("No project description found at " + path);

			ProjectDescription desc = Serializer.DeserializeProjectDescriptionFromFile(path);
			desc.ProjectName = projectName; // Enforce name = directory name (in case player modifies manually -- operations like deleting projects rely on this)
			NormalizeProjectDescriptionLists(ref desc);

			for (int i = 0; i < desc.StarredList.Count; i++)
			{
				StarredItem starred = desc.StarredList[i];
				starred.CacheDisplayStrings();
				desc.StarredList[i] = starred;
			}

			foreach (ChipCollection collection in desc.ChipCollections)
			{
				collection.UpdateDisplayStrings();
			}

			return desc;
		}

		// Get list of saved project descriptions (ordered by last save time)
		public static ProjectDescription[] LoadAllProjectDescriptions()
		{
			List<ProjectDescription> projectDescriptions = new();

			foreach (string dir in Directory.EnumerateDirectories(SavePaths.ProjectsPath))
			{
				try
				{
					string projectName = Path.GetFileName(dir);
					projectDescriptions.Add(LoadProjectDescription(projectName));
				}
				catch (Exception)
				{
					// Ignore invalid project directory
				}
			}

			projectDescriptions.Sort((a, b) => b.LastSaveTime.CompareTo(a.LastSaveTime));
			return projectDescriptions.ToArray();
		}

		static ChipLibrary LoadChipLibrary(ProjectDescription projectDescription)
		{
			string chipDirectoryPath = SavePaths.GetChipsPath(projectDescription.ProjectName);
			int customCount = projectDescription.AllCustomChipNames.Length;
			ChipDescription[] loadedChips = new ChipDescription[customCount];

			if (!Directory.Exists(chipDirectoryPath) && customCount > 0) throw new DirectoryNotFoundException(chipDirectoryPath);

			ChipDescription[] allBuiltins = BuiltinChipCreator.CreateAllBuiltinChipDescriptions(projectDescription);
			HashSet<string> customChipNameHashset = new(customCount, ChipDescription.NameComparer);

			for (int i = 0; i < customCount; i++)
			{
				string chipPath = Path.Combine(chipDirectoryPath, projectDescription.AllCustomChipNames[i] + ".json");
				ChipDescription chipDesc = Serializer.DeserializeChipDescriptionFromFile(chipPath);
				loadedChips[i] = chipDesc;
				customChipNameHashset.Add(chipDesc.Name);
			}

			// Exclude built-in chips shadowed by a custom chip with the same name
			int keptBuiltins = 0;
			for (int i = 0; i < allBuiltins.Length; i++)
			{
				if (!customChipNameHashset.Contains(allBuiltins[i].Name)) keptBuiltins++;
			}

			ChipDescription[] builtinChips;
			if (keptBuiltins == allBuiltins.Length)
			{
				builtinChips = allBuiltins;
			}
			else
			{
				builtinChips = new ChipDescription[keptBuiltins];
				int w = 0;
				for (int i = 0; i < allBuiltins.Length; i++)
				{
					if (!customChipNameHashset.Contains(allBuiltins[i].Name)) builtinChips[w++] = allBuiltins[i];
				}
			}

			UpgradeHelper.ApplyVersionChanges(loadedChips, builtinChips);
			return new ChipLibrary(loadedChips, builtinChips);
		}
	}
}