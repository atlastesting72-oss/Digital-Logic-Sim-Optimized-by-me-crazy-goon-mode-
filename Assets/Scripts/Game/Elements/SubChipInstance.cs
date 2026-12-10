using System;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.Graphics;
using DLS.SaveSystem;
using Seb.Helpers;
using Seb.Types;
using UnityEngine;
using Exception = System.Exception;

namespace DLS.Game
{
	public class SubChipInstance : IMoveable
	{
		public readonly PinInstance[] AllPins;
		public readonly ChipType ChipType;
		public readonly ChipDescription Description;

		public readonly List<DisplayInstance> Displays;
		public readonly SubChipDescription InitialSubChipDesc;
		public readonly PinInstance[] InputPins;

		public readonly uint[] InternalData;
		public readonly bool IsBus;
		public Vector2 MinSize; // Community-Edit port: mutable so custom pin layouts can raise it (updateMinSize)

		public readonly string MultiLineName;
		public readonly PinInstance[] OutputPins;
		public string activationKeyString; // input char for the 'key chip' type (stored as string to avoid allocating when drawing)
		public string Label;
		public bool HasCustomLayout; // Community-Edit port (moving pins): pins placed on custom faces/offsets

		// Cached visual properties to avoid per-frame HSV math and text-bounds measurement
		bool hasCachedColours;
		Color cachedBaseCol;
		public Color CachedOutlineCol;
		public Color CachedNameTextCol;
		public Color CachedDisplayBorderCol;
		string cachedNameForWidth;
		float cachedSingleLineNameWidth;

		public void EnsureCachedColours(Color chipCol)
		{
			if (hasCachedColours && cachedBaseCol == chipCol) return;
			hasCachedColours = true;
			cachedBaseCol = chipCol;

			CachedOutlineCol = ColHelper.GetValue_HSV(chipCol) < 0.075f ? ColHelper.Brighten(chipCol, 0.15f) : ColHelper.Darken(chipCol, 0.15f);
			bool useBlackText = ColHelper.ShouldUseBlackText(chipCol);
			Color nameCol = useBlackText ? Color.black : Color.white;
			float sat = ColHelper.Saturation(chipCol);
			Color textColLowSat = useBlackText ? ColHelper.Darken(chipCol, 0.5f) : ColHelper.Brighten(chipCol, 0.25f);
			CachedNameTextCol = Color.Lerp(textColLowSat, nameCol, Mathf.InverseLerp(0, 0.1f, sat));

			const float a = -0.13f;
			CachedDisplayBorderCol = useBlackText ? ColHelper.Darken(chipCol, a) : ColHelper.Brighten(chipCol, a);
		}

		public float GetSingleLineNameWidth()
		{
			string name = Description.Name;
			if (!ReferenceEquals(cachedNameForWidth, name) && !string.Equals(cachedNameForWidth, name, StringComparison.Ordinal))
			{
				cachedNameForWidth = name;
				cachedSingleLineNameWidth = Seb.Vis.Draw.CalculateTextBoundsSize(name, DrawSettings.FontSizeChipName, DrawSettings.FontBold).x;
			}
			return cachedSingleLineNameWidth;
		}

		public SubChipInstance(ChipDescription description, SubChipDescription subChipDesc)
		{
			InitialSubChipDesc = subChipDesc;
			ChipType = description.ChipType;
			Description = description;
			Position = subChipDesc.Position;
			ID = subChipDesc.ID;
			Label = subChipDesc.Label;
			IsBus = ChipTypeHelper.IsBusType(ChipType);
			MultiLineName = CreateMultiLineName(description.Name);
			MinSize = CalculateMinChipSize(description.InputPins, description.OutputPins, description.Name);
			HasCustomLayout = !IsBus && description.HasCustomLayout; // Community-Edit port (moving pins); never for auto-laid-out bus chips

			InputPins = CreatePinInstances(description.InputPins, true);
			OutputPins = CreatePinInstances(description.OutputPins, false);
			AllPins = new PinInstance[InputPins.Length + OutputPins.Length];
			Array.Copy(InputPins, 0, AllPins, 0, InputPins.Length);
			Array.Copy(OutputPins, 0, AllPins, InputPins.Length, OutputPins.Length);
			if (HasCustomLayout) LoadCustomLayout(description); // Community-Edit port (moving pins)
			LoadOutputPinColours(subChipDesc.OutputPinColourInfo);

			// Displays
			Displays = CreateDisplayInstances(description);
			// Community-Edit polish: link top-level displays back to this subchip so right-clicking
			// a clickable display (button/toggle) opens the subchip context menu (incl. delete)
			for (int i = 0; i < Displays.Count; i++)
			{
				Displays[i].RootSubChip = this;
			}

			// Load internal data (or create default in case missing)
			if (ChipTypeHelper.IsByteRomType(description.ChipType))
			{
				int fullWords = ChipTypeHelper.GetByteRomSize(description.ChipType) >> 2;
				InternalData = new uint[fullWords];
				if (subChipDesc.InternalData is { Length: > 0 })
				{
					Array.Copy(subChipDesc.InternalData, InternalData, Math.Min(subChipDesc.InternalData.Length, fullWords));
				}
			}
			else if (subChipDesc.InternalData == null || subChipDesc.InternalData.Length == 0)
			{
				InternalData = DescriptionCreator.CreateDefaultInstanceData(description.ChipType);
			}
			else
			{
				InternalData = new uint[subChipDesc.InternalData.Length];
				Array.Copy(subChipDesc.InternalData, InternalData, InternalData.Length);

				if (ChipType == ChipType.Key)
				{
					SetKeyChipActivationKeyCode(subChipDesc.InternalData[0]);
				}

				if (IsBus && InternalData.Length > 1)
				{
					foreach (PinInstance pin in AllPins)
					{
						pin.SetBusFlip(BusIsFlipped);
					}
				}
			}

			PinInstance[] CreatePinInstances(PinDescription[] pinDescriptions, bool isInputPin)
			{
				int num = pinDescriptions.Length;
				PinInstance[] pins = new PinInstance[pinDescriptions.Length];

				for (int i = 0; i < num; i++)
				{
					PinDescription desc = pinDescriptions[i];
					PinAddress address = new(subChipDesc.ID, desc.ID);
					pins[i] = new PinInstance(desc, address, this, !isInputPin);
				}

				CalculatePinLayout(pins);

				return pins;
			}
		}

		public int LinkedBusPairID => IsBus ? (int)InternalData[0] : -1;
		public bool BusIsFlipped => IsBus && InternalData.Length > 1 && InternalData[1] == 1;
		public Vector2 Size => Description.Size;
		public Vector2 Position { get; set; }

		public Vector2 MoveStartPosition { get; set; }
		public Vector2 StraightLineReferencePoint { get; set; }
		public int ID { get; }

		public bool IsSelected { get; set; }
		public bool HasReferencePointForStraightLineMovement { get; set; }
		public bool IsValidMovePos { get; set; }

		public Bounds2D BoundingBox => CreateBoundingBox(0);
		public Bounds2D SelectionBoundingBox => CreateBoundingBox(DrawSettings.SelectionBoundsPadding);

		public Vector2 SnapPoint
		{
			get
			{
				if (InputPins.Length != 0) return InputPins[0].GetWorldPos();
				if (OutputPins.Length != 0) return OutputPins[0].GetWorldPos();
				return Position;
			}
		}

		public bool ShouldBeIncludedInSelectionBox(Vector2 selectionCentre, Vector2 selectionSize) => Maths.PointInBox2D(Position, selectionCentre, selectionSize);

		public void SetLinkedBusPair(SubChipInstance busPair)
		{
			if (!IsBus) throw new Exception("Can't link bus to non-bus chip");

			InternalData[0] = (uint)busPair.ID;
		}

		// Community-Edit port: sync sim state back into the view instance (toggle/DIP default persists via InternalData on save)
		public void UpdateInternalData(uint[] source)
		{
			int count = Math.Min(source.Length, InternalData.Length);
			for (int i = 0; i < count; i++)
			{
				InternalData[i] = source[i];
			}
		}

		// Community-Edit port: bind key chip by Unity KeyCode (or scroll pseudo-key; 0 = "no key pressed").
		// Handles legacy saves which stored an ASCII char: uppercase letters were saved as 'A'-'Z' (65-90),
		// which Unity's KeyCode maps to lowercase (A=97), so shift them up; digits already match.
		public void SetKeyChipActivationKeyCode(uint keyCode)
		{
			if (ChipType != ChipType.Key) throw new Exception("Expected KeyChip type, but instead got: " + ChipType);

			if (keyCode >= 65 && keyCode <= 90) keyCode += 32; // legacy uppercase ASCII char -> KeyCode letter

			activationKeyString = Seb.Helpers.InputHelper.UintToKeyName(keyCode);
			InternalData[0] = keyCode;
		}

		public void UpdatePinLayout()
		{
			if (!HasCustomLayout)
			{
				CalculatePinLayout(InputPins);
				CalculatePinLayout(OutputPins);
			}
			else
			{
				// Community-Edit port (moving pins): clamp + enforce min spacing on every face
				CustomLayout(AllPins);
			}
		}

		// Community-Edit port (moving pins): clamp custom-layout pins to their faces and push
		// overlapping pins apart (sweeps both directions so both ends end up inside the chip)
		void CustomLayout(PinInstance[] pins)
		{
			if (pins == null || pins.Length == 0) return;

			for (int faceIdx = 0; faceIdx < 4; faceIdx++)
			{
				// Gather pins on this face (no LINQ)
				int count = 0;
				for (int i = 0; i < pins.Length; i++)
					if (pins[i].face == faceIdx) count++;

				if (count == 0) continue;
				PinInstance[] facePins = new PinInstance[count];
				int n = 0;
				for (int i = 0; i < pins.Length; i++)
					if (pins[i].face == faceIdx) facePins[n++] = pins[i];

				bool isHorizontalFace = faceIdx == 0 || faceIdx == 2; // pins slide along X on top/bottom
				float chipSpan = isHorizontalFace ? Size.x : Size.y;

				for (int i = 0; i < count; i++)
				{
					float half = PinHalfExtent(facePins[i]);
					float min = -chipSpan / 2 + half;
					float max = chipSpan / 2 - half;
					facePins[i].LocalPosY = Mathf.Clamp(facePins[i].LocalPosY, min, max);
				}

				// Sweep low -> high enforcing required spacing between neighbours
				Array.Sort(facePins, (a, b) => a.LocalPosY.CompareTo(b.LocalPosY));
				for (int i = 1; i < count; i++)
				{
					PinInstance prev = facePins[i - 1];
					PinInstance curr = facePins[i];
					float required = PinHalfExtent(prev) + PinHalfExtent(curr) + DrawSettings.GridSize;
					float delta = curr.LocalPosY - prev.LocalPosY;
					if (delta < required)
					{
						float half = PinHalfExtent(curr);
						float max = chipSpan / 2 - half;
						curr.LocalPosY = Mathf.Min(prev.LocalPosY + required, max);
					}
				}

				// Sweep high -> low so the far end also stays inside the chip
				for (int i = count - 2; i >= 0; i--)
				{
					PinInstance prev = facePins[i + 1];
					PinInstance curr = facePins[i];
					float required = PinHalfExtent(prev) + PinHalfExtent(curr) + DrawSettings.GridSize;
					float delta = prev.LocalPosY - curr.LocalPosY;
					if (delta < required)
					{
						float half = PinHalfExtent(curr);
						float min = -chipSpan / 2 + half;
						curr.LocalPosY = Mathf.Max(prev.LocalPosY - required, min);
					}
				}

				// Both sweeps clamp to the same bounds, so a chip that is too short for its pins ends with
				// two (or more) pins sitting at exactly the same spot -- the duplicated ones are drawn on
				// top of a neighbour and cannot be seen or clicked ("every other pin disappeared").
				// Fall back to spreading the pins evenly over the available span: still too tight, but
				// every pin stays individually visible and clickable.
				if (count > 1 && HasCoincidentPins(facePins))
				{
					float first = facePins[0].LocalPosY;
					float last = facePins[count - 1].LocalPosY;
					float step = (last - first) / (count - 1);
					if (Mathf.Abs(step) < 0.001f)
					{
						// everything collapsed onto one point: use the full span
						first = -chipSpan / 2 + PinHalfExtent(facePins[0]);
						last = chipSpan / 2 - PinHalfExtent(facePins[count - 1]);
						step = (last - first) / (count - 1);
					}

					for (int i = 0; i < count; i++)
					{
						facePins[i].LocalPosY = i == 0 ? first : first + step * i;
					}

					// Keep them inside the chip after the fallback (clamp only, order is preserved)
					for (int i = 0; i < count; i++)
					{
						float half = PinHalfExtent(facePins[i]);
						facePins[i].LocalPosY = Mathf.Clamp(facePins[i].LocalPosY, -chipSpan / 2 + half, chipSpan / 2 - half);
					}
				}
			}
		}

		// True if any two pins on this face share (almost) the same offset along the edge
		static bool HasCoincidentPins(PinInstance[] facePins)
		{
			for (int i = 1; i < facePins.Length; i++)
			{
				if (Mathf.Abs(facePins[i].LocalPosY - facePins[i - 1].LocalPosY) < 0.001f) return true;
			}

			return false;
		}

		// Half-extent of a pin along the edge it slides on (grid-aligned slot height / 2)
		static float PinHalfExtent(PinInstance pin) => PinGridHeight(pin.bitCount) * DrawSettings.GridSize / 2;

		// Grid-units tall a pin slot is on the chip edge. Single source of truth for both the layout
		// (here) and the drawn pin body (DevSceneDrawer), so a pin can never be taller than its slot.
		public static int PinGridHeight(PinBitCount bitCount) => bitCount switch
		{
			PinBitCount.Bit1 => 2,
			PinBitCount.Bit4 => 3,
			_ => DrawSettings.MultiBitPinSlotGridUnits // 8 / 16 / 32 and custom widths (9-32)
		};

		// Height of the drawn pin body. Always fits inside the slot returned above; wide pins keep the
		// same footprint instead of growing past their slot into the neighbouring pins.
		public static float PinBodyHeight(PinBitCount bitCount) => bitCount switch
		{
			PinBitCount.Bit1 => DrawSettings.PinHeight1Bit,
			PinBitCount.Bit4 => DrawSettings.PinHeight4Bit,
			PinBitCount.Bit8 => DrawSettings.PinHeight8Bit,
			_ => DrawSettings.PinHeight16Bit // 16 / 32 / custom wire widths share one body height
		};

		// Community-Edit port (moving pins): raise MinSize to fit pins stacked on all four faces
		public void updateMinSize()
		{
			if (AllPins == null || AllPins.Length == 0) return;
			int min0 = 0, min1 = 0, min2 = 0, min3 = 0; // grid units required per face
			for (int i = 0; i < AllPins.Length; i++)
			{
				int gridHeight = PinGridHeight(AllPins[i].bitCount);
				switch (AllPins[i].face)
				{
					case 0: min0 += gridHeight; break;
					case 1: min1 += gridHeight; break;
					case 2: min2 += gridHeight; break;
					default: min3 += gridHeight; break;
				}
			}

			float minX = Mathf.Max(min0, min2) * DrawSettings.GridSize;
			float minY = Mathf.Max(min1, min3) * DrawSettings.GridSize;

			string multiLineName = CreateMultiLineName(Description.Name);
			bool hasMultiLineName = multiLineName != Description.Name;
			float nameWidth = hasMultiLineName ? DrawSettings.FontSizeChipName * multiLineName.Length * 0.6f : 0;
			minX = Mathf.Max(minX, nameWidth);

			MinSize = new Vector2(Mathf.Max(MinSize.x, minX + 2 * DrawSettings.SubChipPinInset), Mathf.Max(MinSize.y, minY + 2 * DrawSettings.SubChipPinInset));
		}

		public void SetCustomLayout(bool setCustom) => HasCustomLayout = setCustom && !IsBus;

		// Test/preview hook: run the custom-layout clamp+spacing pass on demand
		public void CustomLayoutPublic() => CustomLayout(AllPins);

		// Community-Edit port (moving pins): load face/offset customizations from the chip description
		void LoadCustomLayout(ChipDescription chipDesc)
		{
			ApplyLayout(InputPins, chipDesc.InputPins);
			ApplyLayout(OutputPins, chipDesc.OutputPins);

			void ApplyLayout(PinInstance[] pins, PinDescription[] descriptions)
			{
				if (descriptions == null) return;
				for (int i = 0; i < pins.Length; i++)
				{
					for (int j = 0; j < descriptions.Length; j++)
					{
						if (descriptions[j].ID == pins[i].Address.PinID)
						{
							pins[i].face = descriptions[j].face;
							pins[i].LocalPosY = descriptions[j].LocalOffset;
							break;
						}
					}
				}
			}
		}

		void CalculatePinLayout(PinInstance[] pins)
		{
			// If only one pin, it should be placed in the centre
			if (pins.Length == 1)
			{
				pins[0].LocalPosY = 0;
				return;
			}

			float chipTop = Size.y / 2;
			float startY = chipTop;

			PinBitCount[] bitCounts = new PinBitCount[pins.Length];
			for (int i = 0; i < pins.Length; i++) bitCounts[i] = pins[i].bitCount;
			(float chipHeight, float[] pinGridY) info = CalculateDefaultPinLayout(bitCounts);

			// ---- First pass: layout pins without any spacing between them ----
			for (int i = 0; i < pins.Length; i++)
			{
				PinInstance pin = pins[i];

				float pinGridY = info.pinGridY[i];
				pin.LocalPosY = startY + pinGridY * DrawSettings.GridSize;
			}


			// ---- Second pass: evenly distribute the remaining space between the pins ----
			float spaceRemaining = Size.y - info.chipHeight;

			if (spaceRemaining > 0)
			{
				float spacingBetweenPins = spaceRemaining / (pins.Length - 1);
				for (int i = 1; i < pins.Length; i++)
				{
					pins[i].LocalPosY -= spacingBetweenPins * i;
				}
			}
		}

		// Min chip height based on input and output pins
		public static float MinChipHeightForPins(PinDescription[] inputs, PinDescription[] outputs) => Mathf.Max(MinChipHeightForPins(inputs), MinChipHeightForPins(outputs));

		public static float MinChipHeightForPins(PinDescription[] pins)
		{
			if (pins == null || pins.Length == 0) return 0;
			int gridY = 0;
			for (int i = 0; i < pins.Length; i++)
			{
				gridY += PinGridHeight(pins[i].BitCount);
			}
			return gridY * DrawSettings.GridSize;
		}

		// Calculate minimal height of chip to fit the given pins, and calculate their y positions (in grid space)
		public static (float chipHeight, float[] pinGridY) CalculateDefaultPinLayout(PinBitCount[] pins)
		{
			int gridY = 0; // top
			float[] pinGridYVals = new float[pins.Length];

			for (int i = 0; i < pins.Length; i++)
			{
				int pinGridHeight = PinGridHeight(pins[i]);

				pinGridYVals[i] = gridY - pinGridHeight / 2f;
				gridY -= pinGridHeight;
			}

			float height = Mathf.Abs(gridY) * DrawSettings.GridSize;
			return (height, pinGridYVals);
		}

		static List<DisplayInstance> CreateDisplayInstances(ChipDescription chipDesc)
		{
			List<DisplayInstance> list = new();
			if (chipDesc.HasDisplay())
			{
				foreach (DisplayDescription displayDesc in chipDesc.Displays)
				{
					try
					{
						list.Add(CreateDisplayInstance(displayDesc, chipDesc));
					}
					catch (Exception e)
					{
						Debug.Log("Failed to create display (this is expected if display has been deleted by player). Error: " + e.Message);
					}
				}
			}

			return list;
		}

		static DisplayInstance CreateDisplayInstance(DisplayDescription displayDesc, ChipDescription chipDesc)
		{
			DisplayInstance instance = new();
			instance.Desc = displayDesc;
			instance.DisplayType = chipDesc.ChipType;

			if (chipDesc.ChipType == ChipType.Custom)
			{
				ChipDescription childDesc = GetDescriptionOfDisplayedSubChip(chipDesc, displayDesc.SubChipID);
				instance.ChildDisplays = CreateDisplayInstances(childDesc);
			}


			return instance;
		}


		static ChipDescription GetDescriptionOfDisplayedSubChip(ChipDescription chipDesc, int subchipID)
		{
			ChipLibrary library = Project.ActiveProject.chipLibrary;

			foreach (SubChipDescription subchipDesc in chipDesc.SubChips)
			{
				if (subchipDesc.ID == subchipID)
				{
					return library.GetChipDescription(subchipDesc.Name);
				}
			}

			throw new Exception("Chip for display not found " + chipDesc.Name + " subchip id: " + subchipID);
		}

		Bounds2D CreateBoundingBox(float pad)
		{
			float pinWidthPad = 0;
			float offsetX = 0;
			bool inputsHidden = ChipTypeHelper.IsBusOriginType(ChipType);
			float flipX = BusIsFlipped ? -1 : 1;

			if (InputPins.Length > 0 && !inputsHidden)
			{
				pinWidthPad += DrawSettings.PinRadius;
				offsetX -= DrawSettings.PinRadius / 2 * flipX;
			}

			if (OutputPins.Length > 0)
			{
				pinWidthPad += DrawSettings.PinRadius;
				offsetX += DrawSettings.PinRadius / 2 * flipX;
			}

			Vector2 padFinal = new(pinWidthPad + DrawSettings.ChipOutlineWidth + pad, DrawSettings.ChipOutlineWidth + pad);
			return Bounds2D.CreateFromCentreAndSize(Position + Vector2.right * offsetX, Size + padFinal);
		}

		public static Vector2 CalculateMinChipSize(PinDescription[] inputPins, PinDescription[] outputPins, string unformattedName)
		{
			float minHeightForPins = MinChipHeightForPins(inputPins, outputPins);
			string multiLineName = CreateMultiLineName(unformattedName);
			bool hasMultiLineName = multiLineName != unformattedName;
			float minNameHeight = DrawSettings.GridSize * (hasMultiLineName ? 4 : 3);

			Vector2 nameDrawBoundsSize = DevSceneDrawer.CalculateChipNameBounds(multiLineName);

			float sizeX = Mathf.Max(nameDrawBoundsSize.x + DrawSettings.GridSize, DrawSettings.PinRadius * 4);
			float sizeY = Mathf.Max(minNameHeight, minHeightForPins);

			return new Vector2(sizeX, sizeY);
		}


		// Height of a subchip pin body. 1-bit pins are dots; every wider pin is drawn exactly as tall as
		// the slot the layout reserves for it (previously 8/16/32-bit bodies were 0.43/0.56/0.69 tall
		// inside a 0.5 slot, so a 32-bit pin overlapped the pin above and below it).
		public static float PinHeightFromBitCount(PinBitCount bitCount) => PinBodyHeight(bitCount);

		// Split chip name into two lines (if contains a space character)
		static string CreateMultiLineName(string name)
		{
			// If name is short, or contains no spaces, then just keep on single line
			if (name.Length <= 6 || !name.Contains(' ')) return name;

			string[] lines = { name };
			float bestSplitPenalty = float.MaxValue;

			for (int i = 0; i < name.Length; i++)
			{
				if (name[i] == ' ')
				{
					string lineA = name.Substring(0, i).Trim();
					string lineB = name.Substring(i).Trim();
					int lenDiff = lineA.Length - lineB.Length;
					float splitPenalty = Mathf.Abs(lenDiff);
					if (splitPenalty < bestSplitPenalty)
					{
						lines = new[] { lineA, lineB };
						bestSplitPenalty = splitPenalty;
					}
				}
			}


			// Pad lines with spaces to centre justify
			string formatted = "";
			int longestLine = lines.Max(l => l.Length);

			for (int i = 0; i < lines.Length; i++)
			{
				string line = lines[i];
				int numPadChars = longestLine - line.Length;
				int numPadLeft = numPadChars / 2;
				int numPadRight = numPadChars - numPadLeft;
				line = line.PadLeft(line.Length + numPadLeft, ' ');
				line = line.PadRight(line.Length + numPadRight, ' ');

				// Add half space tag to center if padding is uneven
				if (numPadLeft < numPadRight)
				{
					line = "<halfSpace>" + line;
				}

				formatted += line;
				if (i < lines.Length - 1) formatted += "\n";
			}

			return formatted;
		}

		public void FlipBus()
		{
			if (!IsBus) throw new Exception("Can't flip non-bus type");

			bool isFlipped = !BusIsFlipped;
			InternalData[1] = isFlipped ? 1u : 0;

			foreach (PinInstance pin in AllPins)
			{
				pin.SetBusFlip(isFlipped);
			}
		}

		void LoadOutputPinColours(OutputPinColourInfo[] cols)
		{
			if (cols == null) return;

			foreach (PinInstance pin in OutputPins)
			{
				foreach (OutputPinColourInfo colInfo in cols)
				{
					if (colInfo.PinID == pin.Address.PinID)
					{
						pin.Colour = colInfo.PinColour;
					}
				}
			}
		}
	}
}