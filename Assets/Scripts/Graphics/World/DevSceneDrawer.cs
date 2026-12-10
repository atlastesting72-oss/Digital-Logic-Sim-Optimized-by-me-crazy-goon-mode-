using System;
using System.Collections.Generic;
using DLS.Description;
using DLS.Game;
using DLS.Simulation;
using Seb.Helpers;
using Seb.Types;
using Seb.Vis;
using Seb.Vis.Text.Rendering;
using UnityEngine;
using static DLS.Graphics.DrawSettings;
using ChipTypeHelper = DLS.Description.ChipTypeHelper;

namespace DLS.Graphics
{
	public static class DevSceneDrawer
	{
		public const int DisplayOffState = 0;
		public const int DisplayOnState = 1;
		public const int DisplayHighlightState = 2;

		static readonly List<WireInstance> orderedWires = new();
		static readonly Comparison<WireInstance> WireComparison = WireOrderCompare;

		// State
		static ChipInteractionController controller;
		static bool canEditViewedChip;
		static Vector2 viewMin;
		static Vector2 viewMax;

		public static void DrawActiveScene()
		{
			Camera cam = InputHelper.WorldCam;
			float halfH = cam.orthographicSize;
			float halfW = halfH * cam.aspect;
			Vector3 camPos = cam.transform.position;
			// Small generous pad ensures outlines/labels right on screen edge never pop
			const float pad = 0.5f;
			viewMin = new Vector2(camPos.x - halfW - pad, camPos.y - halfH - pad);
			viewMax = new Vector2(camPos.x + halfW + pad, camPos.y + halfH + pad);

			WorldDrawer.DrawGridIfActive(ActiveTheme.GridCol);

			controller = Project.ActiveProject.controller;
			canEditViewedChip = Project.ActiveProject.CanEditViewedChip;

			DrawWires();
			DrawWireEditPoints(controller.wireToEdit);

			// Draw dev pins and subchips (non-selected only)
			DrawMoveableElements(false);

			if (controller.IsMovingSelection) DrawAllPinNamesAndChipLabels(); // Draw labels under moving elements

			// Draw selected items on top
			Draw.StartLayer(Vector2.zero, 1, false);
			DrawMoveableElements(true);

			if (!controller.IsMovingSelection) DrawAllPinNamesAndChipLabels();

			if (InteractionState.PinUnderMouse != null && controller.HasControl && !controller.IsMovingSelection && !controller.IsCreatingSelectionBox)
			{
				DrawPin(InteractionState.PinUnderMouse);
			}

			// Draw selection box
			if (controller.IsCreatingSelectionBox)
			{
				Draw.Quad(controller.SelectionBoxCentre, controller.SelectionBoxSize, ActiveTheme.SelectionBoxCol);
			}
		}

		static bool IsBoxVisible(Vector2 min, Vector2 max) =>
			max.x >= viewMin.x && min.x <= viewMax.x && max.y >= viewMin.y && min.y <= viewMax.y;

		static bool IsBoundsVisible(Bounds2D b, float extraPad = 0f) =>
			b.Max.x + extraPad >= viewMin.x && b.Min.x - extraPad <= viewMax.x &&
			b.Max.y + extraPad >= viewMin.y && b.Min.y - extraPad <= viewMax.y;

		static void DrawWires()
		{
			DevChipInstance chip = controller.ActiveDevChip;

			// Build list of wires sorted by draw order; skip O(W log W) sort if order is already monotonic
			orderedWires.Clear();
			List<WireInstance> chipWires = chip.Wires;
			int prevOrder = int.MinValue;
			bool needsSort = false;

			for (int i = 0; i < chipWires.Count; i++)
			{
				WireInstance wire = chipWires[i];
				int order = WireDrawOrder(wire);
				wire.drawOrder = order;
				if (order < prevOrder) needsSort = true;
				prevOrder = order;
				orderedWires.Add(wire);
			}

			if (controller.WireToPlace != null)
			{
				WireInstance wtp = controller.WireToPlace;
				int order = WireDrawOrder(wtp);
				wtp.drawOrder = order;
				if (order < prevOrder) needsSort = true;
				orderedWires.Add(wtp);
			}

			if (needsSort) orderedWires.Sort(WireComparison);

			for (int i = 0; i < orderedWires.Count; i++)
			{
				DrawWire(orderedWires[i]);
			}

			List<WireInstance> dupWires = controller.DuplicatedWires;
			for (int i = 0; i < dupWires.Count; i++)
			{
				DrawWire(dupWires[i]);
			}
		}

		static void DrawAllPinNamesAndChipLabels()
		{
			DevChipInstance chip = Project.ActiveProject.controller.ActiveDevChip;
			Draw.StartLayer(Vector2.zero, 1, false);

			// -- Draw names of all pins (when mode is set to always). Also draw decimal displays for multi-bit pins --
			bool drawAllDevPinNames = Project.ActiveProject.AlwaysDrawDevPinNames;
			bool drawAllSubchipPinNames = Project.ActiveProject.AlwaysDrawSubChipPinNames;

			List<IMoveable> elements = chip.Elements;
			for (int i = 0; i < elements.Count; i++)
			{
				IMoveable element = elements[i];
				if (element is DevPinInstance devPin)
				{
					if (!IsBoundsVisible(devPin.BoundingBox, 3.0f)) continue;
					if (drawAllDevPinNames) DrawPinLabel(devPin.Pin);
					if (devPin.BitCount != PinBitCount.Bit1) DrawPinDecValue(devPin);
				}
				else if (element is SubChipInstance subchip)
				{
					if (!drawAllSubchipPinNames && string.IsNullOrWhiteSpace(subchip.Label)) continue;
					if (!IsBoundsVisible(subchip.BoundingBox, 3.0f)) continue;

					if (drawAllSubchipPinNames)
					{
						PinInstance[] allPins = subchip.AllPins;
						for (int p = 0; p < allPins.Length; p++)
						{
							DrawPinLabel(allPins[p]);
						}
					}

					DrawSubChipLabel(subchip);
				}
			}

			// -- Draw name of pin under mouse (when mode is set to hover) --
			if (InteractionState.ElementUnderMouse is PinInstance highlightedPin && controller.CanInteractWithPin)
			{
				bool drawHighlightedPinName = false;
				drawHighlightedPinName |= highlightedPin.parent is SubChipInstance && Project.ActiveProject.description.Prefs_ChipPinNamesDisplayMode == PreferencesMenu.DisplayMode_OnHover;
				drawHighlightedPinName |= highlightedPin.parent is DevPinInstance && Project.ActiveProject.description.Prefs_MainPinNamesDisplayMode == PreferencesMenu.DisplayMode_OnHover;

				if (drawHighlightedPinName)
				{
					Draw.StartLayer(Vector2.zero, 1, false);
					DrawPinLabel(highlightedPin);
				}
			}
		}

		// Draw all moveable elements (either non-selected only, or selected only)
		static void DrawMoveableElements(bool drawSelectedOnly)
		{
			DevChipInstance chip = controller.ActiveDevChip;
			List<IMoveable> elements = drawSelectedOnly ? controller.SelectedElements : chip.Elements;
			bool allValidPlacement = true;

			bool anyDisplayOrSelection = drawSelectedOnly && elements.Count > 0;

			for (int i = 0; i < elements.Count; i++)
			{
				IMoveable element = elements[i];
				if (element.IsSelected == drawSelectedOnly)
				{
					if (!drawSelectedOnly && !IsBoundsVisible(element.BoundingBox, 0.25f))
					{
						allValidPlacement &= element.IsValidMovePos;
						continue;
					}

					if (element is DevPinInstance pin)
					{
						DrawDevPin(pin);
					}
					else if (element is SubChipInstance subchip)
					{
						DrawSubChip(subchip);
						if (subchip.Displays.Count > 0) anyDisplayOrSelection = true;
					}
				}

				allValidPlacement &= element.IsValidMovePos;
			}

			if (!anyDisplayOrSelection) return;

			// -- Draw selection boxes and subchip displays -- (start new layer to draw above chip names)
			Draw.StartLayer(Vector2.zero, 1, false);

			for (int i = 0; i < elements.Count; i++)
			{
				IMoveable element = elements[i];
				if (element.IsSelected == drawSelectedOnly)
				{
					// Draw displays only for subchips that actually contain displays
					if (element is SubChipInstance subchip && subchip.Displays.Count > 0)
					{
						if (drawSelectedOnly || IsBoundsVisible(subchip.BoundingBox, 0.25f))
						{
							// Get sim representation of this subchip (note: if the subchip has not yet been placed, this will be null)
							chip.SimChip.TryGetSubChipFromID(subchip.ID, out SimChip sim);
							DrawSubchipDisplays(subchip, sim);
						}
					}

					if (element.IsSelected)
					{
						Color boxCol = ActiveTheme.SelectionBoxCol;
						if (controller.IsMovingSelection)
						{
							if (!element.IsValidMovePos) boxCol = ActiveTheme.SelectionBoxInvalidCol;
							else if (!allValidPlacement) boxCol = ActiveTheme.SelectionBoxOtherIsInvaldCol;
							else boxCol = ActiveTheme.SelectionBoxMovingCol;
						}

						Bounds2D selBox = element.SelectionBoundingBox;
						Draw.Quad(selBox.Centre, selBox.Size, boxCol);
					}
				}
			}
		}

		public static void DrawPinLabel(PinInstance pin)
		{
			string text = pin.Name;
			if (string.IsNullOrWhiteSpace(text)) return;

			// Community-Edit port (moving pins): face-aware offset so labels read correctly on all four faces
			Vector2 offset = (PinRadius + 0.05f) * pin.FacingDir;
			FontType font = FontBold;

			Vector2 size = Draw.CalculateTextBoundsSize(text, FontSizePinLabel, font) + LabelBackgroundPadding;
			Vector2 centre = pin.GetWorldPos() + pin.FacingDir * size / 2 + offset;

			Draw.Quad(centre, size, ActiveTheme.PinLabelCol);
			Draw.Text(font, text, FontSizePinLabel, centre, Anchor.TextFirstLineCentre, Color.white);
		}

		public static void DrawSubChipLabel(SubChipInstance chip)
		{
			string text = chip.Label;
			if (string.IsNullOrWhiteSpace(text)) return;

			const float offsetY = 0.2f;
			FontType font = FontBold;

			Vector2 size = Draw.CalculateTextBoundsSize(text, FontSizePinLabel, font) + LabelBackgroundPadding;
			Vector2 centre = chip.Position + Vector2.down * (chip.Size.y / 2 + offsetY);

			Draw.Quad(centre, size, ActiveTheme.PinLabelCol);
			Draw.Text(font, text, FontSizePinLabel, centre, Anchor.TextFirstLineCentre, Color.white);
		}

		public static void DrawPinDecValue(DevPinInstance pin)
		{
			if (pin.pinValueDisplayMode == PinValueDisplayMode.Off) return;

			int charCount;

			if (pin.pinValueDisplayMode != PinValueDisplayMode.HEX)
			{
				if ((int)pin.BitCount > 16 && pin.pinValueDisplayMode == PinValueDisplayMode.UnsignedDecimal)
				{
					// 32-bit unsigned values overflow int (CE 32-bit display fix)
					charCount = StringHelper.CreateUIntegerStringNonAlloc(pin.decimalDisplayCharBuffer, pin.GetStateDisplayValueRaw());
				}
				else
				{
					charCount = StringHelper.CreateIntegerStringNonAlloc(pin.decimalDisplayCharBuffer, pin.GetStateDecimalDisplayValue());
				}
			}

			else
			{
				charCount = StringHelper.CreateHexStringNonAlloc(pin.decimalDisplayCharBuffer, pin.GetStateHexDisplayValue());
			}

			FontType font = FontBold;
			Bounds2D parentBounds = pin.BoundingBox;
			const float offsetY = 0.225f;
			float centreX = pin.StateDisplayPosition.x;
			Vector2 labelSize = new(pin.StateGridSize.x, 0.2f);

			Vector2 labelCentre = new(centreX, parentBounds.Bottom + labelSize.y / 2 - offsetY);

			if (charCount <= 0 || charCount > pin.decimalDisplayCharBuffer.Length) return;

			Draw.Quad(labelCentre, labelSize, new Color(0, 0, 0, 0.17f));
			Draw.Text(font, pin.decimalDisplayCharBuffer, charCount, FontSizePinLabel, labelCentre, Anchor.TextFirstLineCentre, Color.white);
		}

		static Color GetChipOutlineCol(Color chipCol) => ColHelper.GetValue_HSV(chipCol) < 0.075f ? ColHelper.Brighten(chipCol, 0.15f) : ColHelper.Darken(chipCol, 0.15f);

		static Color GetChipDisplayBorderCol(Color chipCol)
		{
			const float a = -0.13f;
			bool useBlackText = ColHelper.ShouldUseBlackText(chipCol);
			return useBlackText ? ColHelper.Darken(chipCol, a) : ColHelper.Brighten(chipCol, a);
		}

		public static void DrawSubChip(SubChipInstance subchip)
		{
			ChipDescription desc = subchip.Description;
			Color chipCol = desc.Colour;
			Vector2 pos = subchip.Position;
			bool isKeyChip = subchip.ChipType == ChipType.Key;

			if (isKeyChip)
			{
				// Key changes colour when pressed down
				if (PinState.FirstBitHigh(subchip.OutputPins[0].State)) chipCol = Color.white;
			}

			subchip.EnsureCachedColours(chipCol);
			Color outlineCol = subchip.CachedOutlineCol;
			Color nameTextCol = subchip.CachedNameTextCol;


			// Draw pins
			PinInstance[] allPins = subchip.AllPins;
			bool isBusOrigin = ChipTypeHelper.IsBusOriginType(desc.ChipType);
			for (int i = 0; i < allPins.Length; i++)
			{
				// Hide input pin on bus origin chips, since player connects to the bus wire instead (input pin is only used behind the scenes)
				if (i == 0 && isBusOrigin) continue;

				DrawPin(allPins[i]);
			}


			// Draw outline and body
			Draw.Quad(pos, desc.Size + Vector2.one * ChipOutlineWidth, outlineCol);
			Draw.Quad(pos, desc.Size, chipCol);

			// Mouse over detection
			if (InputHelper.MouseInsideBounds_World(pos, desc.Size))
			{
				// If mouse is over one of this chip's pins, then prioritize keeping the pin highlighted (so interaction is not too fiddly)
				if (InteractionState.PinUnderMouse == null || InteractionState.PinUnderMouse.parent != subchip)
				{
					InteractionState.NotifyElementUnderMouse(subchip);
				}
			}

			// Draw name
			if (isKeyChip || desc.NameLocation != NameDisplayLocation.Hidden)
			{
				// Display on single line if name fits comfortably, otherwise use 'formatted' version (split across multiple lines)
				string displayName = isKeyChip ? subchip.activationKeyString : subchip.MultiLineName;
				if (subchip.GetSingleLineNameWidth() < subchip.Size.x - PinRadius * 2.5f)
				{
					displayName = desc.Name;
				}

				bool nameCentre = desc.NameLocation == NameDisplayLocation.Centre || isKeyChip;
				Anchor textAnchor = nameCentre ? Anchor.TextCentre : Anchor.CentreTop;
				Vector2 textPos = nameCentre ? pos : pos + Vector2.up * (subchip.Size.y / 2 - GridSize / 2);

				// Draw background band behind text if placed at top (so it doesn't look out of place..)
				if (desc.NameLocation == NameDisplayLocation.Top)
				{
					Color bgBandCol = subchip.CachedDisplayBorderCol;
					Vector2 topLeft = pos + new Vector2(-desc.Size.x / 2, desc.Size.y / 2);
					TextRenderer.BoundingBox textBounds = Draw.CalculateTextBounds(displayName, FontBold, FontSizeChipName, textPos, textAnchor);
					float h = (topLeft.y - textBounds.Centre.y) * 2;

					Vector2 s = new(desc.Size.x, h);
					Vector2 c = topLeft + new Vector2(s.x, -s.y) / 2;
					Draw.Quad(c, s, bgBandCol);
				}

				Draw.Text(FontBold, displayName, FontSizeChipName, textPos, textAnchor, nameTextCol, ChipNameLineSpacing);
			}
		}

		public static void DrawSubchipDisplays(SubChipInstance subchip, SimChip sim = null, bool outOfBoundsDisplay = false)
		{
			Bounds2D subchipMask = Bounds2D.CreateFromCentreAndSize(subchip.Position, subchip.Size);

			Span<Bounds2D> allBounds = outOfBoundsDisplay ? stackalloc Bounds2D[subchip.Displays.Count] : null;

			using (Draw.BeginMaskScope(subchipMask.Min, subchipMask.Max))
			{
				// Draw displays
				for (int i = 0; i < subchip.Displays.Count; i++)
				{
					DisplayInstance display = subchip.Displays[i];
					Bounds2D bounds = DrawDisplayWithBackground(display, subchip.Position, subchip, sim);
					if (outOfBoundsDisplay) allBounds[i] = bounds;
				}
			}

			if (outOfBoundsDisplay)
			{
				Color outOfBoundsCol = new(1, 0, 0, 0.24f);
				Bounds2D maskBounds = Bounds2D.CreateFromCentreAndSize(subchip.Position, subchip.Size);

				foreach (Bounds2D bounds in allBounds)
				{
					if (bounds.EntirelyInside(maskBounds)) continue;
					Draw.Quad(bounds.Centre, bounds.Size, outOfBoundsCol);
				}
			}
		}

		public static Bounds2D DrawDisplayWithBackground(DisplayInstance display, Vector2 pos, SubChipInstance rootChip, SimChip sim = null)
		{
			Color borderCol = GetChipDisplayBorderCol(rootChip.Description.Colour);

			Draw.ID displayBorderID = Draw.ReserveQuad();
			Draw.ID displayBackingID = Draw.ReserveQuad();


			Bounds2D bounds = DrawDisplay(display, pos, 1, rootChip, sim);

			// Border colour around display
			Draw.ModifyQuad(displayBorderID, bounds.Centre, bounds.Size + Vector2.one * 0.03f, borderCol);
			// Black background behind display to fill any gaps
			Draw.ModifyQuad(displayBackingID, bounds.Centre, bounds.Size, Color.black);

			return bounds;
		}

		public static Bounds2D DrawDisplay(DisplayInstance display, Vector2 posParent, float parentScale, SubChipInstance rootChip, SimChip sim = null)
		{
			Bounds2D bounds = Bounds2D.CreateEmpty();

			Vector2 posLocal = display.Desc.Position;
			Vector2 posWorld = posParent + posLocal * parentScale;
			float scaleWorld = display.Desc.Scale * parentScale;

			if (ChipTypeHelper.IsClickableDisplayType(display.DisplayType))
			{
				bounds = DrawClickableDisplay(display, posParent, parentScale, rootChip, sim); // Community-Edit port
			}
			else if (display.DisplayType is ChipType.Custom)
			{
				sim = sim?.GetSubChipFromID(display.Desc.SubChipID);

				foreach (DisplayInstance child in display.ChildDisplays)
				{
					Bounds2D childBounds = DrawDisplay(child, posWorld, scaleWorld, rootChip, sim);
					bounds = Bounds2D.Grow(bounds, childBounds);
				}
			}
			else if (display.DisplayType is ChipType.SevenSegmentDisplay)
			{
				bool simActive = sim != null;
				// if this is the builtin 7Seg, highlight segments when mouse is over corresponding pin
				bool hoverActive = rootChip.ChipType == ChipType.SevenSegmentDisplay;
				PinInstance pin = InteractionState.PinUnderMouse;
				int colOffset = simActive && sim.InputPins[7].FirstBitHigh ? 3 : 0;

				int A = (simActive && sim.InputPins[0].FirstBitHigh ? DisplayOnState : hoverActive && pin == rootChip.AllPins[0] ? DisplayHighlightState : DisplayOffState) + colOffset;
				int B = (simActive && sim.InputPins[1].FirstBitHigh ? DisplayOnState : hoverActive && pin == rootChip.AllPins[1] ? DisplayHighlightState : DisplayOffState) + colOffset;
				int C = (simActive && sim.InputPins[2].FirstBitHigh ? DisplayOnState : hoverActive && pin == rootChip.AllPins[2] ? DisplayHighlightState : DisplayOffState) + colOffset;
				int D = (simActive && sim.InputPins[3].FirstBitHigh ? DisplayOnState : hoverActive && pin == rootChip.AllPins[3] ? DisplayHighlightState : DisplayOffState) + colOffset;
				int E = (simActive && sim.InputPins[4].FirstBitHigh ? DisplayOnState : hoverActive && pin == rootChip.AllPins[4] ? DisplayHighlightState : DisplayOffState) + colOffset;
				int F = (simActive && sim.InputPins[5].FirstBitHigh ? DisplayOnState : hoverActive && pin == rootChip.AllPins[5] ? DisplayHighlightState : DisplayOffState) + colOffset;
				int G = (simActive && sim.InputPins[6].FirstBitHigh ? DisplayOnState : hoverActive && pin == rootChip.AllPins[6] ? DisplayHighlightState : DisplayOffState) + colOffset;
				bounds = DrawDisplay_SevenSegment(posWorld, scaleWorld, A, B, C, D, E, F, G);
			}
			else if (display.DisplayType == ChipType.DisplayRGB)
			{
				bounds = DrawDisplay_RGB(posWorld, scaleWorld, sim);
			}
			else if (display.DisplayType == ChipType.DisplayRGB_64x64)
			{
				bounds = DrawDisplay_RGB_64x64(posWorld, scaleWorld, sim);
			}
			else if (display.DisplayType == ChipType.DisplayDot)
			{
				bounds = DrawDisplay_Dot(posWorld, scaleWorld, sim);
			}
			else if (display.DisplayType == ChipType.DisplayDot_128x64)
			{
				bounds = DrawDisplay_Dot_128x64(posWorld, scaleWorld, sim);
			}
			else if (display.DisplayType == ChipType.DisplayLED)
			{
				bool simActive = sim != null;
				Color col = Color.black;
				if (simActive)
				{
					bool isOn = sim.InputPins[0].FirstBitHigh;
					uint displayColIndex = sim.InternalState[0];
					col = GetStateColour(isOn, displayColIndex);
				}

				bounds = DrawDisplay_LED(posWorld, scaleWorld, col);
			}

			display.LastDrawBounds = bounds;
			return bounds;
		}


		public static Vector2 CalculateChipNameBounds(string name) => Draw.CalculateTextBoundsSize(name, FontSizeChipName, FontBold, ChipNameLineSpacing);

		public static Bounds2D DrawDisplay_RGB(Vector2 centre, float scale, SimChip simSource)
		{
			const int pixelsPerRow = 16;
			const float borderFrac = 0.95f;
			const float pixelSizeT = 0.925f;
			const float inv15 = 1f / 15f;

			Draw.Quad(centre, Vector2.one * scale, Color.black);
			float size = scale * borderFrac;
			float pixelSize = size / pixelsPerRow;
			float startX = centre.x - size * 0.5f + pixelSize * 0.5f;
			float startY = centre.y - size * 0.5f + pixelSize * 0.5f;
			Vector2 pixelDrawSize = Vector2.one * (pixelSize * pixelSizeT);
			Color col = ColHelper.MakeCol(0.1f);
			uint[] state = simSource?.InternalState;

			for (int y = 0; y < 16; y++)
			{
				float py = startY + pixelSize * y;
				int rowBase = y << 4;
				for (int x = 0; x < 16; x++)
				{
					if (state != null)
					{
						uint pixelState = state[rowBase | x];
						col = new Color((pixelState & 0xFu) * inv15, ((pixelState >> 4) & 0xFu) * inv15, ((pixelState >> 8) & 0xFu) * inv15);
					}

					Draw.Quad(new Vector2(startX + pixelSize * x, py), pixelDrawSize, col);
				}
			}

			return Bounds2D.CreateFromCentreAndSize(centre, Vector2.one * scale);
		}

		static readonly float[] Lut4Bit =
		{
			0f / 15f, 1f / 15f, 2f / 15f, 3f / 15f,
			4f / 15f, 5f / 15f, 6f / 15f, 7f / 15f,
			8f / 15f, 9f / 15f, 10f / 15f, 11f / 15f,
			12f / 15f, 13f / 15f, 14f / 15f, 15f / 15f
		};

		// Fast horizontal RLE-merged 64x64 12-bit RGB display (skips black pixels; origin (0,0) = bottom-left)
		public static Bounds2D DrawDisplay_RGB_64x64(Vector2 centre, float scale, SimChip simSource)
		{
			const int widthPx = 64;
			const int heightPx = 64;
			const float borderFrac = 0.97f;

			Draw.Quad(centre, Vector2.one * scale, Color.black);
			float size = scale * borderFrac;
			uint[] state = simSource?.InternalState;

			if (state == null || state.Length < 4096)
			{
				// Preview / customization placeholder
				Draw.Quad(centre, Vector2.one * size, ColHelper.MakeCol(0.08f));
				Draw.QuadOutline(centre, Vector2.one * size, size * 0.01f, ColHelper.MakeCol(0.18f));
				return Bounds2D.CreateFromCentreAndSize(centre, Vector2.one * scale);
			}

			float pixelSize = size / widthPx;
			float leftEdge = centre.x - size * 0.5f;
			float startY = centre.y - size * 0.5f + pixelSize * 0.5f;
			float[] lut = Lut4Bit;

			for (int y = 0; y < heightPx; y++)
			{
				int rowBase = y << 6;
				float py = startY + pixelSize * y;
				int x = 0;
				while (x < widthPx)
				{
					uint c = state[rowBase | x] & 0xFFFu;
					if (c == 0u)
					{
						x++;
						continue;
					}

					int runStart = x;
					x++;
					while (x < widthPx && (state[rowBase | x] & 0xFFFu) == c) x++;

					float runW = (x - runStart) * pixelSize;
					float cx = leftEdge + (runStart * pixelSize) + runW * 0.5f;
					Color col = new(lut[c & 0xFu], lut[(c >> 4) & 0xFu], lut[(c >> 8) & 0xFu]);
					Draw.Quad(new Vector2(cx, py), new Vector2(runW, pixelSize), col);
				}
			}

			return Bounds2D.CreateFromCentreAndSize(centre, Vector2.one * scale);
		}

		// Fast word-skipping + horizontal RLE-merged 128x64 1-bit monochrome display (2:1 aspect; origin (0,0) = bottom-left)
		public static Bounds2D DrawDisplay_Dot_128x64(Vector2 centre, float scale, SimChip simSource)
		{
			const int widthPx = 128;
			const int heightPx = 64;
			const float borderFrac = 0.97f;

			Vector2 outerSize = new(scale, scale * 0.5f);
			Draw.Quad(centre, outerSize, Color.black);
			float drawW = outerSize.x * borderFrac;
			float drawH = outerSize.y * borderFrac;
			uint[] state = simSource?.InternalState;

			if (state == null || state.Length < 256)
			{
				// Preview / customization placeholder
				Draw.Quad(centre, new Vector2(drawW, drawH), ColHelper.MakeCol(0.08f));
				Draw.QuadOutline(centre, new Vector2(drawW, drawH), drawH * 0.015f, ColHelper.MakeCol(0.18f));
				return Bounds2D.CreateFromCentreAndSize(centre, outerSize);
			}

			float pixelW = drawW / widthPx;
			float pixelH = drawH / heightPx;
			float leftEdge = centre.x - drawW * 0.5f;
			float startY = centre.y - drawH * 0.5f + pixelH * 0.5f;

			for (int y = 0; y < heightPx; y++)
			{
				int rowWord = y << 2;
				uint w0 = state[rowWord];
				uint w1 = state[rowWord + 1];
				uint w2 = state[rowWord + 2];
				uint w3 = state[rowWord + 3];
				if ((w0 | w1 | w2 | w3) == 0u) continue;

				float py = startY + pixelH * y;
				int runStart = -1;

				for (int wi = 0; wi < 4; wi++)
				{
					uint word = wi == 0 ? w0 : (wi == 1 ? w1 : (wi == 2 ? w2 : w3));
					int baseX = wi << 5;
					if (word == 0u)
					{
						if (runStart >= 0)
						{
							float runW = (baseX - runStart) * pixelW;
							Draw.Quad(new Vector2(leftEdge + runStart * pixelW + runW * 0.5f, py), new Vector2(runW, pixelH), Color.white);
							runStart = -1;
						}
						continue;
					}
					if (word == 0xFFFFFFFFu)
					{
						if (runStart < 0) runStart = baseX;
						continue;
					}

					for (int b = 0; b < 32; b++)
					{
						bool on = ((word >> b) & 1u) != 0u;
						if (on)
						{
							if (runStart < 0) runStart = baseX + b;
						}
						else if (runStart >= 0)
						{
							int endX = baseX + b;
							float runW = (endX - runStart) * pixelW;
							Draw.Quad(new Vector2(leftEdge + runStart * pixelW + runW * 0.5f, py), new Vector2(runW, pixelH), Color.white);
							runStart = -1;
						}
					}
				}

				if (runStart >= 0)
				{
					float runW = (widthPx - runStart) * pixelW;
					Draw.Quad(new Vector2(leftEdge + runStart * pixelW + runW * 0.5f, py), new Vector2(runW, pixelH), Color.white);
				}
			}

			return Bounds2D.CreateFromCentreAndSize(centre, outerSize);
		}

		public static Bounds2D DrawDisplay_Dot(Vector2 centre, float scale, SimChip simSource)
		{
			const int pixelsPerRow = 16;
			const float borderFrac = 0.95f;
			const float pixelSizeT = 0.925f;

			Draw.Quad(centre, Vector2.one * scale, Color.black);
			float size = scale * borderFrac;
			float pixelSize = size / pixelsPerRow;
			float startX = centre.x - size * 0.5f + pixelSize * 0.5f;
			float startY = centre.y - size * 0.5f + pixelSize * 0.5f;
			float radius = pixelSize * pixelSizeT * 0.5f;
			Color col = ColHelper.MakeCol(0.1f);
			uint[] state = simSource?.InternalState;

			for (int y = 0; y < 16; y++)
			{
				float py = startY + pixelSize * y;
				int rowBase = y << 4;
				for (int x = 0; x < 16; x++)
				{
					if (state != null)
					{
						uint pixelState = state[rowBase | x];
						col = new Color(pixelState, pixelState, pixelState);
					}

					Draw.Point(new Vector2(startX + pixelSize * x, py), radius, col);
				}
			}

			return Bounds2D.CreateFromCentreAndSize(centre, Vector2.one * scale);
		}

		public static Bounds2D DrawDisplay_SevenSegment(Vector2 centre, float scale, int A, int B, int C, int D, int E, int F, int G)
		{
			const float targetHeightAspect = 1.75f;
			const float segmentThicknessFac = 0.165f;
			const float segmentVerticalSpacingFac = 0.07f;
			const float displayInsetFac = 0.2f;

			float boundsWidth = scale;
			float boundsHeight = boundsWidth * targetHeightAspect;
			float segmentThickness = scale * segmentThicknessFac;

			// Width of horizontal segments
			float segmentWidth = boundsWidth - segmentThickness - scale * displayInsetFac;
			// Distance between the centres of the bottom-most and top-most segments
			float segmentRegionHeight = boundsHeight - segmentThickness - scale * displayInsetFac;
			// Height of the vertical segments
			float segmentHeight = segmentRegionHeight / 2 - scale * segmentVerticalSpacingFac;

			Vector2 segmentSizeVertical = new(segmentThickness, segmentHeight);
			Vector2 segmentSizeHorizontal = new(segmentWidth, segmentThickness);
			Vector2 offsetX = Vector2.right * segmentWidth / 2;
			Vector2 offsetY = Vector2.up * segmentRegionHeight / 4;

			Color[] cols = ActiveTheme.SevenSegCols;

			// Draw bounds
			Vector2 boundsSize = new(boundsWidth, boundsHeight);
			Draw.Quad(centre, boundsSize, Color.black);

			// Draw horizontal segments
			Draw.Diamond(centre, new Vector2(segmentWidth, segmentThickness), cols[G]); // mid
			Draw.Diamond(centre + Vector2.up * segmentRegionHeight / 2, segmentSizeHorizontal, cols[A]); // top
			Draw.Diamond(centre - Vector2.up * segmentRegionHeight / 2, segmentSizeHorizontal, cols[D]); // bottom

			// Draw vertical segments
			Draw.Diamond(centre - offsetX + offsetY, segmentSizeVertical, cols[F]); // left top
			Draw.Diamond(centre - offsetX - offsetY, segmentSizeVertical, cols[E]); // left bottom
			Draw.Diamond(centre + offsetX + offsetY, segmentSizeVertical, cols[B]); // right top
			Draw.Diamond(centre + offsetX - offsetY, segmentSizeVertical, cols[C]); // right bottom

			return Bounds2D.CreateFromCentreAndSize(centre, boundsSize);
		}

	public static Bounds2D DrawClickableDisplay(DisplayInstance display, Vector2 posParent, float parentScale, SubChipInstance rootChip, SimChip sim = null)
		{
			Bounds2D bounds = Bounds2D.CreateEmpty();
			Vector2 posLocal = display.Desc.Position;
			Vector2 posWorld = posParent + posLocal * parentScale;
			float scaleWorld = display.Desc.Scale * parentScale;

			bool inBounds = false;
			bool clicked = false;

			// Community-Edit port: interactive displays. Must include isSelected == false handling and
			// NotifyElementUnderMouse while hovered for the click to win over chip dragging.
			if (display.DisplayType == ChipType.Button)
			{
				(bounds, inBounds, clicked) = DrawInteractable_Button(posWorld, scaleWorld, sim);
			}
			else if (display.DisplayType == ChipType.Toggle)
			{
				(bounds, inBounds, clicked) = DrawInteractable_Toggle(posWorld, scaleWorld, sim);
			}
			else if (display.DisplayType == ChipType.DisplayRGBTouch)
			{
				(bounds, inBounds, clicked) = DrawInteractable_RGBTouch(posWorld, scaleWorld, sim);
			}

			if (inBounds)
			{
				InteractionState.NotifyElementUnderMouse(display);
			}

			// Pressing a button/toggle must not leave its chip selected. Go through the controller: flipping IsSelected
			// alone left the chip in SelectedElements (looked deselected but Delete still removed it, and moves
			// treated it as an obstacle to itself).
			if (clicked && rootChip != null && rootChip.IsSelected) controller?.Deselect(rootChip);

			display.LastDrawBounds = bounds;
			return bounds;
		}

		public static (Bounds2D bounds, bool inBounds, bool clicked) DrawInteractable_Button(Vector2 centre, float scale, SimChip chipSource)
		{
			Bounds2D bounds = Bounds2D.CreateFromCentreAndSize(centre, Vector2.one * scale);
			bool inBounds = false;
			bool pressed = false;

			const float buttonSize = 0.875f;
			Color col = ActiveTheme.StateDisconnectedCol;

			if (chipSource != null)
			{
				inBounds = bounds.PointInBounds(InputHelper.MousePosWorld);
				pressed = inBounds && InputHelper.IsMouseHeld(MouseButton.Left) && controller.CanInteractWithButton;
				uint displayColIndex = chipSource.InternalState[0];

				// Engine integration: press state lives in InternalState[0]; the netlist StateOut node
				// drives the output pin (CE wrote the pin directly from the draw loop).
				Simulator.SetButtonPressed(chipSource, pressed);
				col = GetStateColour(pressed, displayColIndex);
			}

			Vector2 buttonDrawSize = Vector2.one * (scale * buttonSize);
			Draw.Quad(centre, Vector2.one * scale, ActiveTheme.DevPinHandle);
			Draw.Quad(centre, buttonDrawSize, col);

			return (bounds, inBounds, pressed);
		}

		public static (Bounds2D bounds, bool inBounds, bool clicked) DrawInteractable_Toggle(Vector2 centre, float scale, SimChip chipSource)
		{
			Vector2 ratio = new Vector2(1f, 2.5f);
			const float switchHorizontalDrawRatio = 0.875f;
			Bounds2D bounds = Bounds2D.CreateFromCentreAndSize(centre, ratio * scale);

			bool inBounds = false;
			bool gettingClicked = false;

			int switchHeadPos = 1;

			if (chipSource != null)
			{
				inBounds = bounds.PointInBounds(InputHelper.MousePosWorld);
				gettingClicked = inBounds && InputHelper.IsMouseDownThisFrame(MouseButton.Left) && controller.CanInteractWithButton;
				bool currentState = (chipSource.InternalState[0] & 1u) == 1u;

				// Engine integration: flip through the Simulator API so the netlist StateOut node re-evaluates
				bool nextState = currentState;
				if (gettingClicked)
				{
					Simulator.ToggleSimChipState(chipSource);
					nextState = !currentState;
					Project.ActiveProject.NotifyToggleStateChanged(chipSource);
				}

				switchHeadPos = nextState ? -1 : 1;
			}

			const float toggleSize = 1f;
			Color col = ActiveTheme.StateDisconnectedCol;

			Vector2 toggleDrawSize = ratio * (scale * toggleSize);
			Vector2 switchDrawSize = switchHorizontalDrawRatio * scale * toggleSize * Vector2.one;
			Vector2 innerSwitchDrawSize = switchDrawSize * 0.775f;

			float verticalOffset = (toggleDrawSize.y / 2 - (switchDrawSize.y / switchHorizontalDrawRatio) / 2) * switchHeadPos;

			Draw.Quad(centre, toggleDrawSize, col);
			Draw.Quad(centre + Vector2.up * verticalOffset, switchDrawSize, ActiveTheme.BackgroundCol);
			Draw.Quad(centre + Vector2.up * verticalOffset, innerSwitchDrawSize, ActiveTheme.DevPinHandleHighlighted);

			return (bounds, inBounds, gettingClicked);
		}

		public static (Bounds2D bounds, bool inBounds, bool clicked) DrawInteractable_RGBTouch(Vector2 centre, float scale, SimChip chipSource)
		{
			Bounds2D bounds = Bounds2D.CreateFromCentreAndSize(centre, Vector2.one * scale);
			bool pressed = false;
			bool inBounds = false;
			const int pixelsPerRow = 16;
			const float borderFrac = 0.95f;
			const float pixelSizeT = 0.925f;
			// Draw background
			Draw.Quad(centre, Vector2.one * scale, Color.black);
			float size = scale * borderFrac;

			bool useSim = chipSource != null;

			Vector2 bottomLeft = centre - Vector2.one * size / 2;
			float pixelSize = size / pixelsPerRow;
			Vector2 pixelDrawSize = Vector2.one * (pixelSize * pixelSizeT);
			Color col = ColHelper.MakeCol(0.1f);
			uint? addr = null;

			const int touchAddrIndex = 256 * 2 + 1;
			const int touchedFlagIndex = 256 * 2 + 2;

			for (int y = 0; y < 16; y++)
			{
				for (int x = 0; x < 16; x++)
				{
					int address = y * 16 + x;
					if (useSim)
					{
						uint pixelState = chipSource.InternalState[address];
						float red = Unpack4BitColChannel(pixelState);
						float green = Unpack4BitColChannel(pixelState >> 4);
						float blue = Unpack4BitColChannel(pixelState >> 8);
						col = new Color(red, green, blue);
					}
					else
					{
						float shade = ((x + y) % 2 == 0) ? 0.16f : 0.1f;
						col = ColHelper.MakeCol(shade);
					}

					Vector2 pixelCentre = bottomLeft + new Vector2(x + 0.5f, y + 0.5f) * pixelSize;
					Draw.Quad(pixelCentre, pixelDrawSize, col);

					if (useSim)
					{
						Bounds2D pixelBounds = Bounds2D.CreateFromCentreAndSize(pixelCentre, Vector2.one * pixelSize);
						if (pixelBounds.PointInBounds(InputHelper.MousePosWorld))
						{
							inBounds = true;
							bool mouseHeld = InputHelper.IsMouseHeld(MouseButton.Left) && controller.CanInteractWithButton;
							if (mouseHeld)
							{
								pressed = true;
								if (addr == null) addr = (uint)address;
							}
						}
					}
				}
			}

			if (useSim)
			{
				// Engine integration: touch state lives in InternalState tail words; the netlist RgbTouch
				// node drives the TOUCH POS / TOUCHED output pins from them. Schedule the node so the
				// outputs refresh this frame (external-dirty queue is thread-safe).
				chipSource.InternalState[touchAddrIndex] = addr == null ? 0xFFFFu : addr.Value;
				chipSource.InternalState[touchedFlagIndex] = pressed ? 1u : 0u;
				Simulator.NotifyChipInternalStateChanged(chipSource);
			}

			return (bounds, inBounds, pressed);

			float Unpack4BitColChannel(uint raw)
			{
				return (raw & 0b1111) / 15f;
			}
		}

		public static Bounds2D DrawDisplay_LED(Vector2 centre, float scale, Color col)
		{
			const float pixelSizeT = 0.975f;
			Vector2 pixelDrawSize = Vector2.one * (scale * pixelSizeT);
			
			Draw.Quad(centre, Vector2.one * scale, Color.black);
			Draw.Quad(centre, pixelDrawSize, col);
			
			return Bounds2D.CreateFromCentreAndSize(centre, Vector2.one * scale);
		}

		public static void DrawDevPin(DevPinInstance devPin)
		{
			if (devPin.BitCount == PinBitCount.Bit1)
			{
				Draw1BitDevPin(devPin);
			}
			else
			{
				DrawMultiBitDevPin(devPin);
			}
		}

		public static void Draw1BitDevPin(DevPinInstance devPin)
		{
			// Line between state display and pin
			Draw.Line(devPin.StateDisplayPosition, devPin.PinPosition, 0.03f, Color.black);

			// ---- State indicator circle ----
			// Toggle state on mouse down
			bool mouseOverStateIndicator = devPin.PointIsInStateIndicatorBounds(InputHelper.MousePosWorld);
			bool interactingWithStateDisplay = mouseOverStateIndicator && devPin.IsInputPin && controller.CanInteractWithPinStateDisplay;
			Color stateCol = devPin.Pin.GetStateCol(0, interactingWithStateDisplay, canEditViewedChip);

			// Highlight on hover and toggle on mouse down
			if (interactingWithStateDisplay)
			{
				InteractionState.NotifyUnspecifiedElementUnderMouse();
				if (InputHelper.IsMouseDownThisFrame(MouseButton.Left))
				{
					controller.ToggleDevPinState(devPin, 0);
				}
			}

			Draw.Point(devPin.StateDisplayPosition, DevPinStateDisplayRadius + DevPinStateDisplayOutline, ColHelper.Darken(stateCol, 1.25f));
			Draw.Point(devPin.StateDisplayPosition, DevPinStateDisplayRadius, stateCol);

			// Draw pin and handle
			DrawPin(devPin.Pin);
			DrawPinHandle(devPin, devPin.HandlePosition, devPin.GetHandleSize());
		}

		public static void DrawMultiBitDevPin(DevPinInstance devPin)
		{
			// Line between state display and pin
			Draw.Line(devPin.StateDisplayPosition, devPin.PinPosition, 0.03f, Color.black);

			// ---- State indicator grid ----
			Vector2Int stateGridDim = devPin.StateGridDimensions;

			const float squareDisplayScaleT = 0.9f;
			Vector2 squareDisplaySize = Vector2.one * (MultiBitPinStateDisplaySquareSize * squareDisplayScaleT);
			Vector2 inputGridSize = devPin.StateGridSize;
			Vector2 inputGridSizeWithoutOutline = inputGridSize - Vector2.one * DevPinStateDisplayOutline;
			Vector2 centre = devPin.StateDisplayPosition;

			Vector2 topLeft = new(centre.x - inputGridSizeWithoutOutline.x / 2, centre.y + inputGridSizeWithoutOutline.y / 2);
			Draw.Quad(centre, inputGridSize, Color.black);
			int currBitIndex = (int)devPin.BitCount - 1;

			bool mouseOverStateGrid = InputHelper.MouseInsideBounds_World(centre, inputGridSize);
			bool isInteractable = controller.CanInteractWithPinStateDisplay && devPin.IsInputPin;

			// If mouse over state grid, register it so that player can't draw selection box here (annoying when trying to toggle states)
			// (individual toggles are tested for mouse input below, but this is a catch-all for when mouse is in gap in between)
			if (mouseOverStateGrid && isInteractable) InteractionState.NotifyUnspecifiedElementUnderMouse();

			for (int y = 0; y < stateGridDim.y; y++)
			{
				for (int x = 0; x < stateGridDim.x; x++)
				{
					Vector2 pos = topLeft + MultiBitPinStateDisplaySquareSize * new Vector2(x + 0.5f, -(y + 0.5f));

					// Custom widths (9-15, 17-31) do not fill the last row exactly; the spare cell has no
					// bit behind it. Drawing it produced a phantom square showing bit -1 (a wrap-around
					// bit via the negative shift), so skip it entirely.
					if (currBitIndex < 0)
					{
						currBitIndex--;
						continue;
					}

					// Highlight on hover, toggle on press
					bool mouseOverStateToggle = InputHelper.MouseInsideBounds_World(pos, squareDisplaySize);
					bool isInteractingWithStateDisplay = mouseOverStateToggle && isInteractable;
					Color stateCol = devPin.Pin.GetStateCol(currBitIndex, isInteractingWithStateDisplay, canEditViewedChip);

					if (isInteractingWithStateDisplay)
					{
						InteractionState.NotifyUnspecifiedElementUnderMouse();

						if (InputHelper.IsMouseDownThisFrame(MouseButton.Left))
						{
							controller.ToggleDevPinState(devPin, currBitIndex);
						}
					}

					Draw.Quad(pos, squareDisplaySize, stateCol);
					currBitIndex--;
				}
			}

			// Draw pin and handle
			DrawPin(devPin.Pin);
			DrawPinHandle(devPin, devPin.HandlePosition, devPin.GetHandleSize());
		}


		static void DrawPinHandle(IInteractable item, Vector2 pos, Vector2 size)
		{
			// ---- Movement handle ----
			bool mouseOverHandle = InputHelper.MouseInsideBounds_World(pos, size);
			bool isInteracting = mouseOverHandle && (controller.CanInteractWithPinHandle || InteractionState.ElementUnderMousePrevFrame == item);
			Color handleCol = isInteracting ? ActiveTheme.DevPinHandleHighlighted : ActiveTheme.DevPinHandle;
			Draw.Quad(pos, size, handleCol);

			if (isInteracting)
			{
				InteractionState.NotifyElementUnderMouse(item);
			}
		}

		public static void DrawWire(WireInstance wire)
		{
			if (wire.bitCount == PinBitCount.Bit1)
			{
				DrawSingleBitWire(wire);
			}
			else
			{
				DrawMultiBitWire(wire);
			}
		}

		// Wire should be highlighted if mouse is over it or if in edit mode
		static bool ShouldHighlightWire(WireInstance wire)
		{
			if (InteractionState.MouseIsOverUI) return false;
			if (wire == controller.wireToEdit) return true;

			if (InteractionState.ElementUnderMousePrevFrame is WireInstance wireUnderMouse && wire == wireUnderMouse)
			{
				if (controller.IsCreatingWire)
				{
					return controller.CanCompleteWireConnection(wire, out PinInstance _);
				}

				return true;
			}

			return false;
		}

		static void DrawSingleBitWire(WireInstance wire)
		{
			bool highlightWire = ShouldHighlightWire(wire);
			float thickness = highlightWire ? WireHighlightedThickness : WireThickness;

			Vector2 mousePos = InputHelper.MousePosWorld;
			const float highlightDstThreshold = WireHighlightedThickness + (WireHighlightedThickness - WireThickness) * 0.8f;
			const float sqrDstThreshold = highlightDstThreshold * highlightDstThreshold;
			bool canInteract = controller.CanInteractWithWire(wire);

			int ptCount = wire.WirePointCount;
			WireInstance.BitWire bw = wire.BitWires[0];
			if (!wire.TryReuseCachedLayout(WireThickness, out Vector2 startPos, out Vector2 endPos) || bw.Points.Length != ptCount)
			{
				if (bw.Points.Length != ptCount) bw.Points = new Vector2[ptCount];
				Vector2[] pts = bw.Points;
				float minX = float.MaxValue, minY = float.MaxValue;
				float maxX = float.MinValue, maxY = float.MinValue;

				for (int i = 0; i < ptCount; i++)
				{
					Vector2 p = i == 0 ? startPos : (i == ptCount - 1 ? endPos : wire.GetWirePoint(i));
					pts[i] = p;
					if (p.x < minX) minX = p.x;
					if (p.y < minY) minY = p.y;
					if (p.x > maxX) maxX = p.x;
					if (p.y > maxY) maxY = p.y;
				}

				const float pad = WireHighlightedThickness * 2f;
				wire.CommitCachedLayout(WireThickness, startPos, endPos, new Vector2(minX - pad, minY - pad), new Vector2(maxX + pad, maxY + pad));
			}

			if (!IsBoxVisible(wire.CachedBoundsMin, wire.CachedBoundsMax)) return;

			bool checkMouse = canInteract
				&& mousePos.x >= wire.CachedBoundsMin.x - highlightDstThreshold && mousePos.x <= wire.CachedBoundsMax.x + highlightDstThreshold
				&& mousePos.y >= wire.CachedBoundsMin.y - highlightDstThreshold && mousePos.y <= wire.CachedBoundsMax.y + highlightDstThreshold;

			Color col = wire.GetColour(0);
			float interactSqrDst = WireDrawer.DrawWireStraightCulled(bw.Points, thickness, col, mousePos, checkMouse, highlightDstThreshold, viewMin, viewMax);

			// Draw connection point (if connects to wire)
			if (wire.ConnectedWire != null)
			{
				Vector2 connectionPoint = wire.SourceConnectionInfo.IsConnectedAtWire ? bw.Points[0] : bw.Points[ptCount - 1];
				float radius = highlightWire ? 0.07f : 0.06f;
				Draw.Point(connectionPoint, radius, col);
			}

			if (checkMouse && interactSqrDst < sqrDstThreshold)
			{
				InteractionState.NotifyElementUnderMouse(wire);
			}
		}

		static void DrawMultiBitWire(WireInstance wire)
		{
			float thickness = ShouldHighlightWire(wire) ? WireHighlightedThickness : WireThickness;

			Vector2 mousePos = InputHelper.MousePosWorld;
			const float highlightDstThreshold = WireHighlightedThickness + (WireHighlightedThickness - WireThickness) * 0.8f;
			const float sqrDstThreshold = highlightDstThreshold * highlightDstThreshold;
			bool canInteract = controller.CanInteractWithWire(wire);

			// Community-Edit (slim wide wires): 16/32-bit wires draw every other strand, spaced so the
			// visible bundle matches the width of an 8-bit wire.
			int strandStride = (int)wire.bitCount >= 16 ? 2 : 1;
			WireLayoutHelper.CreateMultiBitWireLayout(wire.BitWires, wire, WireThickness, strandStride);

			if (!IsBoxVisible(wire.CachedBoundsMin, wire.CachedBoundsMax)) return;

			bool checkMouse = canInteract
				&& mousePos.x >= wire.CachedBoundsMin.x - highlightDstThreshold && mousePos.x <= wire.CachedBoundsMax.x + highlightDstThreshold
				&& mousePos.y >= wire.CachedBoundsMin.y - highlightDstThreshold && mousePos.y <= wire.CachedBoundsMax.y + highlightDstThreshold;

			WireInstance.BitWire[] bitWires = wire.BitWires;
			int numVisibleStrands = (bitWires.Length + strandStride - 1) / strandStride;
			for (int v = 0; v < numVisibleStrands; v++)
			{
				int bitIndex = v * strandStride;
				Color col = wire.GetColour(bitIndex, v);
				float sqrInteractDst = WireDrawer.DrawWireStraightCulled(bitWires[bitIndex].Points, thickness, col, mousePos, checkMouse, highlightDstThreshold, viewMin, viewMax);
				if (checkMouse && sqrInteractDst < sqrDstThreshold)
				{
					InteractionState.NotifyElementUnderMouse(wire);
					checkMouse = false; // already registered this wire
				}
			}

			// Community-Edit: optionally display the wire thickness (bit width) as a number below the wire
			if (Project.ActiveProject.description.Prefs_WireThicknessDisplayMode == 1)
			{
				Vector2 labelBottomLeft = wire.CachedBoundsMin + new Vector2(0, -0.6f);
				if (IsBoxVisible(labelBottomLeft, wire.CachedBoundsMax))
				{
					float labelCentreX = (wire.CachedBoundsMin.x + wire.CachedBoundsMax.x) * 0.5f;
					Vector2 labelCentre = new(labelCentreX, wire.CachedBoundsMin.y - 0.14f);
					Draw.Text(FontBold, wire.WidthLabel, FontSizePinLabel, labelCentre, Anchor.TextFirstLineCentre, Color.white * 0.7f);
				}
			}
		}

		static void DrawWireEditPoints(WireInstance wire)
		{
			// Wire edit points
			if (wire == null) return;
			if (!controller.isMovingWireEditPoint) controller.wireEditPointIndex = -1;
			controller.wireEditCanInsertPoint = false;
			bool canInteract = controller.CanInteractWithWire(wire);

			// Can't edit first and last point in wire (unless that point connects to another wire instead of a pin)
			int startIndex = wire.SourceConnectionInfo.IsConnectedAtWire ? 0 : 1;
			int endIndex = wire.TargetConnectionInfo.IsConnectedAtWire ? wire.WirePointCount - 1 : wire.WirePointCount - 2;

			const float r = 0.07f;
			const float rBG = r + 0.02f;

			for (int i = startIndex; i <= endIndex; i++)
			{
				Vector2 p = wire.GetWirePoint(i);
				// Mouse over (but ignore if already moving another point)
				bool highlighted = (InputHelper.MousePosWorld - p).sqrMagnitude < rBG * rBG && !controller.isMovingWireEditPoint;
				// Currently moving this point (mouse may not be over due to snapping, etc)
				highlighted |= controller.wireToEdit != null && controller.wireEditPointIndex == i;
				highlighted &= canInteract;

				Color editPointCol = highlighted ? wire.SourcePin.GetColHigh() : wire.SourcePin.GetColLow();

				Draw.Point(p, rBG, Color.white);
				Draw.Point(p, r, editPointCol);

				if (highlighted)
				{
					InteractionState.NotifyUnspecifiedElementUnderMouse();
					controller.wireEditPointIndex = i;
				}
			}

			// If no highlighted point, and mouse over wire, then draw insertion point
			if (controller.wireEditPointIndex == -1 && InteractionState.ElementUnderMouse == wire && canInteract)
			{
				const float insertionPointDisplayRadius = 0.04f;
				(Vector2 insertionPoint, int segmentIndex) = WireLayoutHelper.GetClosestPointOnWire(wire, InputHelper.MousePosWorld);
				float dstFromExistingPoint = Mathf.Min((insertionPoint - wire.GetWirePoint(segmentIndex)).magnitude, (insertionPoint - wire.GetWirePoint(segmentIndex + 1)).magnitude);
				if (dstFromExistingPoint > rBG)
				{
					controller.wireEditCanInsertPoint = true;
					Draw.Point(insertionPoint, insertionPointDisplayRadius, Color.white);
				}
			}
		}

		static void DrawPin(PinInstance pin)
		{
			if (pin.bitCount == PinBitCount.Bit1)
			{
				DrawSingleBitPin(pin);
			}
			else
			{
				DrawMultiBitPin(pin);
			}
		}

		static void DrawSingleBitPin(PinInstance pin)
		{
			Vector2 pinPos = pin.GetWorldPos();
			Vector2 pinSelectionBoundsPos = pinPos + pin.ForwardDir * 0.02f;
			float pinSelectionBoundsRadius = PinRadius + 0.015f;

			bool mouseOverPin = !InteractionState.MouseIsOverUI && InputHelper.MouseInsidePoint_World(pinSelectionBoundsPos, pinSelectionBoundsRadius);

			if (mouseOverPin) InteractionState.NotifyElementUnderMouse(pin);
			bool canInteract = controller.CanInteractWithPin;

			Color pinCol = mouseOverPin && canInteract ? ActiveTheme.PinHighlightCol : ActiveTheme.PinCol;
			// If hovering over pin while creating a wire, colour should indicate whether it is a valid connection
			if (mouseOverPin && canInteract && controller.IsCreatingWire && !controller.CanCompleteWireConnection(pin))
			{
				pinCol = ActiveTheme.PinInvalidCol;
			}

			// Community-Edit port (moving pins): pin being dragged to an invalid (overlapping) spot is drawn red
			if (CustomizationSceneDrawer.isDraggingPin && CustomizationSceneDrawer.selectedPin == pin && !CustomizationSceneDrawer.isPinPositionValid)
			{
				pinCol = Color.red;
			}

			Draw.Point(pinPos, PinRadius, pinCol);
		}

		static void DrawMultiBitPin(PinInstance pin)
		{
			Vector2 pinPos = pin.GetWorldPos();

			// Community-Edit port (moving pins): pins on top/bottom faces render as horizontal bars
			bool isHorizontal = pin.face == 0 || pin.face == 2;
			float pinWidth = PinRadius * 2 * 0.95f;
			float pinHeight = SubChipInstance.PinHeightFromBitCount(pin.bitCount);
			Vector2 pinSize = isHorizontal ? new Vector2(pinHeight, pinWidth) : new Vector2(pinWidth, pinHeight);

			// Determine direction for selection offset (used for mouse interaction)
			Vector2 offsetDir = Vector2.zero;
			switch (pin.face)
			{
				case 1: offsetDir = Vector2.left; break;  // right face
				case 3: offsetDir = Vector2.right; break; // left face
			}

			Vector2 pinSelectionBoundsPos = pinPos + offsetDir * 0.02f;

			bool mouseOverPin = !InteractionState.MouseIsOverUI && InputHelper.MouseInsideBounds_World(pinSelectionBoundsPos, pinSize);

			if (mouseOverPin) InteractionState.NotifyElementUnderMouse(pin);
			bool canInteract = controller.CanInteractWithPin;

			Color pinCol = mouseOverPin && canInteract ? ActiveTheme.PinHighlightCol : ActiveTheme.PinCol;
			// If hovering over pin while creating a wire, colour should indicate whether it is a valid connection
			if (mouseOverPin && canInteract && controller.IsCreatingWire && !controller.CanCompleteWireConnection(pin))
			{
				pinCol = ActiveTheme.PinInvalidCol;
			}

			// Community-Edit port (moving pins): pin being dragged to an invalid (overlapping) spot is drawn red
			if (CustomizationSceneDrawer.isDraggingPin && CustomizationSceneDrawer.selectedPin == pin && !CustomizationSceneDrawer.isPinPositionValid)
			{
				pinCol = Color.red;
			}

			Draw.Quad(pinPos, pinSize, pinCol);
		}

		public static void DrawGrid(Color gridCol)
		{
			float thickness = GridThickness;

			Camera cam = InputHelper.WorldCam;
			float screenHalfHeight = cam.orthographicSize;
			float screenHalfWidth = cam.orthographicSize * cam.aspect;
			Vector2 worldCentre = cam.transform.position;

			float left = ToGrid(-screenHalfWidth + worldCentre.x, GridSize) - GridSize;
			float right = ToGrid(screenHalfWidth + worldCentre.x, GridSize) + GridSize;
			float top = ToGrid(screenHalfHeight + worldCentre.y, GridSize) + GridSize;
			float bottom = ToGrid(-screenHalfHeight + worldCentre.y, GridSize) - GridSize;

			int skip = cam.orthographicSize < 8 ? 1 : cam.orthographicSize < 32 ? 4 : 16;
			float step = GridSize * skip;
			float startX = Mathf.Floor(left / step) * step;
			float startY = Mathf.Floor(bottom / step) * step;

			for (float px = startX; px < right; px += step)
			{
				Draw.Line(new Vector2(px, bottom), new Vector2(px, top), thickness, gridCol);
			}

			for (float py = startY; py < top; py += step)
			{
				Draw.Line(new Vector2(left, py), new Vector2(right, py), thickness, gridCol);
			}

			return;

			static float ToGrid(float v, float gridSize)
			{
				int intV = (int)(v / gridSize);
				return intV * gridSize;
			}
		}

		static int WireOrderCompare(WireInstance a, WireInstance b) => a.drawOrder.CompareTo(b.drawOrder);

		static int WireDrawOrder(WireInstance wire)
		{
			// Wire in placement mode should be drawn on top of all other wires
			if (!wire.IsFullyConnected) return int.MaxValue;

			if (wire == controller.wireToEdit) return int.MaxValue - 1;

			// Bus wires should be drawn on top of regular wires
			if (wire.IsBusWire) return int.MaxValue - 2;

			// Draw wires carrying high signal above those carrying low signal (for single bit wires)
			bool wireIsHigh = wire.bitCount == PinBitCount.Bit1 && PinState.FirstBitHigh(wire.SourcePin.State);
			int drawPriority_signalHigh = wireIsHigh ? 1000 : 0;

			// Draw multi-bit wires above single bit wires
			int drawPriority_bitCount = (int)wire.bitCount * 1000;

			// If a wire is connected to another wire, it should be drawn beneath it
			// (mainly important for multi-bit wires, since these look strange otherwise)
			int drawPriority_childWire = -wire.ConnectedWireRecursionDepth;

			return (drawPriority_childWire + drawPriority_signalHigh + drawPriority_bitCount) * 100 + wire.spawnOrder;
		}
	}
}