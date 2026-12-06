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
			return new Project(projectDescription, chipLibrary);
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