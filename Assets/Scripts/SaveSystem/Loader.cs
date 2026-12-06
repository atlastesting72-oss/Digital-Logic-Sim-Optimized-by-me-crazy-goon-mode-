using System;
using System.Collections.Generic;
using System.IO;
using DLS.Description;
using DLS.Game;

namespace DLS.SaveSystem
{
	public static class Loader
	{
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
			ChipLibrary chipLibrary = LoadChipLibrary(projectDescription);
			EnsureNewBuiltinsInCollections(projectDescription, chipLibrary);
			return new Project(projectDescription, chipLibrary);
		}

		// Ensure newly added built-in chips appear in the expected collections of existing saved projects
		// (skips any chip already placed in a collection or shadowed by a player custom chip of the same name).
		static void EnsureNewBuiltinsInCollections(ProjectDescription desc, ChipLibrary lib)
		{
			if (desc.ChipCollections == null) return;

			(string colName, ChipType type)[] additions =
			{
				("BASIC", ChipType.Keyboard),
				("BASIC", ChipType.Rng_8Bit),
				("BASIC", ChipType.Halt),
				("BASIC", ChipType.Const_Low),
				("BASIC", ChipType.Const_High),
				("DISPLAY", ChipType.DisplayDot_128x64),
				("DISPLAY", ChipType.DisplayRGB_64x64),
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

			ChipDescription[] allBuiltins = BuiltinChipCreator.CreateAllBuiltinChipDescriptions();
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