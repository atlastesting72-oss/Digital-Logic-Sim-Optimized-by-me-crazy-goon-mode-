using System;
using System.Runtime.CompilerServices;

namespace DLS.Simulation
{
	public class SimPin
	{
		public readonly int ID;
		public readonly SimChip parentChip;
		public readonly bool isInput;
		public readonly byte BitCount;
		public uint State;

		public SimPin[] ConnectedTargetPins = Array.Empty<SimPin>();

		// Simulation frame index on which pin last received an input
		public long lastUpdatedFrameIndex;

		// Address of pin from where this pin last received its input
		public int latestSourceID;
		public int latestSourceParentChipID;

		// Number of wires that input their signal to this pin.
		// (In the case of conflicting signals, the pin chooses randomly)
		public int numInputConnections;
		public int numInputsReceivedThisFrame;

		public SimPin(int id, bool isInput, SimChip parentChip, byte bitCount = 1)
		{
			this.parentChip = parentChip;
			this.isInput = isInput;
			ID = id;
			BitCount = bitCount;
			latestSourceID = -1;
			latestSourceParentChipID = -1;

			PinState.SetAllDisconnected(ref State);
		}

		public bool FirstBitHigh
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => PinState.FirstBitHigh(State);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void PropagateSignal()
		{
			SimPin[] targets = ConnectedTargetPins;
			int length = targets.Length;
			for (int i = 0; i < length; i++)
			{
				targets[i].ReceiveInput(this);
			}
		}

		// Fast propagation used when evaluating pure combinational subtrees on demand (e.g., View Mode)
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal void PropagateSingleDriverDeterministic()
		{
			SimPin[] targets = ConnectedTargetPins;
			uint s = State;
			int srcId = ID;
			int srcParentId = parentChip.ID;
			for (int i = 0; i < targets.Length; i++)
			{
				SimPin t = targets[i];
				t.State = s;
				t.latestSourceID = srcId;
				t.latestSourceParentChipID = srcParentId;
			}
		}

		// Called on sub-chip input pins, or chip dev-pins
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void ReceiveInput(SimPin source)
		{
			// Fast path for single-driver pins (~99.85% of all wires)
			if (numInputConnections <= 1)
			{
				State = source.State;
				latestSourceID = source.ID;
				latestSourceParentChipID = source.parentChip.ID;
				if (isInput) parentChip.numInputsReady++;
				return;
			}

			long simFrame = Simulator.simulationFrame;
			// If this is the first input of the frame, reset the received inputs counter to zero
			if (lastUpdatedFrameIndex != simFrame)
			{
				lastUpdatedFrameIndex = simFrame;
				numInputsReceivedThisFrame = 0;
			}

			bool set;

			if (numInputsReceivedThisFrame > 0)
			{
				// Has already received input this frame, so choose at random whether to accept conflicting input.
				uint OR = source.State | State;
				uint AND = source.State & State;
				uint bitsNew = (Simulator.RandomBool() ? OR : AND) & 0xFFFFu;

				uint mask = OR >> 16; // tristate flags
				bitsNew = (bitsNew & ~mask) | (OR & mask & 0xFFFFu); // can always accept input for tristated bits

				uint stateNew = bitsNew | (AND & 0xFFFF0000u);
				set = stateNew != State;
				State = stateNew;
			}
			else
			{
				// First input source this frame, so accept it.
				State = source.State;
				set = true;
			}

			if (set)
			{
				latestSourceID = source.ID;
				latestSourceParentChipID = source.parentChip.ID;
			}

			numInputsReceivedThisFrame++;

			// If this is a sub-chip input pin, and has received all of its connections, notify the sub-chip that the input is ready
			if (isInput && numInputsReceivedThisFrame == numInputConnections)
			{
				parentChip.numInputsReady++;
			}
		}
	}
}