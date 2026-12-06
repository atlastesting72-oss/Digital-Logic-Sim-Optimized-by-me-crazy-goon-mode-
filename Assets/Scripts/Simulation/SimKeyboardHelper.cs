using System.Runtime.CompilerServices;
using System.Threading;
using Seb.Helpers;
using UnityEngine;

namespace DLS.Simulation
{
	public static class SimKeyboardHelper
	{
		public static readonly KeyCode[] ValidInputKeys =
		{
			KeyCode.A, KeyCode.B, KeyCode.C, KeyCode.D, KeyCode.E, KeyCode.F, KeyCode.G,
			KeyCode.H, KeyCode.I, KeyCode.J, KeyCode.K, KeyCode.L, KeyCode.M, KeyCode.N,
			KeyCode.O, KeyCode.P, KeyCode.Q, KeyCode.R, KeyCode.S, KeyCode.T, KeyCode.U,
			KeyCode.V, KeyCode.W, KeyCode.X, KeyCode.Y, KeyCode.Z,

			KeyCode.Alpha0, KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4,
			KeyCode.Alpha5, KeyCode.Alpha6, KeyCode.Alpha7, KeyCode.Alpha8, KeyCode.Alpha9
		};

		// Lock-free bitmask: bits 0..25 = 'A'..'Z', bits 26..35 = '0'..'9'
		static long heldKeyMask;

		public static ulong CurrentMask
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => (ulong)Volatile.Read(ref heldKeyMask);
		}

		// Call from Main Thread
		public static void RefreshInputState()
		{
			ulong mask = 0;

			if (InputHelper.AnyKeyOrMouseHeldThisFrame && !InputHelper.CtrlIsHeld && !InputHelper.ShiftIsHeld && !InputHelper.AltIsHeld)
			{
				for (int i = 0; i < ValidInputKeys.Length; i++)
				{
					if (InputHelper.IsKeyHeld(ValidInputKeys[i]))
					{
						mask |= 1UL << i;
					}
				}
			}

			Volatile.Write(ref heldKeyMask, (long)mask);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool KeyIsHeldFast(ulong mask, char key)
		{
			if (mask == 0) return false;
			int bit = CharToBitIndex(key);
			return bit >= 0 && (mask & (1UL << bit)) != 0;
		}

		// Call from Sim Thread (completely lock-free)
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool KeyIsHeld(char key) => KeyIsHeldFast(CurrentMask, key);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static int CharToBitIndex(char key)
		{
			uint upperOffset = (uint)(key - 'A');
			if (upperOffset < 26u) return (int)upperOffset;
			uint digitOffset = (uint)(key - '0');
			if (digitOffset < 10u) return 26 + (int)digitOffset;
			uint lowerOffset = (uint)(key - 'a');
			if (lowerOffset < 26u) return (int)lowerOffset;
			return -1;
		}
	}
}