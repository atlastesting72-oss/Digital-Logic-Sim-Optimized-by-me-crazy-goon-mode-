using System;
using DLS.Description;
using DLS.Graphics;
using DLS.Simulation;
using UnityEngine;

namespace DLS.Game
{
	public class PinInstance : IInteractable
	{
		public readonly PinAddress Address;

		public readonly PinBitCount bitCount;
		public readonly bool IsBusPin;
		public readonly bool IsSourcePin;

		// Pin may be attached to a chip or a devPin as its parent
		public readonly IMoveable parent;
		public uint State; // sim state
		public uint StateHi; // sim state bits 16-31 (wide pins only; same 16+16 packing as State)
		public uint PlayerInputState; // dev input pins only
		public uint PlayerInputStateHi; // dev input wide bits 16-31 only
		public PinColour Colour;
		bool faceRight;
		public float LocalPosY;
		public string Name;
		public int face; // Community-Edit port (moving pins): 0 = top, 1 = right, 2 = bottom, 3 = left


		public PinInstance(PinDescription desc, PinAddress address, IMoveable parent, bool isSourcePin)
		{
			this.parent = parent;
			bitCount = desc.BitCount;
			Name = desc.Name;
			Address = address;
			IsSourcePin = isSourcePin;
			Colour = desc.Colour;

			IsBusPin = parent is SubChipInstance subchip && subchip.IsBus;
			faceRight = isSourcePin;
			face = faceRight ? 1 : 3; // default layout: outputs on the right, inputs on the left
			LocalPosY = desc.LocalOffset; // Community-Edit port (moving pins): restore saved edge offset
			PinState.SetAllDisconnected(ref State);
			PinState.SetAllDisconnectedHi(ref StateHi);

			// Player-input words (dev pins only): the LOW word must start as DRIVEN LOW, not
			// disconnected. A dev input pin is something the player drives, and a fresh one reads
			// LOW -- that is what upstream does (it simply leaves these fields at the C# default of
			// 0, which in this packing means "all 16 bits driven LOW"). Initialising them to
			// all-disconnected instead made GetStateCol return StateDisconnectedCol, i.e. Color.black,
			// so every newly placed input pin and every wire leaving it drew BLACK instead of the
			// low-state colour. Do not "fix" this to disconnected again.
			PinState.Set(ref PlayerInputState, 0u);

			// The HIGH word is different: bits 16-31 of a wide input have no meaningful "driven low"
			// default, and leaving it at 0 was the original bug (a fresh 17-32 bit input painted its
			// top row as OFF instead of disconnected). Only the pads are marked disconnected, which
			// leaves bits 16-31 reporting disconnected without flagging bit 0's whole half.
			PinState.SetAllDisconnectedHi(ref PlayerInputStateHi);
		}

		public Vector2 ForwardDir => faceRight ? Vector2.right : Vector2.left;

		// Community-Edit port: direction the pin points based on which face it is on.
		// Dev pins do not live on a chip face: their connector always points away from the state grid
		// (right for inputs, left for outputs), so labels and hit areas have to follow that instead of
		// the subchip face. Previously a dev pin's label was drawn back over its own state grid, which
		// was most obvious on wide pins where the grid is large.
		public Vector2 FacingDir => parent is DevPinInstance devPin
			? devPin.faceDir
			: face == 1 ? Vector2.right : face == 3 ? Vector2.left : face == 2 ? Vector2.down : Vector2.up;


		public Vector2 GetWorldPos()
		{
			switch (parent)
			{
				case DevPinInstance devPin:
					return devPin.PinPosition;
				case SubChipInstance subchip:
				{
					Vector2 chipSize = subchip.Size;
					Vector2 chipPos = subchip.Position;
					float inset = DrawSettings.SubChipPinInset;
					float edgeOffset = chipSize.x / 2 + DrawSettings.ChipOutlineWidth / 2 - inset;
					float edgeOffsetY = chipSize.y / 2 + DrawSettings.ChipOutlineWidth / 2 - inset;

					// Community-Edit port (moving pins): pin can sit on any face
					return face switch
					{
						0 => chipPos + new Vector2(LocalPosY, edgeOffsetY),              // top
						1 => chipPos + new Vector2(edgeOffset, LocalPosY),               // right
						2 => chipPos + new Vector2(LocalPosY, -edgeOffsetY),             // bottom
						3 => chipPos + new Vector2(-edgeOffset, LocalPosY),              // left
						_ => throw new Exception("Invalid pin face: " + face)
					};
				}
				default:
					throw new Exception("Parent type not supported");
			}
		}

		public void SetBusFlip(bool flipped)
		{
			faceRight = IsSourcePin ^ flipped;
		}

		public Color GetColLow() => DrawSettings.ActiveTheme.StateLowCol[(int)Colour];
		public Color GetColHigh() => DrawSettings.ActiveTheme.StateHighCol[(int)Colour];

		public Color GetStateCol(int bitIndex, bool hover = false, bool canUsePlayerState = true)
		{
			ushort state;
			if (bitIndex >= 16)
			{
				uint pinStateHi = (IsSourcePin && canUsePlayerState) ? PlayerInputStateHi : StateHi;
				state = PinState.GetBitTristatedValueHi(pinStateHi, bitIndex);
			}
			else
			{
				uint pinState = (IsSourcePin && canUsePlayerState) ? PlayerInputState : State; // dev input pin uses player state (so it updates even when sim is paused)
				state = PinState.GetBitTristatedValue(pinState, bitIndex);
			}

			if (state == PinState.LogicDisconnected) return DrawSettings.ActiveTheme.StateDisconnectedCol;
			return DrawSettings.GetStateColour(state == PinState.LogicHigh, (uint)Colour, hover);
			
		}
	}
}