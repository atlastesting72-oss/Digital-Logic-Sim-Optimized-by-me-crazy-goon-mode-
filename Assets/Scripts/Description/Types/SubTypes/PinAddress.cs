using System;
using System.Runtime.CompilerServices;

namespace DLS.Description
{
	public struct PinAddress : IEquatable<PinAddress>
	{
		// ----- Data -----
		public int PinID; // ID for this pin (unique within its owner, but not globally unique)
		public int PinOwnerID; // ID of the devpin or subchip to which this pin belongs (unique within its parent)

		// ---- Constructor and functions ----
		public PinAddress(int pinOwnerID, int pinID)
		{
			PinID = pinID;
			PinOwnerID = pinOwnerID;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool Equals(PinAddress a, PinAddress b) => a.PinID == b.PinID && a.PinOwnerID == b.PinOwnerID;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool Equals(PinAddress other) => PinID == other.PinID && PinOwnerID == other.PinOwnerID;

		public override bool Equals(object obj) => obj is PinAddress other && Equals(other);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public override int GetHashCode() => unchecked((PinOwnerID * 397) ^ PinID);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool operator ==(PinAddress a, PinAddress b) => a.PinID == b.PinID && a.PinOwnerID == b.PinOwnerID;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool operator !=(PinAddress a, PinAddress b) => a.PinID != b.PinID || a.PinOwnerID != b.PinOwnerID;

		public override string ToString() => $"Address(OwnerID: {PinOwnerID}, PinID: {PinID})";
	}
}