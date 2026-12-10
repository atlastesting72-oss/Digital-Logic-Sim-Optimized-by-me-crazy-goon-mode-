using System;
using System.IO;
using DLS.Description;
using DLS.Game;
using UnityEngine;

namespace DLS.SaveSystem
{
	public static class Saver
	{
		public static void SaveShortcutSettings(ShortcutSettings shortcutSettings) // Community-Edit port
		{
			Serializer.SerializeToFile(shortcutSettings, SavePaths.ShortcutSettingsPath);
		}

		public static void SaveAppSettings(AppSettings settings)
		{
			Serializer.SerializeToFile(settings, SavePaths.AppSettingsPath);
		}

		public static void SaveProjectDescription(ProjectDescription projectDescription)
		{
			projectDescription.LastSaveTime = DateTime.Now;
			projectDescription.DLSVersion_LastSaved = Main.DLSVersion.ToString();
			projectDescription.DLSVersion_EarliestCompatible = Main.EarliestCompatibleSaveString; // tagged so upstream DLS refuses cleanly

			Serializer.SerializeToFile(projectDescription, SavePaths.GetProjectDescriptionPath(projectDescription.ProjectName));
		}

		public static void RenameProject(string nameOld, string nameNew)
		{
			ProjectDescription desc = Loader.LoadProjectDescription(nameOld);
			desc.ProjectName = nameNew;
			Directory.Move(SavePaths.GetProjectPath(nameOld), SavePaths.GetProjectPath(nameNew));
			SaveProjectDescription(desc);
		}

		public static void DuplicateProject(string nameOriginal, string nameDuplicate)
		{
			SaveUtils.CopyDirectory(SavePaths.GetProjectPath(nameOriginal), SavePaths.GetProjectPath(nameDuplicate), true);
			ProjectDescription descNew = Loader.LoadProjectDescription(nameDuplicate);
			descNew.ProjectName = nameDuplicate;
			SaveProjectDescription(descNew);
		}

		public static void SaveChip(ChipDescription chipDescription, string projectName)
		{
			Serializer.SerializeToFile(chipDescription, GetChipFilePath(chipDescription.Name, projectName));
		}

		// Direct structural deep clone (avoids full JSON serialize + deserialize round-trip)
		public static ChipDescription CloneChipDescription(ChipDescription desc)
		{
			if (desc == null) return null;

			SubChipDescription[] subChipsCopy = null;
			if (desc.SubChips != null)
			{
				subChipsCopy = new SubChipDescription[desc.SubChips.Length];
				for (int i = 0; i < desc.SubChips.Length; i++)
				{
					SubChipDescription s = desc.SubChips[i];
					s.OutputPinColourInfo = (OutputPinColourInfo[])s.OutputPinColourInfo?.Clone();
					s.InternalData = (uint[])s.InternalData?.Clone();
					subChipsCopy[i] = s;
				}
			}

			WireDescription[] wiresCopy = null;
			if (desc.Wires != null)
			{
				wiresCopy = new WireDescription[desc.Wires.Length];
				for (int i = 0; i < desc.Wires.Length; i++)
				{
					WireDescription w = desc.Wires[i];
					w.Points = (Vector2[])w.Points?.Clone();
					wiresCopy[i] = w;
				}
			}

			return new ChipDescription
			{
				DLSVersion = desc.DLSVersion,
				Name = desc.Name,
				NameLocation = desc.NameLocation,
				ChipType = desc.ChipType,
				Size = desc.Size,
				Colour = new Color(desc.Colour.r, desc.Colour.g, desc.Colour.b, 1f),
				InputPins = (PinDescription[])desc.InputPins?.Clone(),
				OutputPins = (PinDescription[])desc.OutputPins?.Clone(),
				SubChips = subChipsCopy,
				Wires = wiresCopy,
				Displays = (DisplayDescription[])desc.Displays?.Clone(),
				HasCustomLayout = desc.HasCustomLayout // was dropped: cancelling the customize menu reverted to the default layout
			};
		}

		public static string CreateSerializedChipDescription(ChipDescription chipDescription) => Serializer.SerializeChipDescription(chipDescription);

		// Delete chip save file, with option to keep backup in a DeletedChips folder.
		public static void DeleteChip(string chipName, string projectName, bool backupInDeletedFolder = true)
		{
			string filePath = GetChipFilePath(chipName, projectName);
			if (backupInDeletedFolder)
			{
				string deletedChipDirectoryPath = SavePaths.GetDeletedChipsPath(projectName);
				string deletedFilePath = SaveUtils.EnsureUniqueFileName(Path.Combine(deletedChipDirectoryPath, chipName + ".json"));
				SavePaths.EnsureDirectoryExists(Path.GetDirectoryName(deletedFilePath));
				File.Move(filePath, deletedFilePath);
			}
			else
			{
				File.Delete(filePath);
			}
		}

		public static void DeleteProject(string projectName, bool backupInDeletedFolder = true)
		{
			string projectPath = SavePaths.GetProjectPath(projectName);

			if (backupInDeletedFolder)
			{
				SavePaths.EnsureDirectoryExists(SavePaths.DeletedProjectsPath);
				string deletedPath = Path.Combine(SavePaths.DeletedProjectsPath, projectName);
				deletedPath = SaveUtils.EnsureUniqueDirectoryName(deletedPath);
				Directory.Move(projectPath, deletedPath);
			}
		}

		public static bool HasUnsavedChanges(ChipDescription lastSaved, ChipDescription current)
		{
			return !UnsavedChangeDetector.AreEquivalent(lastSaved, current);
		}

		static string GetChipFilePath(string chipName, string projectName)
		{
			string saveDirectoryPath = SavePaths.GetChipsPath(projectName);
			return Path.Combine(saveDirectoryPath, chipName + ".json");
		}
	}
}