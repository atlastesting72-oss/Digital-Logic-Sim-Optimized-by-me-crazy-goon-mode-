using System.Runtime.CompilerServices;

namespace DLS.Simulation
{
	// Helper class for dealing with pin state.
	// Pin state is stored as a uint32, with format:
	// Tristate flags (most significant 16 bits) | Bit states (least significant 16 bits)
	public static class PinState
	{
		// Each bit has three possible states (tri-state logic):
		public const ushort LogicLow = 0;
		public const ushort LogicHigh = 1;
		public const ushort LogicDisconnected = 2;

		// Packed uint representing all bits disconnected (bitStates = 0, tristateFlags = 0xFFFF)
		public const uint AllDisconnected = 0xFFFF0000u;

		// Mask for single bit value (bit state, and tristate flag)
		public const uint SingleBitMask = 1u | (1u << 16);

		// Mask for low 4-bit nibble (both bit states and tristate flags)
		public const uint NibbleMask = 0x000F000Fu;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static ushort GetBitStates(uint state) => (ushort)state;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static ushort GetTristateFlags(uint state) => (ushort)(state >> 16);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void Set(ref uint state, ushort bitStates, ushort tristateFlags)
		{
			state = bitStates | ((uint)tristateFlags << 16);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void Set(ref uint state, uint other) => state = other;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static ushort GetBitTristatedValue(uint state, int bitIndex)
		{
			uint bitState = (state >> bitIndex) & 1u;
			uint tri = (state >> (bitIndex + 16)) & 1u;
			return (ushort)(bitState | (tri << 1)); // Combine to form tri-stated value: 0 = LOW, 1 = HIGH, 2 = DISCONNECTED
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool FirstBitHigh(uint state) => (state & 1u) == LogicHigh;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void Set4BitFrom8BitSource(ref uint state, uint source8bit, bool firstNibble)
		{
			state = firstNibble ? (source8bit & NibbleMask) : ((source8bit >> 4) & NibbleMask);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void Set8BitFrom4BitSources(ref uint state, uint a, uint b)
		{
			uint bits = ((a & 0xFFFFu) | (b << 4)) & 0xFFFFu;
			uint tri = (a & 0x000F0000u) | ((b & 0x000F0000u) << 4);
			state = bits | tri;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void Toggle(ref uint state, int bitIndex)
		{
			// Clear tristate flags (can't be disconnected if toggling as only input dev pins are allowed)
			state = (state & 0xFFFFu) ^ (1u << bitIndex);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void SetAllDisconnected(ref uint state) => state = AllDisconnected;

		// ---- Wide (32-bit) pin support ----
		// Pins wider than 16 bits store bits 16-31 in a second packed word (same 16+16 layout).
		public const uint AllDisconnectedHi = 0xFFFF0000u;

		// Combine the low words of both packed halves into a single 32-bit value (tri flags discarded)
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static uint GetCombinedBitStates(uint stateLo, uint stateHi) =>
			(stateLo & 0xFFFFu) | ((stateHi & 0xFFFFu) << 16);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void SetAllDisconnectedHi(ref uint stateHi) => stateHi = AllDisconnectedHi;

		// Toggle a wide bit (bitIndex 16-31) of a player-input state word (clears tri flags like Toggle)
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void ToggleHi(ref uint stateHi, int bitIndex)
		{
			stateHi = (stateHi & 0xFFFFu) ^ (1u << (bitIndex - 16));
		}

		// Tri-state value (0 = LOW, 1 = HIGH, 2 = DISCONNECTED) of a wide bit from the hi word
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static ushort GetBitTristatedValueHi(uint stateHi, int bitIndex)
		{
			int idx = bitIndex - 16;
			uint bitState = (stateHi >> idx) & 1u;
			uint tri = (stateHi >> (idx + 16)) & 1u;
			return (ushort)(bitState | (tri << 1));
		}
	}
}