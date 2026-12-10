using System;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.SaveSystem;
using DLS.Simulation;
using UnityEngine;

namespace DLS.Game
{
	public class DevChipInstance
	{
		public readonly List<IMoveable> Elements = new();
		public readonly List<WireInstance> Wires = new();
		readonly Dictionary<int, IMoveable> elementByID = new();

		public readonly UndoController UndoController;

		// Names of all the chips which contain this chip (either directly, or inside some other subchip)
		public readonly HashSet<string> AllParentChipNames = new(ChipDescription.NameComparer);

		public ChipDescription LastSavedDescription;
		public bool HasCustomLayout; // Community-Edit port (moving pins)
		DevPinInstance[] inputPins_cached = Array.Empty<DevPinInstance>();
		bool elementsModifiedSinceLastArrayUpdate;

		public SimChip SimChip;
		bool hasSimChip;

		public string ChipName => LastSavedDescription == null ? string.Empty : LastSavedDescription.Name;

		public DevChipInstance()
		{
			UndoController = new UndoController(this);
		}

		public void SetSimChip(SimChip simChip)
		{
			hasSimChip = true;
			SimChip = simChip;
		}

		public void RebuildSimulation()
		{
			ChipDescription desc = DescriptionCreator.CreateChipDescription(this);
			SimChip simChip = Simulator.BuildSimChip(desc, Project.ActiveProject.chipLibrary);
			SetSimChip(simChip);
		}


		public DevPinInstance[] GetInputPins()
		{
			if (elementsModifiedSinceLastArrayUpdate)
			{
				elementsModifiedSinceLastArrayUpdate = false;
				int count = 0;
				for (int i = 0; i < Elements.Count; i++)
				{
					if (Elements[i] is DevPinInstance p && p.IsInputPin) count++;
				}

				if (count == 0)
				{
					inputPins_cached = Array.Empty<DevPinInstance>();
				}
				else
				{
					DevPinInstance[] arr = new DevPinInstance[count];
					int w = 0;
					for (int i = 0; i < Elements.Count; i++)
					{
						if (Elements[i] is DevPinInstance p && p.IsInputPin) arr[w++] = p;
					}
					inputPins_cached = arr;
				}
			}

			return inputPins_cached;
		}

		public static (DevChipInstance devChip, bool anyElementFailedToLoad) LoadFromDescriptionTest(ChipDescription description, ChipLibrary library)
		{
			DevChipInstance instance = new();
			instance.LastSavedDescription = description;
			instance.HasCustomLayout = description.HasCustomLayout; // Community-Edit port (moving pins)

			// Set any null arrays to empty so don't have to check
			description.SubChips ??= Array.Empty<SubChipDescription>();
			description.InputPins ??= Array.Empty<PinDescription>();
			description.OutputPins ??= Array.Empty<PinDescription>();
			description.Wires ??= Array.Empty<WireDescription>();

			bool anyElementFailedToLoad = false;

			// Community-Edit port: a pure version difference also marks the chip as needing a resave,
			// so opening an outdated chip automatically re-stamps it (instead of relying on the user to save).
			if (!Main.DLSVersion.ToString().Equals(description.DLSVersion))
			{
				anyElementFailedToLoad = true;
			}

			// Load subchips
			foreach (SubChipDescription subChipDescription in description.SubChips)
			{
				if (library.TryGetChipDescription(subChipDescription.Name, out ChipDescription fullDescriptionOfSubchip))
				{
					SubChipInstance subChip = new(fullDescriptionOfSubchip, subChipDescription);
					instance.AddNewSubChip(subChip, true);
				}
				else anyElementFailedToLoad = true;
			}

			// Load dev pins
			for (int i = 0; i < description.InputPins.Length; i++)
			{
				PinDescription pinDescription = description.InputPins[i];
				instance.AddNewDevPin(new DevPinInstance(pinDescription, true), true);
			}

			for (int i = 0; i < description.OutputPins.Length; i++)
			{
				PinDescription pinDescription = description.OutputPins[i];
				instance.AddNewDevPin(new DevPinInstance(pinDescription, false), true);
			}

			// ---- Load wires ----
			// Wires can fail to load if associated pin was deleted from subchip. This means that wire indices stored in the save data might not line up with our loaded wires list.
			// So, keep track here of the wires with correct indices (with failed entries just being left as null)
			WireInstance[] loadedWiresWithOriginalIndices = new WireInstance[description.Wires.Length];

			for (int i = 0; i < description.Wires.Length; i++)
			{
				WireDescription wireDescription = description.Wires[i];
				(WireInstance loadedWire, bool failed) = TryLoadWireFromDescription(wireDescription, i, instance, loadedWiresWithOriginalIndices);

				if (!failed) instance.AddWire(loadedWire, true);

				loadedWiresWithOriginalIndices[i] = loadedWire;
				anyElementFailedToLoad |= failed;
			}

			instance.RegenerateParentChipNamesHash();

			return (instance, anyElementFailedToLoad);
		}

		public static (WireInstance loadedWire, bool failed) TryLoadWireFromDescription(WireDescription wireDescription, int wireIndex, DevChipInstance instance, IList<WireInstance> allWires)
		{
			bool failedToLoad = false;
			WireInstance loadedWire = null;
			WireInstance connectedWire = wireDescription.ConnectedWireIndex >= 0 ? allWires[wireDescription.ConnectedWireIndex] : null;

			instance.TryFindPin(wireDescription.SourcePinAddress, out PinInstance sourcePin);
			instance.TryFindPin(wireDescription.TargetPinAddress, out PinInstance targetPin);

			if (sourcePin != null && targetPin != null)
			{
				WireConnectionType connectionType = wireDescription.ConnectionType;

				if (connectionType is WireConnectionType.ToWireSource or WireConnectionType.ToWireTarget)
				{
					WireInstance wireConnectTarget = connectedWire;
					bool wireConnectTargetFailedToLoad = wireConnectTarget == null;

					if (!wireConnectTargetFailedToLoad)
					{
						// If wire connection target did load, double check that it connects to the same pin that this wire is expecting
						// (this should always be the case, but a bug in a previous version could cause save files to contain bad connection data)
						bool addressMismatch = false;
						addressMismatch |= connectionType is WireConnectionType.ToWireSource && !PinAddress.Equals(wireConnectTarget.SourcePin.Address, wireDescription.SourcePinAddress);
						addressMismatch |= connectionType is WireConnectionType.ToWireTarget && !PinAddress.Equals(wireConnectTarget.TargetPin_BusCorrected.Address, wireDescription.TargetPinAddress);
						wireConnectTargetFailedToLoad = addressMismatch;
					}

					// If wire is connected to another wire, but the other wire failed to load, then fallback to pin connection type 
					// (Load failure could be due to a pin could being deleted from a subchip, or the whole subchip being deleted from the library for example)
					if (wireConnectTargetFailedToLoad)
					{
						failedToLoad = true;
						connectionType = WireConnectionType.ToPins;
					}
				}

				WireInstance.ConnectionInfo sourceConnection = new()
				{
					pin = sourcePin,
					connectedWire = connectionType == WireConnectionType.ToWireSource ? connectedWire : null,
					wireConnectionSegmentIndex = wireDescription.ConnectedWireSegmentIndex
				};

				WireInstance.ConnectionInfo targetConnection = new()
				{
					pin = targetPin,
					connectedWire = connectionType == WireConnectionType.ToWireTarget ? connectedWire : null,
					wireConnectionSegmentIndex = wireDescription.ConnectedWireSegmentIndex
				};

				loadedWire = new WireInstance(sourceConnection, targetConnection, wireDescription.Points, wireIndex);
			}
			else
			{
				failedToLoad = true;
			}

			return (loadedWire, failedToLoad);
		}

		// Check if subchip can be added
		// The chip may not contain a copy of itself (either directly, or inside some other chip)
		public bool CanAddSubchip(string subchipName)
		{
			// Check if the chip we want to add is the chip itself
			if (ChipDescription.NameMatch(ChipName, subchipName)) return false;
			// Check if the chip we want to add contains this chip
			return !AllParentChipNames.Contains(subchipName);
		}

		public void DeleteSubchipsByName(string removeName)
		{
			List<SubChipInstance> subchipsToDelete = new();

			foreach (IMoveable element in Elements)
			{
				if (element is SubChipInstance subchip)
				{
					if (subchip.Description.NameMatch(removeName))
					{
						subchipsToDelete.Add(subchip);
					}
				}
			}

			foreach (SubChipInstance subchip in subchipsToDelete)
			{
				DeleteSubChip(subchip);
			}
		}

		public void NotifySaved(ChipDescription savedDescription)
		{
			LastSavedDescription = savedDescription;
			HasCustomLayout = savedDescription.HasCustomLayout; // Community-Edit port (moving pins): keep the live instance in sync so re-opening the customize menu restores the layout

			RegenerateParentChipNamesHash();
		}

		public void AddNewSubChip(SubChipInstance subChip, bool isLoading)
		{
			AddElement(subChip);
			if (!isLoading)
			{
				Simulator.AddSubChip(SimChip, subChip.Description, Project.ActiveProject.chipLibrary, subChip.ID, subChip.InternalData);
			}
		}

		public void AddNewDevPin(DevPinInstance pin, bool isLoadingFromFile)
		{
			AddElement(pin);
			if (!isLoadingFromFile)
			{
				Simulator.AddPin(SimChip, pin.ID, pin.IsInputPin, (byte)pin.BitCount);
			}
		}

		public void AddWire(WireInstance wire, bool isLoading, int insertIndex = -1)
		{
			bool insert = insertIndex != -1;
			if (insert) Wires.Insert(insertIndex, wire);
			else Wires.Add(wire);

			if (!isLoading)
			{
				Simulator.AddConnection(SimChip, wire.SourcePin.Address, wire.TargetPin.Address);
			}
		}

		void AddElement(IMoveable element)
		{
			Elements.Add(element);
			lock (elementByID) elementByID[element.ID] = element; // read concurrently by the sim thread (TryFindPin)
			elementsModifiedSinceLastArrayUpdate = true;
		}

		void RemoveElement(IMoveable element)
		{
			elementsModifiedSinceLastArrayUpdate = true;
			lock (elementByID) elementByID.Remove(element.ID);
			bool success = Elements.Remove(element);
			Debug.Assert(success, "Trying to delete element that was already deleted?");
		}


		public void DeleteDevPin(DevPinInstance devPin)
		{
			DeleteWiresAttachedToPin(devPin.Pin);
			RemoveElement(devPin);
			Simulator.RemovePin(SimChip, devPin.ID);
		}

		public void DeleteWire(WireInstance wireToDelete)
		{
			bool success = Wires.Remove(wireToDelete);
			if (!success) return; // Wire already deleted

			// Remove from simulation
			if (hasSimChip)
			{
				Simulator.RemoveConnection(SimChip, wireToDelete.SourcePin.Address, wireToDelete.TargetPin.Address);
			}

			// If deleting bus line, automatically delete all other connecting wires
			if (wireToDelete.IsBusWire)
			{
				SubChipInstance busSource = (SubChipInstance)wireToDelete.SourcePin.parent;
				DeleteWiresAttachedToPin(busSource.InputPins[0]);
				DeleteWiresAttachedToPin(busSource.OutputPins[0]);
			}
			// Otherwise connecting wires should connect directly to the pin where the deleted wire used to connect
			else
			{
				foreach (WireInstance other in Wires)
				{
					if (other.ConnectedWire == wireToDelete)
					{
						other.RemoveConnectionDependency();
						other.NotifyEndpointsMayHaveChanged();
					}
				}
			}
		}


		void DeleteWiresAttachedToPin(PinInstance pin)
		{
			for (int i = Wires.Count - 1; i >= 0; i--)
			{
				WireInstance wire = Wires[i];
				// Check if wire is connected to the deleted pin
				if (PinAddress.Equals(wire.SourcePin.Address, pin.Address) || PinAddress.Equals(wire.TargetPin.Address, pin.Address))
				{
					DeleteWire(wire);
				}
			}
		}


		public bool DeleteWiresAttachedToPinOfSubChip(int pinID)
		{
			bool anyDeleted = false;

			for (int i = Wires.Count - 1; i >= 0; i--)
			{
				WireInstance wire = Wires[i];
				bool sourceMatch = wire.SourcePin.parent is SubChipInstance && wire.SourcePin.Address.PinID == pinID;
				bool targetMatch = wire.TargetPin.parent is SubChipInstance && wire.TargetPin.Address.PinID == pinID;

				if (sourceMatch || targetMatch)
				{
					DeleteWire(wire);
					anyDeleted = true;
				}
			}

			return anyDeleted;
		}

		public void GetWiresAttachedToElement(int elementID, HashSet<WireInstance> set)
		{
			foreach (WireInstance wire in Wires)
			{
				bool sourceMatch = wire.SourcePin.Address.PinOwnerID == elementID;
				bool targetMatch = wire.TargetPin.Address.PinOwnerID == elementID;

				if (sourceMatch || targetMatch)
				{
					set.Add(wire);
				}
			}
		}

		public void DeleteWiresAttachedToElement(int elementID)
		{
			for (int i = Wires.Count - 1; i >= 0; i--)
			{
				WireInstance wire = Wires[i];
				bool sourceMatch = wire.SourcePin.Address.PinOwnerID == elementID;
				bool targetMatch = wire.TargetPin.Address.PinOwnerID == elementID;

				if (sourceMatch || targetMatch)
				{
					DeleteWire(wire);
				}
			}
		}


		public void DeleteSubChip(SubChipInstance subChip)
		{
			DeleteWiresAttachedToElement(subChip.ID);
			RemoveElement(subChip);

			if (hasSimChip) Simulator.RemoveSubChip(SimChip, subChip.ID);
		}

		// Delete subchip with given id (if it exists)
		public bool TryDeleteSubChipByID(int id)
		{
			if (elementByID.TryGetValue(id, out IMoveable element) && element is SubChipInstance subchip)
			{
				DeleteSubChip(subchip);
				return true;
			}

			return false;
		}

		// Delete devpin with given id (if it exists)
		public bool TryDeleteDevPinByID(int id)
		{
			if (elementByID.TryGetValue(id, out IMoveable element) && element is DevPinInstance devPin)
			{
				DeleteDevPin(devPin);
				return true;
			}

			return false;
		}

		public bool ContainsElementID(int id) => elementByID.ContainsKey(id);

		public bool TryGetElementByID(int id, out IMoveable element) => elementByID.TryGetValue(id, out element);

		public bool TryGetSubChipByID(int id, out SubChipInstance subchip)
		{
			if (elementByID.TryGetValue(id, out IMoveable element) && element is SubChipInstance found)
			{
				subchip = found;
				return true;
			}

			subchip = null;
			return false;
		}

		// Update the currently viewed chip from the state of the corresponding simChip.
		// Optionally don't set input pins since player controls these (at least when editing a chip, rather than viewing it)
		public void UpdateStateFromSim(SimChip simChip, bool updateInputPins)
		{
			try
			{
				// Synchronize flat compiled netlist values (incl. embedded displays & LUT view mode) into SimChip pins
				Simulator.SyncViewedChip(simChip);

				int elemCount = Elements.Count;
				for (int e = 0; e < elemCount; e++)
				{
					IMoveable element = Elements[e];
					if (element is DevPinInstance devPin)
					{
						if (devPin.IsInputPin && !updateInputPins) continue;

					if (!simChip.TryGetSimPinFromAddress(devPin.Pin.Address, out SimPin simPin)) continue;
					devPin.Pin.State = simPin.State;
					devPin.Pin.StateHi = simPin.StateHi; // Community-Edit fix: sync bits 16-31 (wide pins showed top bits disconnected)

						if (devPin.IsInputPin || simPin.latestSourceID == -1) continue;

						// Output pins get colour from whichever pin they last received a signal
						if (TryFindPinFromSimPinSource(simChip, simPin, out PinInstance colSource))
						{
							devPin.Pin.Colour = colSource.Colour;
						}
					}
					// -- Subchip --
					else if (element is SubChipInstance subChip)
					{
						bool isBusOrigin = ChipTypeHelper.IsBusOriginType(subChip.ChipType);
						PinInstance[] outPins = subChip.OutputPins;

						for (int o = 0; o < outPins.Length; o++)
						{
							PinInstance subChipOutputPin = outPins[o];
						if (!simChip.TryGetSimPinFromAddress(subChipOutputPin.Address, out SimPin simPin)) continue;
						subChipOutputPin.State = simPin.State;
						subChipOutputPin.StateHi = simPin.StateHi; // Community-Edit fix: sync bits 16-31 (wide pins showed top bits disconnected)

							// If is bus, copy colour from the input source
							if (isBusOrigin && simChip.TryGetSimPinFromAddress(subChip.InputPins[0].Address, out SimPin simInputPin))
							{
								if (simInputPin.latestSourceID != -1 && TryFindPinFromSimPinSource(simChip, simInputPin, out PinInstance colSource))
								{
									subChipOutputPin.Colour = colSource.Colour;
								}
							}
						}
					}
				}
			}
			catch (Exception e)
			{
				// Updating from sim thread so it's possible for some stuff to be out of sync if player is actively editing -- just ignore
				if (Application.isEditor)
				{
					Debug.Log("Ignoring exception when updating display from sim state: " + e.Message + "\nStack Trace: " + e.StackTrace);
				}
			}
		}

		bool TryFindPinFromSimPinSource(SimChip simChip, SimPin simPin, out PinInstance colSource)
		{
			PinAddress srcAddress = simPin.latestSourceParentChipID == simChip.ID
				? new PinAddress(simPin.latestSourceID, 0)
				: new PinAddress(simPin.latestSourceParentChipID, simPin.latestSourceID);

			return TryFindPin(srcAddress, out colSource);
		}

		public bool TryFindPin(PinAddress address, out PinInstance pinInstance)
		{
			// Called from the sim thread (UpdateStateFromSim) while the main thread may add/remove elements:
			// an unsynchronized Dictionary read during a resize can return garbage, so take the same lock as the writers.
			IMoveable element;
			bool found;
			lock (elementByID) found = elementByID.TryGetValue(address.PinOwnerID, out element);
			if (found)
			{
				if (element is SubChipInstance subchip)
				{
					PinInstance[] allPins = subchip.AllPins;
					for (int i = 0; i < allPins.Length; i++)
					{
						if (PinAddress.Equals(allPins[i].Address, address))
						{
							pinInstance = allPins[i];
							return true;
						}
					}
				}
				else if (element is DevPinInstance devPin)
				{
					if (PinAddress.Equals(devPin.Pin.Address, address))
					{
						pinInstance = devPin.Pin;
						return true;
					}
				}
			}

			pinInstance = null;
			return false;
		}

		public static bool TryFindPin(List<IMoveable> elements, PinAddress address, out PinInstance pinInstance)
		{
			foreach (IMoveable element in elements)
			{
				if (element.ID == address.PinOwnerID)
				{
					if (element is SubChipInstance subchip)
					{
						foreach (PinInstance pin in subchip.AllPins)
						{
							if (PinAddress.Equals(pin.Address, address))
							{
								pinInstance = pin;
								return true;
							}
						}
					}
					else if (element is DevPinInstance devPin)
					{
						if (PinAddress.Equals(devPin.Pin.Address, address))
						{
							pinInstance = devPin.Pin;
							return true;
						}
					}

					break;
				}
			}

			pinInstance = null;
			return false;
		}

		public void NotifyConnectedWiresPointsInserted(WireInstance wire, int insertIndex, float insertPointT, int numPoints)
		{
			foreach (WireInstance other in Wires)
			{
				if (other.ConnectedWire == wire)
				{
					other.NotifyParentWirePointsInserted(insertIndex, insertPointT, numPoints);
				}
			}
		}

		public IEnumerable<SubChipInstance> GetSubchips() => Elements.OfType<SubChipInstance>();

		public IEnumerable<DevPinInstance> GetOutputPins()
		{
			return Elements.OfType<DevPinInstance>().Where(p => !p.IsInputPin);
		}

		void RegenerateParentChipNamesHash()
		{
			AllParentChipNames.Clear();
			GetAllParentChipNames(LastSavedDescription.Name, Project.ActiveProject.chipLibrary, AllParentChipNames);
		}

		// Recursively get the names of all the chips which contain this chip (either directly, or inside of some other subchip)
		// (and add to the hashset)
		void GetAllParentChipNames(string name, ChipLibrary library, HashSet<string> hashset)
		{
			RecursivelyAddParents(name);

			void RecursivelyAddParents(string name)
			{
				ChipDescription[] directParents = library.GetDirectParentChips(name);
				foreach (ChipDescription parent in directParents)
				{
					if (hashset.Add(parent.Name))
					{
						RecursivelyAddParents(parent.Name);
					}
				}
			}
		}
	}
}