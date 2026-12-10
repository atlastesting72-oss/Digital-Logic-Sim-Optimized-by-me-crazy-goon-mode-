using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using DLS.Description;
using DLS.Graphics;
using DLS.SaveSystem;
using DLS.Simulation;
using Seb.Helpers;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace DLS.Game
{
	public class Project
	{
		public enum SaveMode
		{
			Normal,
			Rename,
			SaveAs
		}

		public static Project ActiveProject;
		public readonly ChipLibrary chipLibrary;

		public ChipInteractionController controller;
		public ProjectDescription description;

		// ---- Display state ----
		public bool ShowGrid => description.Prefs_GridDisplayMode == 1;
		public bool PinNameDisplayIsTabToggledOn;

		// ---- Chip view / edit state ----
		// At the bottom of the stack is the chip that currently is being edited. 
		// If chips are entered in view mode, they will be placed above on the stack.
		public readonly Stack<DevChipInstance> chipViewStack = new();

		SimChip ViewedSimChip => ViewedChip.SimChip;

		// The chip currently in view. This chip may be in view-only mode.
		public DevChipInstance ViewedChip => chipViewStack.Peek();
		public bool CanEditViewedChip => chipViewStack.Count == 1;
		public string ActiveDevChipName => ViewedChip.ChipName;

		public bool ChipHasBeenSavedBefore => ViewedChip.LastSavedDescription != null;

		// String representation of the viewed chips stack for display purposes
		public string viewedChipsString = string.Empty;

		// The chip currently being edited. (This is not necessarily the currently viewed chip)
		volatile DevChipInstance editModeChip;
		volatile DevChipInstance viewedChipSnapshot;
		volatile bool canEditViewedChipSnapshot = true;
		public AudioState audioState;

		// ---- Simulation settings and state ----
		static readonly bool debug_logSimTime = false;
		static readonly bool debug_runSimMainThread = false;
		public const float SimulationPerformanceTimeWindowSec = 1.5f;

		volatile bool simThreadActive;
		Thread simThread;
		public volatile bool advanceSingleSimStep;
		public volatile int simPausedSingleStepCounter;
		public volatile bool haltedByBreakpoint;
		volatile int mainThreadFrameCount;
		volatile DevPinInstance[] inputPins = Array.Empty<DevPinInstance>();
		public int targetTicksPerSecond => Mathf.Max(1, description.Prefs_SimTargetStepsPerSecond);
		public int stepsPerClockTransition => description.Prefs_SimStepsPerClockTick;
		public bool simPaused => description.Prefs_SimPaused;
		double simAvgTicksPerSecBacking;
		public double simAvgTicksPerSec
		{
			get => Volatile.Read(ref simAvgTicksPerSecBacking);
			private set => Volatile.Write(ref simAvgTicksPerSecBacking, value);
		}
		public SimChip rootSimChip => editModeChip?.SimChip;

		public Project(ProjectDescription description, ChipLibrary chipLibrary)
		{
			ActiveProject = this;
			this.description = description;
			this.chipLibrary = chipLibrary;
			SearchPopup.ClearRecentChips();
		}

		public void Update()
		{
			HandleProjectInput();

			if (UIDrawer.ActiveMenu is UIDrawer.MenuType.None or UIDrawer.MenuType.BottomBarMenuPopup)
			{
				controller.Update();
			}

			if (UIDrawer.ActiveMenu == UIDrawer.MenuType.None)
			{
				// Only queue ASCII keystrokes for KEYBOARD chips while simulation is running
				// (so Space single-stepping while paused doesn't inject spaces into the FIFO).
				Simulator.UpdateKeyboardInputFromMainThread(!simPaused);
			}

			if (!simPaused) haltedByBreakpoint = false;

			inputPins = editModeChip.GetInputPins();
			mainThreadFrameCount++;

			if (debug_runSimMainThread)
			{
				Debug_RunMainThreadSimStep();
			}
		}

		public void StartSimulation()
		{
			if (debug_runSimMainThread)
			{
				Debug.Log("Simulation will run on main thread");
				return;
			}

			simThreadActive = true;
			simThread = new(SimThread)
			{
				Priority = System.Threading.ThreadPriority.AboveNormal,
				Name = "DLS_SimThread",
				IsBackground = true
			};
			simThread.Start();
		}

		public void EnterViewMode(SubChipInstance subchip)
		{
			if (chipLibrary.TryGetChipDescription(subchip.Description.Name, out ChipDescription description))
			{
				SimChip simChipToView = ViewedChip.SimChip.GetSubChipFromID(subchip.ID);
				simChipToView.EnsureMaterialized();

				DevChipInstance viewChip = DevChipInstance.LoadFromDescriptionTest(description, chipLibrary).devChip;
				viewChip.SetSimChip(simChipToView);

				controller.CancelEverything();
				chipViewStack.Push(viewChip);
				canEditViewedChipSnapshot = chipViewStack.Count == 1;
				viewedChipSnapshot = viewChip;
				UpdateViewedChipsString();
			}
		}

		public void ReturnToPreviousViewedChip()
		{
			if (chipViewStack.Count > 1)
			{
				chipViewStack.Pop();
				canEditViewedChipSnapshot = chipViewStack.Count == 1;
				viewedChipSnapshot = chipViewStack.Peek();
				controller.CancelEverything();
				UpdateViewedChipsString();
			}
		}

		public bool AlwaysDrawDevPinNames => AlwaysDrawPinNames(description.Prefs_MainPinNamesDisplayMode);
		public bool AlwaysDrawSubChipPinNames => AlwaysDrawPinNames(description.Prefs_ChipPinNamesDisplayMode);

		bool AlwaysDrawPinNames(int prefIndex) => prefIndex == PreferencesMenu.DisplayMode_Always || (prefIndex == PreferencesMenu.DisplayMode_TabToggle && PinNameDisplayIsTabToggledOn);

		void HandleProjectInput()
		{
			if (UIDrawer.ActiveMenu is UIDrawer.MenuType.None)
			{
				// Step to next simulation frame when paused
				if (simPaused && KeyboardShortcuts.SimNextStepShortcutTriggered)
				{
					advanceSingleSimStep = true;
				}

				if (InputHelper.IsKeyDownThisFrame(KeyCode.Tab))
				{
					PinNameDisplayIsTabToggledOn = !PinNameDisplayIsTabToggledOn;
				}
			}


			PreferencesMenu.HandleKeyboardShortcuts();
		}

		void UpdateViewedChipsString()
		{
			string[] viewedChipNames = chipViewStack.Select(c => c.ChipName).SkipLast(1).Reverse().ToArray();
			viewedChipsString = "Viewing: " + string.Join(" > ", viewedChipNames);
		}


		public void SaveFromDescription(ChipDescription saveChipDescription, SaveMode saveMode = SaveMode.Normal)
		{
			// If this chip hasn't been saved before, it can't have been used anyway so no need to update anything
			// (same thing if saving a new version of it)
			if (ViewedChip.LastSavedDescription != null && saveMode != SaveMode.SaveAs)
			{
				UpdateAndSaveAffectedChips(ViewedChip.LastSavedDescription, saveChipDescription, false);
			}

			if (saveMode is SaveMode.Rename)
			{
				string nameOld = ViewedChip.LastSavedDescription.Name;
				Saver.DeleteChip(nameOld, description.ProjectName, false);
				Saver.SaveChip(saveChipDescription, description.ProjectName);
				chipLibrary.NotifyChipRenamed(saveChipDescription, nameOld);
				RenameStarred(saveChipDescription.Name, nameOld, false, false);
				EnsureChipRenamedInCollections(nameOld, saveChipDescription.Name);
				UpdateAndSaveProjectDescription();
			}
			else
			{
				Saver.SaveChip(saveChipDescription, description.ProjectName);

				chipLibrary.NotifyChipSaved(saveChipDescription);
				bool isNewChip = !ChipHasBeenSavedBefore || saveMode is SaveMode.SaveAs;

				// New chips are automatically starred
				if (isNewChip)
				{
					SetStarred(saveChipDescription.Name, true, false, false);
					UpdateAndSaveProjectDescription();
				}
			}

			// Notify the chip itself that it has been saved
			ViewedChip.NotifySaved(saveChipDescription);
			SearchPopup.AddRecentChip(saveChipDescription.Name);
			CameraController.NotifyChipNameChanged(saveChipDescription.Name);
		}

		public bool ActiveChipHasUnsavedChanges()
		{
			// If chip has no last saved description, then has unsaved changes if any elements have been placed inside it
			if (ViewedChip.LastSavedDescription == null)
			{
				return ViewedChip.Elements.Count > 0;
			}

			return Saver.HasUnsavedChanges(ViewedChip.LastSavedDescription, DescriptionCreator.CreateChipDescription(ViewedChip));
		}

		public void CreateBlankDevChip()
		{
			controller = new ChipInteractionController(this);
			DevChipInstance devChip = new();
			devChip.SetSimChip(new SimChip());
			SetNewActiveDevChip(devChip);
		}

		public void LoadDevChipOrCreateNewIfDoesntExist(string chipName)
		{
			if (chipLibrary.TryGetChipDescription(chipName, out ChipDescription description))
			{
				controller = new ChipInteractionController(this);

				(DevChipInstance devChip, bool anyElementFailedToLoad) = DevChipInstance.LoadFromDescriptionTest(description, chipLibrary);

				// If any element (subchip, wire) failed to load, then save the updated description right away so that we have the correct version
				if (anyElementFailedToLoad)
				{
					ChipDescription descNew = DescriptionCreator.CreateChipDescription(devChip);
					SetNewActiveDevChip(devChip); // needs to be set before saving
					SaveFromDescription(descNew);
				}

				SimChip simChip = Simulator.BuildSimChip(devChip.LastSavedDescription, chipLibrary);
				devChip.SetSimChip(simChip);
				SetNewActiveDevChip(devChip);
			}
			else
			{
				CreateBlankDevChip();
			}
		}

		void SetNewActiveDevChip(DevChipInstance devChip)
		{
			editModeChip = devChip;
			chipViewStack.Clear();
			chipViewStack.Push(devChip);
			canEditViewedChipSnapshot = true;
			viewedChipSnapshot = devChip;
			viewedChipsString = string.Empty;

			if (devChip.LastSavedDescription != null)
			{
				SearchPopup.AddRecentChip(devChip.LastSavedDescription.Name);
			}
		}

		// Key chip has been bound to a different key, so simulation must be updated
		// Community-Edit port: key chip bound to a Unity KeyCode (0 = "no key pressed")
		public void NotifyKeyChipBindingChanged(SubChipInstance keyChip, uint keyCode)
		{
			if (rootSimChip != null && rootSimChip.TryGetSubChipFromID(keyChip.ID, out SimChip simChip))
			{
				simChip.InternalState[0] = keyCode;
				Simulator.NotifyChipInternalStateChanged(simChip);
			}
			keyChip.SetKeyChipActivationKeyCode(keyCode);
		}

		// Community-Edit port: toggle/DIP-switch state changed (persisted through InternalData on save)
		public void NotifyToggleStateChanged(SimChip simChip)
		{
			if (ViewedChip != null && ViewedChip.TryGetSubChipByID(simChip.ID, out SubChipInstance instance))
			{
				instance.UpdateInternalData(simChip.InternalState);
			}
		}

		// Community-Edit port: CONSTANT-8 value edited via its menu
		public void NotifyConstantEdited(SubChipInstance constantChip, uint value)
		{
			constantChip.InternalData[0] = value & 0xFFu;
			if (rootSimChip != null && rootSimChip.TryGetSubChipFromID(constantChip.ID, out SimChip simChip))
			{
				simChip.UpdateInternalState(constantChip.InternalData);
				Simulator.NotifyChipInternalStateChanged(simChip);
			}
		}

		// Chip's pulse width has been changed, so simulation must be updated
		public void NotifyPulseWidthChanged(SubChipInstance chip, uint widthNew)
		{
			if (rootSimChip != null && rootSimChip.TryGetSubChipFromID(chip.ID, out SimChip simChip))
			{
				simChip.InternalState[0] = widthNew;
				Simulator.NotifyChipInternalStateChanged(simChip);
			}
			chip.InternalData[0] = widthNew;
		}

		// Resolve the live SimChip for a SubChipInstance inside the currently viewed chip (works in Edit & View mode)
		public bool TryGetViewedSubSimChip(int subChipID, out SimChip simChip)
		{
			SimChip parent = ViewedChip?.SimChip;
			if (parent != null && parent.TryGetSubChipFromID(subChipID, out simChip))
			{
				return true;
			}
			simChip = null;
			return false;
		}

		// Volatile RAM live contents were modified in the inspector; refresh output pin on next tick
		public void NotifyRamContentsEdited(SimChip ramSimChip)
		{
			if (ramSimChip != null)
			{
				Simulator.NotifyChipInternalStateChanged(ramSimChip);
			}
		}

		// Rom has been edited, so simulation must be updated
		public void NotifyRomContentsEdited(SubChipInstance romChip)
		{
			if (rootSimChip != null && rootSimChip.TryGetSubChipFromID(romChip.ID, out SimChip simChip))
			{
				lock (Simulator.LiveStateLock) // the sim thread reads/writes this state while stepping
				{
					if (romChip.ChipType == ChipType.EEPROM_256x16)
					{
						// Only the 256 data words: word [256] is the live clock-edge flag owned by the simulation.
						// Overwriting it with the (stale) saved value could fake a rising edge and trigger a write.
						uint[] live = simChip.InternalState;
						uint[] data = romChip.InternalData;
						int n = Math.Min(EepromDataWords, Math.Min(live.Length, data?.Length ?? 0));
						for (int i = 0; i < n; i++) live[i] = data[i];
					}
					else
					{
						simChip.UpdateInternalState(romChip.InternalData);
					}
				}
				Simulator.NotifyChipInternalStateChanged(simChip);
			}
		}

		const int EepromDataWords = 256;

		// EEPROM contents are written by the running circuit into the live SimChip state, which is a separate array
		// from SubChipInstance.InternalData. Pull the live data words back so the editor shows current contents.
		public void SyncEepromFromSim(SubChipInstance eepromChip)
		{
			if (eepromChip == null || eepromChip.InternalData == null) return;
			if (!TryGetViewedSubSimChip(eepromChip.ID, out SimChip simChip)) return;
			uint[] live = simChip.InternalState;
			int n = Math.Min(EepromDataWords, Math.Min(live.Length, eepromChip.InternalData.Length));
			lock (Simulator.LiveStateLock) // consistent snapshot (not mid-write by the circuit)
			{
				for (int i = 0; i < n; i++) eepromChip.InternalData[i] = live[i];
			}
		}

		public void NotifyLEDColourChanged(SubChipInstance ledChip, uint colIndex)
		{
			if (rootSimChip != null && rootSimChip.TryGetSubChipFromID(ledChip.ID, out SimChip simChip))
			{
				simChip.InternalState[0] = colIndex;
			}
			ledChip.InternalData[0] = colIndex;
		}

		public void DeleteChip(string chipToDeleteName)
		{
			// If the current chip only contains the deleted chip directly as a subchip, it will be removed from the sim and everything is fine.
			// However, if it is contained indirectly somewhere within one of the chip's subchips (or their subchips, etc), then it's a bit tricky (and
			// potentially expensive for large chips) to hunt down all references within the simulation and remove them. So, for now at least, simply
			// restart the simulation in this case (this is not ideal though, since state of latches etc will be lost)
			bool simReloadRequired = ChipContainsSubchipIndirectly(ViewedChip, chipToDeleteName);

			if (ChipContainsSubChipDirectly(ViewedChip, chipToDeleteName))
			{
				// if deleted chip is a subchip of the current chip, clear undo history as it may now be invalid
				// (Todo: maybe handle more gracefully...)
				ViewedChip.UndoController.Clear();
			}


			UpdateAndSaveAffectedChips(chipLibrary.GetChipDescription(chipToDeleteName), null, true);

			// Delete chip save file, remove from library, and update project description
			Saver.DeleteChip(chipToDeleteName, description.ProjectName);
			chipLibrary.RemoveChip(chipToDeleteName);
			SetStarred(chipToDeleteName, false, false, false); // ensure removed from starred list
			EnsureChipRemovedFromCollections(chipToDeleteName);
			UpdateAndSaveProjectDescription();


			// If has deleted the chip that's currently being edited, then open a blank chip
			if (ChipDescription.NameMatch(ViewedChip.ChipName, chipToDeleteName))
			{
				CreateBlankDevChip();
			}
			else
			{
				// Remove any instances of the deleted chip from the active chip
				ViewedChip.DeleteSubchipsByName(chipToDeleteName);
				if (simReloadRequired)
				{
					ViewedChip.RebuildSimulation();
				}
			}
		}

		// Test if chip's subchips (or any of their subchips, etc...) contain the target subchip
		bool ChipContainsSubchipIndirectly(DevChipInstance devChip, string targetSubchip)
		{
			HashSet<string> visited = new(ChipDescription.NameComparer);

			foreach (IMoveable element in devChip.Elements)
			{
				if (element is SubChipInstance subchip && visited.Add(subchip.Description.Name))
				{
					if (ChipContainsSubchipDirectlyOrIndirectly(chipLibrary.GetChipDescription(subchip.Description.Name), targetSubchip))
					{
						return true;
					}
				}
			}

			return false;
		}

		// Test if chip (or any of its subchips, or the subchips' subchips, etc...) contain the target subchip
		bool ChipContainsSubchipDirectlyOrIndirectly(ChipDescription descRoot, string targetSubchip)
		{
			HashSet<string> visited = new(ChipDescription.NameComparer);
			bool found = false;
			SearchRecursive(descRoot);
			return found;

			void SearchRecursive(ChipDescription desc)
			{
				foreach (SubChipDescription sub in desc.SubChips)
				{
					if (found || ChipDescription.NameMatch(sub.Name, targetSubchip))
					{
						found = true;
						return;
					}

					ChipDescription subDescFull = chipLibrary.GetChipDescription(sub.Name);
					if (visited.Add(subDescFull.Name)) // Hasn't visited before
					{
						SearchRecursive(subDescFull);
					}
				}
			}
		}

		bool ChipContainsSubChipDirectly(DevChipInstance chip, string targetName)
		{
			foreach (IMoveable element in chip.Elements)
			{
				if (element is SubChipInstance s && ChipDescription.NameMatch(s.Description.Name, targetName))
				{
					return true;
				}
			}

			return false;
		}

		// Must be called prior to library being updated with the change
		// If deleting, new description can be left null
		void UpdateAndSaveAffectedChips(ChipDescription root_desc, ChipDescription root_descNew, bool willDelete)
		{
			// There a few ways in which chips other than the one currently being edited can be affected, and require resaving:
			// -- A chip is deleted from the library -> all chips that contain the deleted chip must be resaved with that chip and its connections removed
			// -- A chip is renamed -> all chips containing the renamed chip must be resaved with the new name applied
			// -- A chip is saved after removing an input/output pin -> all chips contained the edited chip must be resaved with affected connections removed


			bool willRename = !willDelete && !ChipDescription.NameMatch(root_desc.Name, root_descNew.Name);

			HashSet<int> newDesc_AllDevPinIDs = null;
			bool anyPinRemoved = false;
			if (!willDelete)
			{
				newDesc_AllDevPinIDs = new HashSet<int>(root_descNew.InputPins.Length + root_descNew.OutputPins.Length);
				foreach (PinDescription p in root_descNew.InputPins) newDesc_AllDevPinIDs.Add(p.ID);
				foreach (PinDescription p in root_descNew.OutputPins) newDesc_AllDevPinIDs.Add(p.ID);

				foreach (PinDescription p in root_desc.InputPins)
				{
					if (!newDesc_AllDevPinIDs.Contains(p.ID)) { anyPinRemoved = true; break; }
				}
				if (!anyPinRemoved)
				{
					foreach (PinDescription p in root_desc.OutputPins)
					{
						if (!newDesc_AllDevPinIDs.Contains(p.ID)) { anyPinRemoved = true; break; }
					}
				}

				// Fast path: saving internal edits without renaming or removing pins cannot break any parent chip
				if (!willRename && !anyPinRemoved) return;
			}

			ChipDescription[] affectedChips = chipLibrary.GetDirectParentChips(root_desc.Name);

			foreach (ChipDescription desc in affectedChips)
			{
				bool anyChanges = willDelete | willRename;


				(DevChipInstance devChip, bool anyElementFailedToLoad) = DevChipInstance.LoadFromDescriptionTest(desc, chipLibrary);

				anyChanges |= anyElementFailedToLoad;

				if (willDelete)
				{
					devChip.DeleteSubchipsByName(root_desc.Name);
				}
				else
				{
					// Detect deleted dev pins, and remove any connections to the corresponding subchip pins in the affected chip
					foreach (PinDescription p in root_desc.InputPins)
					{
						if (!newDesc_AllDevPinIDs.Contains(p.ID)) anyChanges |= devChip.DeleteWiresAttachedToPinOfSubChip(p.ID);
					}

					foreach (PinDescription p in root_desc.OutputPins)
					{
						if (!newDesc_AllDevPinIDs.Contains(p.ID)) anyChanges |= devChip.DeleteWiresAttachedToPinOfSubChip(p.ID);
					}
				}

				if (anyChanges)
				{
					ChipDescription updatedDesc = DescriptionCreator.CreateChipDescription(devChip);

					if (willRename)
					{
						for (int i = 0; i < updatedDesc.SubChips.Length; i++)
						{
							if (ChipDescription.NameMatch(updatedDesc.SubChips[i].Name, root_desc.Name))
							{
								updatedDesc.SubChips[i].Name = root_descNew.Name;
							}
						}
					}

					Saver.SaveChip(updatedDesc, this.description.ProjectName);
					chipLibrary.NotifyChipSaved(updatedDesc);
				}
			}
		}


		public void ToggleGridDisplay()
		{
			description.Prefs_GridDisplayMode = 1 - description.Prefs_GridDisplayMode;
		}

		public bool ShouldSnapToGrid => KeyboardShortcuts.SnapModeHeld || (description.Prefs_Snapping == 1 && ShowGrid) || description.Prefs_Snapping == 2;
		public bool ForceStraightWires => KeyboardShortcuts.StraightLineModeHeld || (description.Prefs_StraightWires == 1 && ShowGrid) || description.Prefs_StraightWires == 2;

		public void NotifyExit()
		{
			simThreadActive = false;
			// Wait (bounded) for the sim thread to leave its loop: Simulator state is static, so the next project's
			// sim thread must not start while this one is still mid-batch on the shared compiled netlist.
			Thread t = simThread;
			simThread = null;
			if (t != null && t != Thread.CurrentThread && t.IsAlive)
			{
				t.Join(500);
			}
		}

		void SimThread()
		{
			const int performanceTimeWindowMs = (int)(SimulationPerformanceTimeWindowSec * 1000);
			const int bucketCount = 64;
			const int bucketMask = bucketCount - 1;
			const long bucketWidthMs = 25; // 64 * 25 ms = 1600 ms >= 1500 ms window (O(1), zero GC!)

			long[] bucketTicks = new long[bucketCount];
			long[] bucketId = new long[bucketCount];
			for (int i = 0; i < bucketCount; i++) bucketId[i] = -1;
			long windowTickSum = 0;
			long oldestActiveBucket = 0;
			long lastBucketSeen = -1;

			int simLastMainThreadSyncFrame = -1;
			SimChip lastSteppedRootChip = null;
			double tickAccumulator = 0;
			double invFreqSec = 1.0 / Stopwatch.Frequency;
			double invFreqMs = 1000.0 / Stopwatch.Frequency;
			long maxBatchDurationTicks = Math.Max(1L, Stopwatch.Frequency / 400L); // ~2.5 ms wall-clock slice

			Stopwatch stopwatchTotal = Stopwatch.StartNew();
			long lastStepTimestamp = Stopwatch.GetTimestamp();
			long lastPerfUpdateMs = 0;

			while (simThreadActive)
			{
				bool modifiedThisIter = Simulator.ApplyModifications();
				SimChip simChip = rootSimChip;
				AudioState curAudio = audioState;
				bool needsImmediateCompileSync = (modifiedThisIter || simChip != lastSteppedRootChip)
					&& simChip != null && curAudio != null && !simPaused;

				// Compile newly opened/edited chips and settle their first tick BEFORE syncing UI pins,
				// avoiding a blank dead frame right after placing a chip or wiring a connection.
				if (needsImmediateCompileSync)
				{
					if (!stopwatchTotal.IsRunning) stopwatchTotal.Start();
					Simulator.stepsPerClockTransition = stepsPerClockTransition;
					// Settle at the current frame instead of running a full step: the edit must not advance time
					// (otherwise every placed wire/chip ticked the clock once, on top of the configured rate)
					Simulator.SettleAfterEdit(simChip, inputPins, curAudio.simAudio);
					lastSteppedRootChip = simChip;
					if (Simulator.ConsumeHaltRequest())
					{
						description.Prefs_SimPaused = true;
						haltedByBreakpoint = true;
						tickAccumulator = 0;
					}
					simLastMainThreadSyncFrame = -1; // force immediate UpdateStateFromSim below
				}

				// ---- A new frame has been reached on main thread ----
				int curMainFrame = mainThreadFrameCount;
				if (curMainFrame != simLastMainThreadSyncFrame)
				{
					simLastMainThreadSyncFrame = curMainFrame;
					DevChipInstance viewChip = viewedChipSnapshot;
					SimChip viewSim = viewChip?.SimChip;
					if (viewChip != null && viewSim != null)
					{
						// Update graphical state even when paused so subchips populate when entered in view mode
						viewChip.UpdateStateFromSim(viewSim, !canEditViewedChipSnapshot);
					}

					if (debug_logSimTime)
					{
						double elapsedMs = stopwatchTotal.ElapsedTicks * invFreqMs;
						long frame = Simulator.simulationFrame;
						if (frame > 0) Debug.Log($"Avg sim step time: {elapsedMs / frame} ms NumSteps: {frame} secs: {elapsedMs / 1000.0:0.00}");
					}
				}

				// If sim is paused, sleep a bit and check again; also handle advancing a single step
				bool doSingleStep = advanceSingleSimStep;
				if (simPaused && !doSingleStep)
				{
					Simulator.UpdateInPausedState();
					stopwatchTotal.Stop();
					tickAccumulator = 0;
					lastStepTimestamp = Stopwatch.GetTimestamp();
					Thread.Sleep(10);
					continue;
				}

				if (simChip == null || curAudio == null)
				{
					Thread.Sleep(1);
					lastStepTimestamp = Stopwatch.GetTimestamp();
					continue;
				}

				if (!stopwatchTotal.IsRunning)
				{
					stopwatchTotal.Start();
					lastStepTimestamp = Stopwatch.GetTimestamp();
				}

				Simulator.stepsPerClockTransition = stepsPerClockTransition;
				DevPinInstance[] curInputs = inputPins;
				int ticksExecuted = 0; // the post-edit settle does not advance simulated time

				if (doSingleStep)
				{
					simPausedSingleStepCounter++;
					advanceSingleSimStep = false;
					tickAccumulator = 0;
					Simulator.RunSimulationStep(simChip, curInputs, curAudio.simAudio);
					lastSteppedRootChip = simChip;
					ticksExecuted += 1;
					if (Simulator.ConsumeHaltRequest())
					{
						description.Prefs_SimPaused = true;
						haltedByBreakpoint = true;
						simLastMainThreadSyncFrame = -1;
					}
					lastStepTimestamp = Stopwatch.GetTimestamp();
				}
				else if (!needsImmediateCompileSync)
				{
					simPausedSingleStepCounter = 0;
					int target = targetTicksPerSecond;
					long now = Stopwatch.GetTimestamp();
					double dtSec = (now - lastStepTimestamp) * invFreqSec;
					lastStepTimestamp = now;

					if (dtSec > 0.1) dtSec = 0.1; // prevent huge spikes after OS sleep / debugger pause
					tickAccumulator += dtSec * target;

					// Cap debt so UI sync stays responsive when circuit cannot keep up with requested target
					double maxDebt = Math.Max(16.0, target * 0.05);
					if (tickAccumulator > maxDebt) tickAccumulator = maxDebt;

					int desiredBatch = (int)tickAccumulator;
					if (desiredBatch < 1)
					{
						// Hybrid wait: Sleep for >2.5ms, Yield for >0.25ms, short SpinWait for sub-quarter-ms precision
						double waitMs = (1.0 - tickAccumulator) * (1000.0 / target);
						if (waitMs > 2.5) Thread.Sleep(1);
						else if (waitMs > 0.25) Thread.Yield();
						else Thread.SpinWait(16);
						continue;
					}

					// Bound each batch both by count (<= 65536) and by ~2.5 ms wall-clock deadline so heavy active
					// circuits stay responsive to UI sync, pin clicks, keys, and live edits at any target speed.
					int maxBatch = target <= 500 ? 1 : Math.Min(65536, Math.Max(4, target / 400));
					if (desiredBatch > maxBatch) desiredBatch = maxBatch;

					long deadline = desiredBatch > 16 ? now + maxBatchDurationTicks : 0L;
					int batchRan = Simulator.RunSimulationBatch(simChip, curInputs, curAudio.simAudio, desiredBatch, deadline);
					lastSteppedRootChip = simChip;
					ticksExecuted += batchRan;
					tickAccumulator -= batchRan;
					if (Simulator.ConsumeHaltRequest())
					{
						description.Prefs_SimPaused = true;
						haltedByBreakpoint = true;
						tickAccumulator = 0;
						simLastMainThreadSyncFrame = -1;
					}
					else if (batchRan < desiredBatch && tickAccumulator > maxBatch)
					{
						tickAccumulator = maxBatch;
					}
				}

				// ---- O(1) zero-allocation ring-buffer throughput counter ----
				long elapsedMsTotal = stopwatchTotal.ElapsedMilliseconds;
				long curBucket = elapsedMsTotal / bucketWidthMs;

				if (curBucket != lastBucketSeen)
				{
					if (lastBucketSeen >= 0 && curBucket - lastBucketSeen >= bucketCount)
					{
						Array.Clear(bucketTicks, 0, bucketCount);
						for (int i = 0; i < bucketCount; i++) bucketId[i] = -1;
						windowTickSum = 0;
						oldestActiveBucket = curBucket;
					}
					else
					{
						int slot = (int)(curBucket & bucketMask);
						if (bucketId[slot] != curBucket)
						{
							if (bucketId[slot] >= 0) windowTickSum -= bucketTicks[slot];
							bucketTicks[slot] = 0;
							bucketId[slot] = curBucket;
						}
					}
					lastBucketSeen = curBucket;
				}

				int curSlot = (int)(curBucket & bucketMask);
				bucketTicks[curSlot] += ticksExecuted;
				windowTickSum += ticksExecuted;

				// Expire stale buckets and publish simAvgTicksPerSec at ~20 Hz
				if (elapsedMsTotal - lastPerfUpdateMs >= 50 || doSingleStep)
				{
					lastPerfUpdateMs = elapsedMsTotal;
					long minBucket = (elapsedMsTotal - performanceTimeWindowMs) / bucketWidthMs;
					while (oldestActiveBucket < minBucket)
					{
						int s = (int)(oldestActiveBucket & bucketMask);
						if (bucketId[s] == oldestActiveBucket)
						{
							windowTickSum -= bucketTicks[s];
							bucketTicks[s] = 0;
							bucketId[s] = -1;
						}
						oldestActiveBucket++;
					}

					long windowStartMs = oldestActiveBucket * bucketWidthMs;
					double activeWindowMs = elapsedMsTotal - windowStartMs;
					if (activeWindowMs > 0)
					{
						simAvgTicksPerSec = windowTickSum / activeWindowMs * 1000.0;
					}
				}
			}
		}

		void Debug_RunMainThreadSimStep()
		{
			Simulator.stepsPerClockTransition = stepsPerClockTransition;
			Simulator.ApplyModifications();
			Simulator.RunSimulationStep(rootSimChip, inputPins, audioState.simAudio);
			ViewedChip.UpdateStateFromSim(ViewedSimChip, !CanEditViewedChip);
		}

		public void UpdateAndSaveProjectDescription()
		{
			ProjectDescription newDesc = description;
			newDesc.AllCustomChipNames = chipLibrary.GetAllCustomChipNames();
			UpdateAndSaveProjectDescription(newDesc);
		}

		public void UpdateAndSaveProjectDescription(ProjectDescription editedProjectDesc)
		{
			description = editedProjectDesc;
			SaveCurrentProjectDescription();
		}

		// ---- Special chip maker (Community-Edit port): runtime creation of var-width pins/buses + merge/split pairs ----

		public void AddNewPinSize(int pinSize)
		{
			// Same rule as the loader (CreateVarBuiltins): anything else would vanish on reload
			if (!BuiltinChipCreator.IsValidVarBitWidth(pinSize)) return;
			description.CustomPinBitCounts ??= new List<int>();
			if (description.CustomPinBitCounts.Contains(pinSize)) return;
			description.CustomPinBitCounts.Add(pinSize);

			ChipDescription inPin = BuiltinChipCreator.CreateVarInOutPin(ChipType.In_VarBit, pinSize);
			ChipDescription outPin = BuiltinChipCreator.CreateVarInOutPin(ChipType.Out_VarBit, pinSize);
			ChipDescription bus = BuiltinChipCreator.CreateVarBus(pinSize);
			ChipDescription busTerminus = BuiltinChipCreator.CreateVarBusTerminus(pinSize);
			chipLibrary.NotifyChipSaved(inPin);
			chipLibrary.NotifyChipSaved(outPin);
			chipLibrary.NotifyChipSaved(bus);
			chipLibrary.NotifyChipSaved(busTerminus, true);

			if (description.ChipCollections != null)
			{
				ChipCollection inOut = description.ChipCollections.FirstOrDefault(c => c.Name == "IN/OUT");
				if (inOut != null)
				{
					inOut.Chips.Add(inPin.Name);
					inOut.Chips.Add(outPin.Name);
				}
				ChipCollection busCol = description.ChipCollections.FirstOrDefault(c => c.Name == "BUS");
				if (busCol != null) busCol.Chips.Add(bus.Name);
			}
		}

		public void AddNewMergeSplit(int a, int b)
		{
			SplitMergePair pair = new(Math.Max(a, b), Math.Min(a, b));
			if (pair.Big <= pair.Small || pair.Small < 1 || pair.Big % pair.Small != 0) return;
			if (!BuiltinChipCreator.IsValidVarBitWidth(pair.Big)) return; // loader rule (CreateVarBuiltins)
			description.SplitMergePairs ??= new List<SplitMergePair>();
			if (description.SplitMergePairs.Any(p => (p.Big == pair.Big && p.Small == pair.Small) || (p.Big == pair.Small && p.Small == pair.Big))) return;
			description.SplitMergePairs.Add(pair);

			ChipDescription mergeChip = BuiltinChipCreator.CreateVarMerge(pair.Small, pair.Big);
			ChipDescription splitChip = BuiltinChipCreator.CreateVarSplit(pair.Big, pair.Small);
			chipLibrary.NotifyChipSaved(mergeChip);
			chipLibrary.NotifyChipSaved(splitChip);

			if (description.ChipCollections != null)
			{
				ChipCollection mergeSplit = description.ChipCollections.FirstOrDefault(c => c.Name == "MERGE/SPLIT");
				if (mergeSplit != null)
				{
					mergeSplit.Chips.Add(mergeChip.Name);
					mergeSplit.Chips.Add(splitChip.Name);
				}
			}
		}

		public void SaveCurrentProjectDescription()
		{
			Saver.SaveProjectDescription(description);
		}

		public void RenameCollection(int collectionIndex, string nameNew, bool autoSave = true)
		{
			ChipCollection collection = description.ChipCollections[collectionIndex];
			RenameStarred(nameNew, collection.Name, true, false);
			collection.Name = nameNew;
			collection.UpdateDisplayStrings();

			if (autoSave) SaveCurrentProjectDescription();
		}

		// Rename starred chip/collection (if is starred)
		public void RenameStarred(string nameNew, string nameOld, bool isCollection, bool autoSave = true)
		{
			List<StarredItem> starred = description.StarredList;
			bool modified = false;
			for (int i = 0; i < starred.Count; i++)
			{
				if (starred[i].IsCollection == isCollection && ChipDescription.NameMatch(starred[i].Name, nameOld))
				{
					starred[i] = new StarredItem(nameNew, isCollection);
					modified = true;
					break;
				}
			}

			if (autoSave && modified) SaveCurrentProjectDescription();
		}

		public void SetStarred(string chipName, bool star, bool isCollection, bool autoSave = true)
		{
			List<StarredItem> starred = description.StarredList;
			bool alreadyStarred = false;
			bool modified = false;

			for (int i = 0; i < starred.Count; i++)
			{
				if (starred[i].IsCollection == isCollection && ChipDescription.NameMatch(chipName, starred[i].Name))
				{
					if (!star)
					{
						modified = true;
						starred.RemoveAt(i);
					}

					alreadyStarred = true;
					break;
				}
			}

			if (star && !alreadyStarred)
			{
				modified = true;
				starred.Add(new StarredItem(chipName, isCollection));
			}

			if (autoSave && modified) SaveCurrentProjectDescription();
		}

		void EnsureChipRenamedInCollections(string chipNameOld, string chipNameNew)
		{
			foreach (ChipCollection collection in description.ChipCollections)
			{
				for (int i = 0; i < collection.Chips.Count; i++)
				{
					if (ChipDescription.NameMatch(collection.Chips[i], chipNameOld))
					{
						collection.Chips[i] = chipNameNew;
						return;
					}
				}
			}
		}

		void EnsureChipRemovedFromCollections(string chipNameToRemove)
		{
			foreach (ChipCollection collection in description.ChipCollections)
			{
				for (int i = 0; i < collection.Chips.Count; i++)
				{
					if (ChipDescription.NameMatch(collection.Chips[i], chipNameToRemove))
					{
						collection.Chips.RemoveAt(i);
						return;
					}
				}
			}
		}
	}
}