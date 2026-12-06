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
	}
}