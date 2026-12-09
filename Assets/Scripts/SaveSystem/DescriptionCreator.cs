using System;
using System.Collections.Generic;
using DLS.Description;
using DLS.Game;
using UnityEngine;
using Random = System.Random;

namespace DLS.SaveSystem
{
	public static class DescriptionCreator
	{
		static readonly Random SharedRng = new();
		static readonly Comparison<DevPinInstance> PinOrderComparison = ComparePins;

		static int ComparePins(DevPinInstance a, DevPinInstance b)
		{
			int cmp = b.Position.y.CompareTo(a.Position.y);
			return cmp != 0 ? cmp : a.Position.x.CompareTo(b.Position.x);
		}

		public static ChipDescription CreateChipDescription(DevChipInstance chip)
		{
			// Get previously saved customizations such as name and colour (if exist)
			ChipDescription descOld = chip.LastSavedDescription;
			bool hasSavedDesc = descOld != null;
			Vector2 size = hasSavedDesc ? descOld.Size : Vector2.zero;
			Color col = hasSavedDesc ? descOld.Colour : RandomInitialChipColour();
			string name = hasSavedDesc ? descOld.Name : string.Empty;
			DisplayDescription[] displays = hasSavedDesc ? descOld.Displays : null;

			// Single pass over Elements to separate input pins, output pins, and subchips (zero LINQ)
			List<IMoveable> elements = chip.Elements;
			int elemCount = elements.Count;
			List<DevPinInstance> inPinList = new();
			List<DevPinInstance> outPinList = new();
			List<SubChipInstance> subChipList = new();

			for (int i = 0; i < elemCount; i++)
			{
				IMoveable el = elements[i];
				if (el is DevPinInstance dp)
				{
					if (dp.IsInputPin) inPinList.Add(dp);
					else outPinList.Add(dp);
				}
				else if (el is SubChipInstance sc)
				{
					subChipList.Add(sc);
				}
			}

			inPinList.Sort(PinOrderComparison);
			outPinList.Sort(PinOrderComparison);

			PinDescription[] inputPins = inPinList.Count == 0 ? Array.Empty<PinDescription>() : new PinDescription[inPinList.Count];
			for (int i = 0; i < inPinList.Count; i++) inputPins[i] = CreatePinDescription(inPinList[i]);

			PinDescription[] outputPins = outPinList.Count == 0 ? Array.Empty<PinDescription>() : new PinDescription[outPinList.Count];
			for (int i = 0; i < outPinList.Count; i++) outputPins[i] = CreatePinDescription(outPinList[i]);

			SubChipDescription[] subchips = subChipList.Count == 0 ? Array.Empty<SubChipDescription>() : new SubChipDescription[subChipList.Count];
			for (int i = 0; i < subChipList.Count; i++) subchips[i] = CreateSubChipDescription(subChipList[i]);

			Vector2 minChipsSize = SubChipInstance.CalculateMinChipSize(inputPins, outputPins, name);
			size = Vector2.Max(minChipsSize, size);

			UpdateWireIndicesForDescriptionCreation(chip);

			List<WireInstance> chipWires = chip.Wires;
			WireDescription[] wires = chipWires.Count == 0 ? Array.Empty<WireDescription>() : new WireDescription[chipWires.Count];
			for (int i = 0; i < chipWires.Count; i++) wires[i] = CreateWireDescription(chipWires[i]);

			return new ChipDescription
			{
				DLSVersion = Main.DLSVersion.ToString(),
				Name = name,
				NameLocation = hasSavedDesc ? descOld.NameLocation : NameDisplayLocation.Centre,
				Size = size,
				Colour = col,

				SubChips = subchips,
				InputPins = inputPins,
				OutputPins = outputPins,
				Wires = wires,
				Displays = displays,
				ChipType = ChipType.Custom,
				HasCustomLayout = hasSavedDesc && descOld.HasCustomLayout // Community-Edit port (moving pins); customize-menu confirm sets it true
			};
		}

		public static SubChipDescription CreateSubChipDescription(SubChipInstance subChip)
		{
			OutputPinColourInfo[] outColInfo = null;
			if (!subChip.IsBus)
			{
				PinInstance[] outPins = subChip.OutputPins;
				outColInfo = outPins.Length == 0 ? Array.Empty<OutputPinColourInfo>() : new OutputPinColourInfo[outPins.Length];
				for (int i = 0; i < outPins.Length; i++)
				{
					outColInfo[i] = new OutputPinColourInfo(outPins[i].Colour, outPins[i].Address.PinID);
				}
			}

			uint[] internalDataCopy;
			if (ChipTypeHelper.IsByteRomType(subChip.ChipType))
			{
				internalDataCopy = TrimTrailingZeroWords(subChip.InternalData);
			}
			else
			{
				internalDataCopy = (uint[])subChip.InternalData?.Clone();
			}

			return new SubChipDescription
			(
				subChip.Description.Name,
				subChip.ID,
				subChip.Label,
				subChip.Position,
				outColInfo,
				internalDataCopy
			);
		}

		// Trim trailing zero uint words from large byte ROMs so empty/sparse ROMs save compactly in JSON.
		public static uint[] TrimTrailingZeroWords(uint[] data)
		{
			if (data == null || data.Length == 0) return Array.Empty<uint>();
			int lastNonZero = data.Length - 1;
			while (lastNonZero >= 0 && data[lastNonZero] == 0u) lastNonZero--;
			if (lastNonZero < 0) return Array.Empty<uint>();
			uint[] trimmed = new uint[lastNonZero + 1];
			Array.Copy(data, trimmed, trimmed.Length);
			return trimmed;
		}

		public static SubChipDescription CreateBuiltinSubChipDescriptionForPlacement(ChipType type, string name, int id, Vector2 position)
		{
			return new SubChipDescription
			(
				name,
				id,
				string.Empty,
				position,
				Array.Empty<OutputPinColourInfo>(),
				CreateDefaultInstanceData(type)
			);
		}

		public static uint[] CreateDefaultInstanceData(ChipType type)
		{
			return type switch
			{
				ChipType.Rom_256x16 => new uint[256], // ROM contents (256 x 16-bit)
				ChipType.Rom_4Kx8 => new uint[1024], // Packed ROM contents (4096 bytes, 4 bytes/uint)
				ChipType.Rom_64Kx8 => new uint[16384], // Packed ROM contents (65536 bytes, 4 bytes/uint)
				ChipType.Key => new uint[] { 'K' }, // Key binding
				ChipType.Pulse => new uint[] { 50, 0, 0 }, // Pulse width, ticks remaining, input state old
				ChipType.DisplayLED => new uint[] { 0 }, // LED colour
				ChipType.Button => new uint[] { 0 }, // Button colour index
				ChipType.Toggle => new uint[] { 0 }, // Toggle default state
				ChipType.Const_8Bit => new uint[] { 0 }, // Constant output value
				ChipType.EEPROM_256x16 => new uint[257], // EEPROM contents (256 x 16-bit) + clock edge state
				ChipType.DisplayRGBTouch => new uint[515], // touch display: front+back buffers + clock + touch addr + touched
				_ => ChipTypeHelper.IsBusType(type) ? new uint[2] : null
			};
		}

		public static void UpdateWireIndicesForDescriptionCreation(DevChipInstance chip)
		{
			List<WireInstance> wires = chip.Wires;
			for (int i = 0; i < wires.Count; i++)
			{
				wires[i].descriptionCreator_wireIndex = i;
			}
		}

		// Note: assumed that all wire indices have been set prior to calling this function
		public static WireDescription CreateWireDescription(WireInstance wire)
		{
			Vector2[] wirePoints = new Vector2[wire.WirePointCount];
			for (int i = 0; i < wirePoints.Length; i++)
			{
				if (i == 0 && !wire.SourceConnectionInfo.IsConnectedAtWire) continue;
				if (i == wirePoints.Length - 1 && !wire.TargetConnectionInfo.IsConnectedAtWire) continue;

				wirePoints[i] = wire.GetWirePoint(i);
			}

			WireConnectionType connectionType = WireConnectionType.ToPins;
			int connectedWireIndex = -1;
			int connectedWireSegmentIndex = -1;

			if (wire.ConnectedWire != null)
			{
				if (wire.SourceConnectionInfo.IsConnectedAtWire)
				{
					connectionType = WireConnectionType.ToWireSource;
					connectedWireSegmentIndex = wire.SourceConnectionInfo.wireConnectionSegmentIndex;
				}
				else if (wire.TargetConnectionInfo.IsConnectedAtWire)
				{
					connectionType = WireConnectionType.ToWireTarget;
					connectedWireSegmentIndex = wire.TargetConnectionInfo.wireConnectionSegmentIndex;
				}

				connectedWireIndex = wire.ConnectedWire.descriptionCreator_wireIndex;
			}

			return new WireDescription
			{
				SourcePinAddress = wire.SourcePin.Address,
				TargetPinAddress = wire.TargetPin.Address,
				ConnectionType = connectionType,
				ConnectedWireIndex = connectedWireIndex,
				ConnectedWireSegmentIndex = connectedWireSegmentIndex,
				Points = wirePoints
			};
		}

		public static PinDescription CreatePinDescription(DevPinInstance devPin) =>
			new(
				devPin.Pin.Name,
				devPin.ID,
				devPin.Position,
				devPin.Pin.bitCount,
				devPin.IsInputPin ? devPin.Pin.Colour : default,
				devPin.pinValueDisplayMode,
				devPin.Pin.LocalPosY, // Community-Edit port (moving pins): offset along the pin's edge
				devPin.Pin.face       // Community-Edit port (moving pins): 0 = top, 1 = right, 2 = bottom, 3 = left
			);

		static Color RandomInitialChipColour()
		{
			float h = (float)SharedRng.NextDouble();
			float s = Mathf.Lerp(0.2f, 1, (float)SharedRng.NextDouble());
			float v = Mathf.Lerp(0.2f, 1, (float)SharedRng.NextDouble());
			return Color.HSVToRGB(h, s, v);
		}
	}
}