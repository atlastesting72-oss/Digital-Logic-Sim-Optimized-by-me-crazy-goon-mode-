using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Seb.Helpers;
using UnityEngine;

namespace DLS.Simulation
{
	public static class SimKeyboardHelper
	{
		// Canonical key list lives in InputHelper (letters, digits, symbols, keypad, controls,
		// F-keys, mouse, "no key", scroll pseudo-keys). Community-Edit port.
		public static readonly KeyCode[] ValidInputKeys = InputHelper.ValidInputKeys;

		static readonly Dictionary<KeyCode, int> keyCodeToBit = BuildKeyCodeBitLookup();

		static Dictionary<KeyCode, int> BuildKeyCodeBitLookup()
		{
			Dictionary<KeyCode, int> map = new Dictionary<KeyCode, int>();
			for (int i = 0; i < ValidInputKeys.Length; i++)
			{
				if (!map.ContainsKey(ValidInputKeys[i])) map[ValidInputKeys[i]] = i;
			}
			return map;
		}

		// Lock-free 2-word bitmask for KEY chips: bit n = ValidInputKeys[n] held (lo = bits 0-63, hi = 64+).
		// The KeyCode.None bit is set when NO key is held -> binding "No Key" outputs "no keys pressed".
		static long heldKeyMask;
		static long heldKeyMaskHi;
		static bool hasAnyInput;

		// "Special keys" mode: when active, modifier keys (ctrl/alt/shift) and scroll register as key-chip
		// inputs. This IS Lock Mode (InputHelper.LockMode, toggled by the rebindable Lock Mode shortcut, RightAlt+F12
		// by default): lock mode disables editor shortcuts, which is exactly when modifiers are free to drive the
		// circuit. It used to be a separate hard-coded RightAlt+F12 toggle that drifted out of sync with Lock Mode
		// (e.g. after rebinding it, or when one toggle fired and the other didn't).
		static bool specialKeysMode => InputHelper.LockMode;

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

		// High word of the key mask (bits 64+ of ValidInputKeys: F-keys, mouse, scroll, etc.)
		public static ulong CurrentMaskHi
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => (ulong)Volatile.Read(ref heldKeyMaskHi);
		}

		// Whether "special keys mode" (modifiers + scroll as key inputs) is currently active
		public static bool SpecialKeysMode => specialKeysMode;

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
			bool modBlocked = !specialKeysMode && (InputHelper.CtrlIsHeld || InputHelper.AltIsHeld || InputHelper.ShiftIsHeld);
			float scrollInput = InputHelper.MouseScrollDelta.y;
			ulong mask = 0;
			ulong maskHi = 0;
			bool any = false;

			if (!modBlocked)
			{
				for (int i = 0; i < ValidInputKeys.Length; i++)
				{
					KeyCode key = ValidInputKeys[i];
					bool held;
					if (key == KeyCode.None)
					{
						continue; // None bit handled below
					}
					if ((int)key == InputHelper.KeyCodeScrollDown || (int)key == InputHelper.KeyCodeScrollUp)
					{
						if (!specialKeysMode) continue; // scroll only registers in special-keys mode
						if (key == (KeyCode)InputHelper.KeyCodeScrollDown) held = scrollInput < 0f;
						else held = scrollInput > 0f;
					}
					else if (IsModifierKey(key))
					{
						if (!specialKeysMode) continue; // modifiers only register in special-keys mode
						held = InputHelper.IsKeyHeld(key);
					}
					else
					{
						held = InputHelper.IsKeyHeld(key);
					}

					if (held)
					{
						any = true;
						if (i < 64) mask |= 1UL << i;
						else maskHi |= 1UL << (i - 64);
					}
				}
			}

			hasAnyInput = any;
			// "No key pressed" bit: set when nothing is held
			if (!any && keyCodeToBit.TryGetValue(KeyCode.None, out int noneBit))
			{
				if (noneBit < 64) mask |= 1UL << noneBit;
				else maskHi |= 1UL << (noneBit - 64);
			}

			Volatile.Write(ref heldKeyMask, (long)mask);
			Volatile.Write(ref heldKeyMaskHi, (long)maskHi);

			// The ASCII stream must NOT be blocked by Shift (it is how capitals / symbols are typed), nor by AltGr
			// (reported as RightAlt, plus Ctrl on Windows; types '@', '{', '\\' etc. on many European layouts).
			// Only plain Ctrl / LeftAlt combos (editor shortcuts) are kept out of it.
			bool asciiBlocked = !specialKeysMode && !InputHelper.RightAltIsHeld
				&& (InputHelper.CtrlIsHeld || InputHelper.IsKeyHeld(KeyCode.LeftAlt));
			if (captureAsciiQueue && !asciiBlocked)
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
		// Bit index of a key within the mask (or -1)
		public static int KeyCodeToBitIndex(uint keyCode) => keyCodeToBit.TryGetValue((KeyCode)keyCode, out int bit) ? bit : -1;

		// Is the bound key currently held? keyCode = ValidInputKeys index value (Unity KeyCode), or
		// a scroll pseudo-key. Binding KeyCode.None = "no keys pressed" output.
		// Call from Sim Thread (completely lock-free)
		public static bool KeyIsHeldFast(ulong maskLo, ulong maskHi, uint keyCode)
		{
			int bit = KeyCodeToBitIndex(keyCode);
			if (bit < 0) return false;
			if (bit < 64) return (maskLo & (1UL << bit)) != 0;
			return (maskHi & (1UL << (bit - 64))) != 0;
		}

		static bool IsModifierKey(KeyCode key)
		{
			return key is KeyCode.LeftControl or KeyCode.RightControl
				or KeyCode.LeftShift or KeyCode.RightShift
				or KeyCode.LeftAlt or KeyCode.RightAlt
				or KeyCode.LeftMeta or KeyCode.RightMeta;
		}
	}
}