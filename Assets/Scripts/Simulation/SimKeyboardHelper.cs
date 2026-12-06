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

		// Lock-free bitmask for single-KEY chips: bits 0..25 = 'A'..'Z', bits 26..35 = '0'..'9'
		static long heldKeyMask;

		// Lock-free monotonic ring buffer for KEYBOARD (ASCII FIFO) chips.
		// Each KEYBOARD chip tracks its own cursor against globalAsciiSeq so multiple chips don't steal keys.
		public const int GlobalAsciiRingSize = 128;
		const int GlobalAsciiRingMask = GlobalAsciiRingSize - 1;
		static readonly byte[] globalAsciiRing = new byte[GlobalAsciiRingSize];
		static int globalAsciiSeq;

		// Non-ASCII arrow codes (outside 7-bit 0..127 so they never collide with standard ASCII)
		public const byte KeyUpArrow = 128;
		public const byte KeyDownArrow = 129;
		public const byte KeyLeftArrow = 130;
		public const byte KeyRightArrow = 131;

		public static ulong CurrentMask
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => (ulong)Volatile.Read(ref heldKeyMask);
		}

		public static int AsciiSequence
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Volatile.Read(ref globalAsciiSeq);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static byte ReadGlobalAsciiAt(int seqIndex) => globalAsciiRing[seqIndex & GlobalAsciiRingMask];

		// Enqueue one byte into the global ASCII stream (call from main thread or tests)
		public static void EnqueueAsciiByte(byte b)
		{
			int next = Volatile.Read(ref globalAsciiSeq);
			globalAsciiRing[next & GlobalAsciiRingMask] = b;
			Volatile.Write(ref globalAsciiSeq, next + 1);
		}

		public static void ClearAsciiQueue()
		{
			Volatile.Write(ref globalAsciiSeq, 0);
		}

		// Call from Main Thread
		public static void RefreshInputState(bool captureAsciiQueue = true)
		{
			ulong mask = 0;
			bool noCmdMod = !InputHelper.CtrlIsHeld && !InputHelper.AltIsHeld;

			if (InputHelper.AnyKeyOrMouseHeldThisFrame && noCmdMod && !InputHelper.ShiftIsHeld)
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

			if (captureAsciiQueue && noCmdMod)
			{
				string typed = InputHelper.InputStringThisFrame;
				bool sawNewline = false;
				bool sawBackspace = false;
				bool sawTab = false;

				if (!string.IsNullOrEmpty(typed))
				{
					bool prevWasCR = false;
					for (int i = 0; i < typed.Length; i++)
					{
						char c = typed[i];
						if (c == '\r')
						{
							EnqueueAsciiByte(10); // normalize CR -> LF ('\n')
							sawNewline = true;
							prevWasCR = true;
						}
						else if (c == '\n')
						{
							if (!prevWasCR)
							{
								EnqueueAsciiByte(10);
								sawNewline = true;
							}
							prevWasCR = false;
						}
						else
						{
							prevWasCR = false;
							if (c == '\b') { EnqueueAsciiByte(8); sawBackspace = true; }
							else if (c == '\t') { EnqueueAsciiByte(9); sawTab = true; }
							else if (c >= 32 && c <= 126) EnqueueAsciiByte((byte)c);
						}
					}
				}

				if (!sawNewline && (InputHelper.IsKeyDownThisFrame(KeyCode.Return) || InputHelper.IsKeyDownThisFrame(KeyCode.KeypadEnter)))
					EnqueueAsciiByte(10);
				if (!sawBackspace && InputHelper.IsKeyDownThisFrame(KeyCode.Backspace))
					EnqueueAsciiByte(8);
				if (!sawTab && InputHelper.IsKeyDownThisFrame(KeyCode.Tab))
					EnqueueAsciiByte(9);
				if (InputHelper.IsKeyDownThisFrame(KeyCode.Escape))
					EnqueueAsciiByte(27);
				if (InputHelper.IsKeyDownThisFrame(KeyCode.Delete))
					EnqueueAsciiByte(127);
				if (InputHelper.IsKeyDownThisFrame(KeyCode.UpArrow))
					EnqueueAsciiByte(KeyUpArrow);
				if (InputHelper.IsKeyDownThisFrame(KeyCode.DownArrow))
					EnqueueAsciiByte(KeyDownArrow);
				if (InputHelper.IsKeyDownThisFrame(KeyCode.LeftArrow))
					EnqueueAsciiByte(KeyLeftArrow);
				if (InputHelper.IsKeyDownThisFrame(KeyCode.RightArrow))
					EnqueueAsciiByte(KeyRightArrow);
			}
		}

		// Drain global ASCII bytes into a per-chip 64-byte packed FIFO state array (length 20):
		//   state[0..15] = 64 bytes (4 bytes/uint), state[16] = head, state[17] = count,
		//   state[18] = lastGlobalSeq, state[19] = prevClk
		public static void StepKeyboardChip(uint[] state, bool nextHigh, bool clearHigh, bool clockHigh, out uint outKey, out uint outReady)
		{
			int curSeq = AsciiSequence;
			int lastSeq = unchecked((int)state[18]);
			int delta = unchecked(curSeq - lastSeq);
			int head = (int)(state[16] & 63u);
			int count = (int)state[17];
			if ((uint)count > 64u) count = 0;

			if (delta != 0)
			{
				// Handle simulator reset (global seq reset to 0) or massive lag (> ring size)
				if (delta < 0 || delta > GlobalAsciiRingSize)
				{
					int startSeq = curSeq > GlobalAsciiRingSize ? curSeq - GlobalAsciiRingSize : 0;
					if (delta < 0) startSeq = curSeq; // reset occurred
					lastSeq = startSeq;
					delta = unchecked(curSeq - lastSeq);
				}

				for (int i = 0; i < delta; i++)
				{
					byte b = ReadGlobalAsciiAt(lastSeq + i);
					if (count < 64)
					{
						int tail = (head + count) & 63;
						int wIdx = tail >> 2;
						int sh = (tail & 3) << 3;
						state[wIdx] = (state[wIdx] & ~(0xFFu << sh)) | ((uint)b << sh);
						count++;
					}
				}

				state[18] = unchecked((uint)curSeq);
			}

			bool isRisingEdge = clockHigh && state[19] == 0u;
			state[19] = clockHigh ? 1u : 0u;

			if (isRisingEdge)
			{
				if (clearHigh)
				{
					head = 0;
					count = 0;
				}
				else if (nextHigh && count > 0)
				{
					head = (head + 1) & 63;
					count--;
				}
			}

			state[16] = (uint)head;
			state[17] = (uint)count;

			if (count > 0)
			{
				outKey = (state[head >> 2] >> ((head & 3) << 3)) & 0xFFu;
				outReady = PinState.LogicHigh;
			}
			else
			{
				outKey = 0u;
				outReady = PinState.LogicLow;
			}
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
