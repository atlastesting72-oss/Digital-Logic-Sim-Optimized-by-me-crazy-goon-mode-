using System;
using DLS.Description;
using DLS.Simulation;
using Seb.Helpers;
using Seb.Types;
using UnityEngine;
using static DLS.Graphics.DrawSettings;

namespace DLS.Game
{
	public class DevPinInstance : IMoveable
	{
		public readonly PinBitCount BitCount;
		public readonly char[] decimalDisplayCharBuffer = new char[16];

		// Size/Layout info
		public readonly Vector2 faceDir;

		public readonly bool IsInputPin;
		public readonly string Name;
		public readonly PinInstance Pin;
		public readonly Vector2Int StateGridDimensions;
		public readonly Vector2 StateGridSize;

		public PinValueDisplayMode pinValueDisplayMode;

		public DevPinInstance(PinDescription pinDescription, bool isInput)
		{
			Name = pinDescription.Name;
			ID = pinDescription.ID;
			IsInputPin = isInput;
			Position = pinDescription.Position;
			BitCount = pinDescription.BitCount;

			Pin = new PinInstance(pinDescription, new PinAddress(ID, 0), this, isInput);
			pinValueDisplayMode = pinDescription.ValueDisplayMode;

			// Calculate layout info
			faceDir = new Vector2(IsInputPin ? 1 : -1, 0);
			StateGridDimensions = DimensionsForBitCount((int)BitCount);
			StateGridSize = BitCount == PinBitCount.Bit1
				? Vector2.one * (DevPinStateDisplayRadius * 2 + DevPinStateDisplayOutline * 2)
				: (Vector2)StateGridDimensions * MultiBitPinStateDisplaySquareSize + Vector2.one * DevPinStateDisplayOutline;
		}

		// Grid dimensions (bits laid out MSB-first, row-major) for a pin of the given width.
		// Kept in one place so the chip layout can reserve the right amount of vertical space.
		// 1-bit: single dot. Everything wider: 2 rows, square-ish columns.
		//   4 -> 2x2, 8 -> 4x2, 16 -> 8x2, 32 -> 16x2, odd widths -> 2 rows with a partly filled last row.
		public static Vector2Int DimensionsForBitCount(int bitCount)
		{
			if (bitCount <= 1) return new Vector2Int(1, 1);
			int rows = 2;
			int cols = (bitCount + rows - 1) / rows;
			return new Vector2Int(cols, rows);
		}

		// Height (world units) of the drawn state grid / handle for a given bit count. Every wider-than-1
		// pin uses a 2-row grid, so this is the same for 4/8/16/32-bit pins; it is the vertical space the
		// dev pin occupies on the canvas.
		public static float VisualHeightForBitCount(PinBitCount bitCount)
		{
			if (bitCount == PinBitCount.Bit1) return DevPinStateDisplayRadius * 2 + DevPinStateDisplayOutline * 2;
			return DimensionsForBitCount((int)bitCount).y * MultiBitPinStateDisplaySquareSize + DevPinStateDisplayOutline;
		}

		public Vector2 HandlePosition => Position;
		public Vector2 StateDisplayPosition => HandlePosition + faceDir * (DevPinHandleWidth / 2 + StateGridSize.x / 2 + 0.065f);

		public Vector2 PinPosition
		{
			get
			{
				// Community-Edit polish: connector distance scales with the selector's actual width so it
				// sits just past the selector's outer edge (the fixed grid-unit offsets assumed the old
				// 4-column selectors and landed mid-panel for the wide 2-row layouts).
				// 1/4-bit and 8-bit keep their original offsets (selectors unchanged).
				float connectorDst = BitCount switch
				{
					PinBitCount.Bit1 or PinBitCount.Bit4 => GridSize * 6,
					PinBitCount.Bit8 => GridSize * 9,
					_ => DevPinHandleWidth / 2 + 0.065f + StateGridSize.x + 0.1385f
				};
				return HandlePosition + faceDir * connectorDst;
			}
		}


		public Vector2 Position { get; set; }
		public Vector2 MoveStartPosition { get; set; }
		public Vector2 StraightLineReferencePoint { get; set; }
		public int ID { get; }

		public bool IsSelected { get; set; }
		public bool HasReferencePointForStraightLineMovement { get; set; }
		public bool IsValidMovePos { get; set; }

		public Bounds2D SelectionBoundingBox => CreateBoundingBox(SelectionBoundsPadding);

		public Bounds2D BoundingBox => CreateBoundingBox(0);


		public Vector2 SnapPoint => Pin.GetWorldPos();

		public bool ShouldBeIncludedInSelectionBox(Vector2 selectionCentre, Vector2 selectionSize)
		{
			Bounds2D selfBounds = SelectionBoundingBox;
			return Maths.BoxesOverlap(selectionCentre, selectionSize, selfBounds.Centre, selfBounds.Size);
		}

		// Raw combined bit states (0-15 from State, 16-31 from StateHi) with tri flags discarded
		public uint GetStateDisplayValueRaw()
		{
			if ((int)BitCount <= 16) return PinState.GetBitStates(Pin.State);
			return PinState.GetCombinedBitStates(Pin.State, Pin.StateHi);
		}

		public int GetStateDecimalDisplayValue()
		{
			uint rawValue = GetStateDisplayValueRaw();
			int displayValue = (int)rawValue;

			if (pinValueDisplayMode == PinValueDisplayMode.SignedDecimal)
			{
				displayValue = Maths.TwosComplement(rawValue, (int)BitCount);
			}

			return displayValue;
		}

		public int GetStateHexDisplayValue() => (int)GetStateDisplayValueRaw();

		Bounds2D CreateBoundingBox(float pad)
		{
			float x1 = HandlePosition.x - faceDir.x * DevPinHandleWidth / 2;
			float x2 = PinPosition.x + faceDir.x * PinRadius;
			float minX = Mathf.Min(x1, x2);
			float maxX = Mathf.Max(x1, x2);

			Vector2 centre = new((minX + maxX) / 2, HandlePosition.y);
			Vector2 size = new Vector2(maxX - minX, BoundsHeight()) + Vector2.one * pad;
			return Bounds2D.CreateFromCentreAndSize(centre, size);
		}

		public Bounds2D HandleBounds() => Bounds2D.CreateFromCentreAndSize(HandlePosition, GetHandleSize());

		public float BoundsHeight() => StateGridSize.y;

		public Vector2 GetHandleSize() => new(DevPinHandleWidth, BoundsHeight());

		public void ToggleState(int bitIndex)
		{
			if (bitIndex < 16) PinState.Toggle(ref Pin.PlayerInputState, bitIndex);
			else PinState.ToggleHi(ref Pin.PlayerInputStateHi, bitIndex);
		}

		public bool PointIsInInteractionBounds(Vector2 point) => PointIsInHandleBounds(point) || PointIsInStateIndicatorBounds(point);

		public bool PointIsInStateIndicatorBounds(Vector2 point) => Maths.PointInCircle2D(point, StateDisplayPosition, DevPinStateDisplayRadius);

		public bool PointIsInHandleBounds(Vector2 point) => HandleBounds().PointInBounds(point);
	}
}