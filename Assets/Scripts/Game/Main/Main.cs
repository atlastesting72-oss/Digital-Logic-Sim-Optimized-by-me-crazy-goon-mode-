using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Graphics;
using DLS.SaveSystem;
using UnityEngine;

namespace DLS.Game
{
	public static class Main
	{
		public static readonly Version DLSVersion = new(2, 1, 6);
		public static readonly Version DLSVersion_EarliestCompatible = new(2, 0, 0);
		// Written into saved projects as "<EarliestCompatible>-optimized". Upstream DLS parses each part with int.Parse,
		// so it lists these projects as "Unrecognized project format" instead of opening them and crashing on the
		// fork's extra chip types / 16-32 bit pins. This build's Version.Parse ignores the suffix.
		public const string ForkSaveVersionTag = "-optimized";
		public static string EarliestCompatibleSaveString => DLSVersion_EarliestCompatible + ForkSaveVersionTag;
		public const string LastUpdatedString = "5 May 2025";
		// Community-Edit port: mod version identity shown on the main menu
		public static readonly Version DLSVersion_ModdedID = new(1, 2, 1);
		public const string LastUpdatedModdedString = "7 February 2026";
		public static AppSettings ActiveAppSettings;
		public static ShortcutSettings ActiveShortcutSettings; // Community-Edit port

		public static Project ActiveProject { get; private set; }

		public static Vector2Int FullScreenResolution => new(Display.main.systemWidth, Display.main.systemHeight);
		public static AudioState audioState;

		public static void Init(AudioState audioState)
		{
			SavePaths.EnsureDirectoryExists(SavePaths.ProjectsPath);
			SaveAndApplyAppSettings(Loader.LoadAppSettings());
			SaveAndApplyShortcutSettings(Loader.LoadShortcutSettings()); // Community-Edit port
			Main.audioState = audioState;
		}

		public static void Update()
		{
			if (UIDrawer.ActiveMenu != UIDrawer.MenuType.MainMenu)
			{
				CameraController.Update();
				ActiveProject.Update();

				InteractionState.ClearFrame();
				WorldDrawer.DrawWorld(ActiveProject);
			}

			UIDrawer.Draw();

			HandleGlobalInput();
		}


		// Community-Edit port: persist + apply rebindable shortcut settings
		public static void SaveAndApplyShortcutSettings(ShortcutSettings shortcutSettings)
		{
			ActiveShortcutSettings = shortcutSettings;
			Saver.SaveShortcutSettings(shortcutSettings);
			KeyboardShortcuts.LoadShortcutSettings(shortcutSettings);
		}

		public static void SaveAndApplyAppSettings(AppSettings newSettings)
		{
			// Save new settings
			ActiveAppSettings = newSettings;
			Saver.SaveAppSettings(newSettings);
			// Apply settings to app
			int width = newSettings.fullscreenMode is FullScreenMode.Windowed ? newSettings.ResolutionX : FullScreenResolution.x;
			int height = newSettings.fullscreenMode is FullScreenMode.Windowed ? newSettings.ResolutionY : FullScreenResolution.y;
			Screen.SetResolution(width, height, newSettings.fullscreenMode);
			QualitySettings.vSyncCount = newSettings.VSyncEnabled ? 1 : 0;
		}

		public static void LoadMainMenu()
		{
			ActiveProject?.NotifyExit();
			UIDrawer.SetActiveMenu(UIDrawer.MenuType.MainMenu);
		}

		public static void CreateOrLoadProject(string projectName, string startupChipName = "")
		{
			ActiveProject?.NotifyExit();

			if (Loader.ProjectExists(projectName)) ActiveProject = LoadProject(projectName);
			else ActiveProject = CreateProject(projectName);

			ActiveProject.audioState = audioState;
			ActiveProject.LoadDevChipOrCreateNewIfDoesntExist(startupChipName);
			ActiveProject.StartSimulation();
			UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
		}

		static Project CreateProject(string projectName)
		{
			ProjectDescription initialDescription = new()
			{
				ProjectName = projectName,
				DLSVersion_LastSaved = DLSVersion.ToString(),
				DLSVersion_EarliestCompatible = EarliestCompatibleSaveString,
				CreationTime = DateTime.Now,
				StepsRanSinceCreated = 0, // Community-Edit port: project stats
				TimeSpentSinceCreated = new CustomStopwatch(),
				Prefs_ChipPinNamesDisplayMode = PreferencesMenu.DisplayMode_OnHover,
				Prefs_MainPinNamesDisplayMode = PreferencesMenu.DisplayMode_OnHover,
				Prefs_SimTargetStepsPerSecond = 1000,
				Prefs_SimStepsPerClockTick = 250,
				Prefs_SimPaused = false,
				AllCustomChipNames = Array.Empty<string>(),
				StarredList = BuiltinCollectionCreator.GetDefaultStarredList().ToList(),
				ChipCollections = new List<ChipCollection>(BuiltinCollectionCreator.CreateDefaultChipCollections())
			};

			Saver.SaveProjectDescription(initialDescription);
			return LoadProject(projectName);
		}

		public static void OpenSaveDataFolderInFileBrowser()
		{
			try
			{
				string path = SavePaths.AllData;

				if (!Directory.Exists(path)) throw new Exception("Path does not not exist: " + path);

				path = path.Replace("\\", "/");
				string url = "file://" + (path.StartsWith("/") ? path : "/" + path);
				Application.OpenURL(url);
			}
			catch (Exception e)
			{
				Debug.LogError("Error opening folder: " + e.Message);
			}
		}

		static Project LoadProject(string projectName) => Loader.LoadProject(projectName);

		static void HandleGlobalInput()
		{
			if (KeyboardShortcuts.OpenSaveDataFolderShortcutTriggered) OpenSaveDataFolderInFileBrowser();
		}

		public class Version
		{
			public readonly int Major;
			public readonly int Minor;
			public readonly int Patch;

			public Version(int major, int minor, int patch)
			{
				Major = major;
				Minor = minor;
				Patch = patch;
			}

			public int ToInt() => Major * 100000 + Minor * 1000 + Patch;

			public static Version Parse(string versionString)
			{
				int tagStart = versionString.IndexOf('-'); // ignore suffixes such as ForkSaveVersionTag
				if (tagStart >= 0) versionString = versionString.Substring(0, tagStart);
				string[] versionParts = versionString.Split('.');
				int major = int.Parse(versionParts[0]);
				int minor = int.Parse(versionParts[1]);
				int patch = int.Parse(versionParts[2]);
				return new Version(major, minor, patch);
			}

			public static bool TryParse(string versionString, out Version version)
			{
				try
				{
					version = Parse(versionString);
					return true;
				}
				catch
				{
					version = null;
					return false;
				}
			}

			public override string ToString() => $"{Major}.{Minor}.{Patch}";
		}
	}
}