using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
	public class SimChip
	{
		const int SubChipDictThreshold = 16;

		public readonly ChipType ChipType;
		public readonly string ChipName;
		public readonly int ID;

		// Some builtin chips, such as RAM, require an internal state for memory
		// (can also be used for other arbitrary chip-specific data)
		public readonly uint[] InternalState = Array.Empty<uint>();
		public readonly bool IsBuiltin;
		public SimPin[] InputPins = Array.Empty<SimPin>();
		public int numConnectedInputs;

		public int numInputsReady;
		public SimPin[] OutputPins = Array.Empty<SimPin>();
		public SimChip[] SubChips = Array.Empty<SimChip>();

		// Lazily built lookup for chips with many subchips
		Dictionary<int, SimChip> subChipLookup;

		// Deferred internal subchip instantiation for pure collapsible leaf chips (LUTs / verified DLatch).
		// Avoids allocating millions of unused internal NAND SimChip/SimPin objects inside giant RAMs;
		// materialized transparently on demand if the user inspects this chip in View Mode.
		internal ChipDescription lazyDesc;
		internal ChipLibrary lazyLib;
		volatile bool isLazy;
		public bool IsLazy => isLazy;

		internal void SetLazy(ChipDescription desc, ChipLibrary lib)
		{
			lazyDesc = desc;
			lazyLib = lib;
			isLazy = true;
		}

		public static void RandomizePackedRam(uint[] state)
		{
			if (state == null || state.Length <= 1) return;
			int wordCount = state.Length - 1;
			uint s = Simulator.NextRandomUInt();
			for (int i = 0; i < wordCount; i++)
			{
				s = unchecked(s * 747796405u + 2891336453u);
				uint w = unchecked(((s >> ((int)(s >> 28) + 4)) ^ s) * 277803737u);
				state[i] = w ^ (w >> 22);
			}
		}

		public static void ClearPackedRam(uint[] state)
		{
			if (state == null || state.Length <= 1) return;
			Array.Clear(state, 0, state.Length - 1);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static byte ReadPackedByte(uint[] words, int addr)
		{
			return (byte)((words[addr >> 2] >> ((addr & 3) << 3)) & 0xFFu);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void WritePackedByte(uint[] words, int addr, byte value)
		{
			int wIdx = addr >> 2;
			int shift = (addr & 3) << 3;
			words[wIdx] = (words[wIdx] & ~(0xFFu << shift)) | ((uint)value << shift);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static uint NextChipRngByte(uint[] state)
		{
			// Per-chip PCG-RXS-M-XS-32: state[2] = pcgState, state[3] = odd increment
			uint s = state[2];
			state[2] = unchecked(s * 747796405u + state[3]);
			uint word = unchecked(((s >> (int)((s >> 28) + 4)) ^ s) * 277803737u);
			uint b = ((word >> 22) ^ word) & 0xFFu;
			state[0] = b;
			return b;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static byte ReadRamByte(SimChip chip, int addr)
		{
			uint[] st = chip.InternalState;
			if (chip.ChipType == ChipType.dev_Ram_8Bit)
			{
				return (byte)(st[addr] & 0xFFu);
			}
			return (byte)((st[addr >> 2] >> ((addr & 3) << 3)) & 0xFFu);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void WriteRamByte(SimChip chip, int addr, byte value)
		{
			uint[] st = chip.InternalState;
			if (chip.ChipType == ChipType.dev_Ram_8Bit)
			{
				st[addr] = value;
				return;
			}
			int wIdx = addr >> 2;
			int shift = (addr & 3) << 3;
			st[wIdx] = (st[wIdx] & ~(0xFFu << shift)) | ((uint)value << shift);
		}

		public void EnsureMaterialized()
		{
			if (!isLazy) return;
			lock (this)
			{
				if (lazyDesc == null) return; // already materialized or re-entrant inside AddConnection
				ChipDescription d = lazyDesc;
				ChipLibrary lib = lazyLib;
				lazyDesc = null;
				lazyLib = null;
				Simulator.MaterializeLazySubChips(this, d, lib);
				isLazy = false;
			}
		}

		public SimChip()
		{
			ID = -1;
			ChipName = string.Empty;
		}

		public SimChip(ChipDescription desc, int id, uint[] internalState, SimChip[] subChips)
		{
			SubChips = subChips;
			ID = id;
			ChipType = desc.ChipType;
			ChipName = desc.Name ?? string.Empty;
			IsBuiltin = ChipType != ChipType.Custom;

			// ---- Create pins (don't allocate unnecessarily as very many sim chips may be created!) ----
			if (desc.InputPins.Length > 0)
			{
				InputPins = new SimPin[desc.InputPins.Length];
				for (int i = 0; i < InputPins.Length; i++)
				{
					InputPins[i] = CreateSimPinFromDescription(desc.InputPins[i], true, this);
				}
			}

			if (desc.OutputPins.Length > 0)
			{
				OutputPins = new SimPin[desc.OutputPins.Length];
				for (int i = 0; i < OutputPins.Length; i++)
				{
					OutputPins[i] = CreateSimPinFromDescription(desc.OutputPins[i], false, this);
				}
			}

			// ---- Initialize internal state ----
			const int addressSize_8Bit = 256;

			if (ChipType is ChipType.DisplayRGB or ChipType.DisplayDot)
			{
				// first 256 = display buffer, next 256 = back buffer, last = clock state (edge-trigger)
				InternalState = new uint[addressSize_8Bit * 2 + 1];
			}
			else if (ChipType == ChipType.DisplayRGB_64x64)
			{
				// 4096 front pixels + 4096 back pixels (12-bit R|G<<4|B<<8) + 1 clock state = 32 KB
				InternalState = new uint[4096 * 2 + 1];
			}
			else if (ChipType == ChipType.DisplayDot_128x64)
			{
				// 256 uint front (8192 bits, 32 px/uint) + 256 uint back + 1 clock state = 2 KB
				InternalState = new uint[256 * 2 + 1];
			}
			else if (ChipType is ChipType.dev_Ram_8Bit)
			{
				InternalState = new uint[addressSize_8Bit + 1]; // +1 for clock state (edge-trigger)

				// Initialize memory contents to random state in one batch (thread-safe)
				Span<byte> randomBytes = stackalloc byte[addressSize_8Bit * 4];
				lock (Simulator.rng)
				{
					Simulator.rng.NextBytes(randomBytes);
				}

				for (int i = 0; i < addressSize_8Bit; i++)
				{
					InternalState[i] = BitConverter.ToUInt32(randomBytes.Slice(i * 4, 4));
				}
			}
			else if (ChipTypeHelper.IsRamType(ChipType))
			{
				// Pack 4 bytes per uint (256B -> 64 uints, 4KB -> 1K, 128KB -> 32K, 1MB -> 256K = 1 MB exact)
				// Last element stores previous clock state for rising-edge detection.
				int wordCount = ChipTypeHelper.GetRamByteCount(ChipType) >> 2;
				InternalState = new uint[wordCount + 1];
				RandomizePackedRam(InternalState);
			}
			else if (ChipType == ChipType.Button)
			{
				// [0] = colour index (persisted, edited via the colour menu), [1] = pressed (live, set by the UI).
				// These used to share word 0, so picking an odd colour drove the output HIGH and pressing wiped the colour.
				InternalState = new uint[2];
				if (internalState is { Length: > 0 }) InternalState[0] = internalState[0];
			}
			else if (ChipType is ChipType.Toggle or ChipType.Const_8Bit)
			{
				// Single-word persistent state (button colour index / toggle default / constant value)
				InternalState = new uint[1];
				if (internalState is { Length: > 0 }) InternalState[0] = internalState[0];
			}
			else if (ChipType == ChipType.EEPROM_256x16)
			{
				// 256 x 16-bit words + 1 clock edge word; contents persist through saves
				InternalState = new uint[257];
				if (internalState is { Length: > 0 })
				{
					Array.Copy(internalState, InternalState, Math.Min(internalState.Length, 257));
				}
			}
			else if (ChipType == ChipType.DisplayRGBTouch)
			{
				// front buffer + back buffer + clock edge + touch address + touched flag
				InternalState = new uint[256 * 2 + 3];
				if (internalState is { Length: > 0 })
				{
					Array.Copy(internalState, InternalState, Math.Min(internalState.Length, 256 * 2 + 3));
				}
			}
			else if (ChipType == ChipType.SPS)
			{
				InternalState = new uint[2]; // [0] = last SPS, [1] = last SPCT (for debug inspector)
			}
			else if (ChipType == ChipType.RTC)
			{
				InternalState = new uint[1]; // last emitted unix time (debug inspector)
			}
			else if (ChipTypeHelper.IsByteRomType(ChipType))
			{
				int wordCount = ChipTypeHelper.GetByteRomSize(ChipType) >> 2;
				InternalState = new uint[wordCount];
				if (internalState is { Length: > 0 })
				{
					UpdateInternalState(internalState);
				}
			}
			else if (ChipType == ChipType.Keyboard)
			{
				// 0..15 = 64-byte FIFO ring, 16 = head, 17 = count, 18 = lastGlobalSeq, 19 = prevClk
				InternalState = new uint[20];
				InternalState[18] = unchecked((uint)SimKeyboardHelper.AsciiSequence);
			}
			else if (ChipType == ChipType.Rng_8Bit)
			{
				// 0 = latched byte, 1 = prevClk, 2 = pcgState, 3 = pcgInc (odd)
				InternalState = new uint[4];
				InternalState[2] = Simulator.NextRandomUInt();
				InternalState[3] = (Simulator.NextRandomUInt() << 1) | 1u;
				uint initByte = NextChipRngByte(InternalState);
				if (OutputPins.Length > 0) OutputPins[0].State = initByte;
			}
			else if (ChipType == ChipType.Halt)
			{
				// 0 = prevHalt (rising-edge breakpoint trigger)
				InternalState = new uint[1];
			}
			else if (ChipType == ChipType.Key)
			{
				InternalState = new uint[1];
				if (internalState is { Length: > 0 }) InternalState[0] = internalState[0];
				// Legacy saves stored the binding as an uppercase ASCII char ('A'-'Z' = 65-90), which is not a Unity
				// KeyCode (letters are 97-122). SubChipInstance converts this only for the chip being edited; KEY chips
				// nested inside other custom chips are built straight from library descriptions and never fired.
				if (InternalState[0] >= 65 && InternalState[0] <= 90) InternalState[0] += 32;
			}
			else if (ChipType == ChipType.Const_Low)
			{
				if (OutputPins.Length > 0) OutputPins[0].State = PinState.LogicLow;
			}
			else if (ChipType == ChipType.Const_High)
			{
				if (OutputPins.Length > 0) OutputPins[0].State = PinState.LogicHigh;
			}
			// Load in serialized persistent state (rom data, etc.)
			else if (internalState is { Length: > 0 })
			{
				InternalState = new uint[internalState.Length];
				UpdateInternalState(internalState);
			}
		}

		[ThreadStatic] static SimPin[] scratchSources;
		[ThreadStatic] static SimPin[] scratchTargets;
		[ThreadStatic] static SimChip[] scratchTargetChips;
		[ThreadStatic] static Dictionary<int, SimChip> scratchSubChipLookup;

		// Fast O(V + E) batch wiring during BuildSimChip: avoids O(N) scans, repeated Array.Resize copies,
		// and per-chip Dictionary retention across thousands of subchips.
		internal void AddConnectionsBatch(WireDescription[] wires)
		{
			int wireCount = wires.Length;
			if (wireCount == 0) return;

			Dictionary<int, SimChip> lookup = null;
			SimChip[] subs = SubChips;
			if (subs.Length > SubChipDictThreshold)
			{
				lookup = scratchSubChipLookup;
				if (lookup == null)
				{
					lookup = new Dictionary<int, SimChip>(Math.Max(subs.Length, 64));
					scratchSubChipLookup = lookup;
				}
				else
				{
					lookup.Clear();
				}

				for (int i = 0; i < subs.Length; i++)
				{
					lookup[subs[i].ID] = subs[i];
				}
			}

			if (scratchSources == null || scratchSources.Length < wireCount)
			{
				int cap = Math.Max(wireCount, 64);
				scratchSources = new SimPin[cap];
				scratchTargets = new SimPin[cap];
				scratchTargetChips = new SimChip[cap];
			}

			SimPin[] sources = scratchSources;
			SimPin[] targets = scratchTargets;
			SimChip[] targetChips = scratchTargetChips;
			int validCount = 0;

			// Pass 1: resolve endpoints and count outgoing degree per source pin in lastUpdatedFrameIndex temporarily
			// (lastUpdatedFrameIndex is 0 on freshly constructed SimPins; reset cleanly below)
			for (int i = 0; i < wireCount; i++)
			{
				if (!TryGetSimPinFast(wires[i].SourcePinAddress, lookup, out SimPin src, out _)) continue;
				if (!TryGetSimPinFast(wires[i].TargetPinAddress, lookup, out SimPin dst, out SimChip dstChip)) continue;

				sources[validCount] = src;
				targets[validCount] = dst;
				targetChips[validCount] = dstChip;
				src.numInputsReceivedThisFrame++; // borrow temp degree counter (0 on fresh pin)
				validCount++;
			}

			// Pass 2: allocate exact-sized ConnectedTargetPins arrays once
			for (int i = 0; i < validCount; i++)
			{
				SimPin src = sources[i];
				int deg = src.numInputsReceivedThisFrame;
				if (deg > 0)
				{
					src.ConnectedTargetPins = new SimPin[deg];
					src.numInputsReceivedThisFrame = 0; // repurpose as write cursor
				}
			}

			// Pass 3: fill arrays and update input connection counts
			for (int i = 0; i < validCount; i++)
			{
				SimPin src = sources[i];
				SimPin dst = targets[i];
				SimChip dstChip = targetChips[i];

				src.ConnectedTargetPins[src.numInputsReceivedThisFrame++] = dst;
				dst.numInputConnections++;
				if (dst.numInputConnections == 1 && dstChip != null) dstChip.numConnectedInputs++;
			}

			// Pass 4: reset borrowed counter to 0 and release scratch references for GC
			for (int i = 0; i < validCount; i++)
			{
				sources[i].numInputsReceivedThisFrame = 0;
				sources[i] = null;
				targets[i] = null;
				targetChips[i] = null;
			}

			lookup?.Clear();
		}

		Dictionary<int, SimChip> GetOrBuildSubChipLookup()
		{
			if (SubChips.Length <= SubChipDictThreshold) return null;
			Dictionary<int, SimChip> dict = subChipLookup;
			if (dict != null) return dict;

			dict = new Dictionary<int, SimChip>(SubChips.Length);
			for (int i = 0; i < SubChips.Length; i++)
			{
				SimChip s = SubChips[i];
				if (s != null) dict[s.ID] = s;
			}

			subChipLookup = dict;
			return dict;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		bool TryGetSimPinFast(PinAddress address, Dictionary<int, SimChip> lookup, out SimPin pin, out SimChip ownerSubChip)
		{
			int ownerID = address.PinOwnerID;
			int pinID = address.PinID;

			SimChip sub = null;
			if (lookup != null)
			{
				lookup.TryGetValue(ownerID, out sub);
			}
			else
			{
				SimChip[] subs = SubChips;
				for (int i = 0; i < subs.Length; i++)
				{
					if (subs[i].ID == ownerID)
					{
						sub = subs[i];
						break;
					}
				}
			}

			if (sub != null)
			{
				SimPin[] ins = sub.InputPins;
				for (int i = 0; i < ins.Length; i++)
				{
					if (ins[i].ID == pinID)
					{
						pin = ins[i];
						ownerSubChip = sub;
						return true;
					}
				}

				SimPin[] outs = sub.OutputPins;
				for (int i = 0; i < outs.Length; i++)
				{
					if (outs[i].ID == pinID)
					{
						pin = outs[i];
						ownerSubChip = sub;
						return true;
					}
				}
			}

			SimPin[] selfIns = InputPins;
			for (int i = 0; i < selfIns.Length; i++)
			{
				if (selfIns[i].ID == ownerID)
				{
					pin = selfIns[i];
					ownerSubChip = null;
					return true;
				}
			}

			SimPin[] selfOuts = OutputPins;
			for (int i = 0; i < selfOuts.Length; i++)
			{
				if (selfOuts[i].ID == ownerID)
				{
					pin = selfOuts[i];
					ownerSubChip = null;
					return true;
				}
			}

			pin = null;
			ownerSubChip = null;
			return false;
		}

		public void UpdateInternalState(uint[] source)
		{
			if (InternalState == null) return;
			if (source == null || source.Length == 0)
			{
				Array.Clear(InternalState, 0, InternalState.Length);
				return;
			}
			int copyLen = Math.Min(source.Length, InternalState.Length);
			Array.Copy(source, InternalState, copyLen);
			if (copyLen < InternalState.Length)
			{
				Array.Clear(InternalState, copyLen, InternalState.Length - copyLen);
			}
		}

		public void Sim_PropagateInputs()
		{
			int length = InputPins.Length;
			for (int i = 0; i < length; i++)
			{
				InputPins[i].PropagateSignal();
			}
		}

		public void Sim_PropagateOutputs()
		{
			int length = OutputPins.Length;
			for (int i = 0; i < length; i++)
			{
				OutputPins[i].PropagateSignal();
			}

			numInputsReady = 0; // Reset for next frame
		}

		public bool Sim_IsReady() => numInputsReady == numConnectedInputs;

		public (bool success, SimChip chip) TryGetSubChipFromID(int id)
		{
			if (isLazy) EnsureMaterialized();
			Dictionary<int, SimChip> lookup = subChipLookup;
			if (lookup != null)
			{
				return lookup.TryGetValue(id, out SimChip found) ? (true, found) : (false, null);
			}

			SimChip[] subs = SubChips;
			if (subs.Length > SubChipDictThreshold)
			{
				lookup = GetOrBuildSubChipLookup();
				return lookup.TryGetValue(id, out SimChip found) ? (true, found) : (false, null);
			}

			for (int i = 0; i < subs.Length; i++)
			{
				SimChip s = subs[i];
				if (s != null && s.ID == id)
				{
					return (true, s);
				}
			}

			return (false, null);
		}

		public bool TryGetSubChipFromID(int id, out SimChip chip)
		{
			(bool ok, SimChip found) = TryGetSubChipFromID(id);
			chip = found;
			return ok;
		}

		public SimChip GetSubChipFromID(int id)
		{
			(bool success, SimChip chip) = TryGetSubChipFromID(id);
			if (success) return chip;

			throw new Exception("Failed to find subchip with id " + id);
		}

		public bool TryGetSimPinFromAddressWithChip(PinAddress address, out SimPin pin, out SimChip chip)
		{
			if (isLazy) EnsureMaterialized();
			return TryGetSimPinFast(address, GetOrBuildSubChipLookup(), out pin, out chip);
		}

		public bool TryGetSimPinFromAddress(PinAddress address, out SimPin pin)
		{
			if (isLazy) EnsureMaterialized();
			return TryGetSimPinFast(address, GetOrBuildSubChipLookup(), out pin, out _);
		}

		public (SimPin pin, SimChip chip) GetSimPinFromAddressWithChip(PinAddress address)
		{
			if (TryGetSimPinFromAddressWithChip(address, out SimPin pin, out SimChip chip))
			{
				return (pin, chip);
			}

			throw new Exception("Failed to find pin with address: " + address.PinID + ", " + address.PinOwnerID);
		}

		public SimPin GetSimPinFromAddress(PinAddress address)
		{
			if (TryGetSimPinFromAddress(address, out SimPin pin))
			{
				return pin;
			}

			throw new Exception("Failed to find pin with address: " + address.PinID + ", " + address.PinOwnerID);
		}

		public void RemoveSubChip(int id)
		{
			SimChip[] subs = SubChips;
			int matchCount = 0;
			for (int i = 0; i < subs.Length; i++)
			{
				if (subs[i].ID == id) matchCount++;
			}

			if (matchCount == 0) return;

			SimChip[] next = subs.Length == matchCount ? Array.Empty<SimChip>() : new SimChip[subs.Length - matchCount];
			int w = 0;
			for (int i = 0; i < subs.Length; i++)
			{
				if (subs[i].ID != id) next[w++] = subs[i];
			}

			SubChips = next;
			subChipLookup = null;
		}

		public void AddPin(SimPin pin, bool isInput)
		{
			if (isInput)
			{
				Array.Resize(ref InputPins, InputPins.Length + 1);
				InputPins[^1] = pin;
			}
			else
			{
				Array.Resize(ref OutputPins, OutputPins.Length + 1);
				OutputPins[^1] = pin;
			}
		}

		static SimPin CreateSimPinFromDescription(PinDescription desc, bool isInput, SimChip parent) => new(desc.ID, isInput, parent, (byte)desc.BitCount);

		public void RemovePin(int removePinID)
		{
			InputPins = RemovePinFromArray(InputPins, removePinID);
			OutputPins = RemovePinFromArray(OutputPins, removePinID);
		}

		static SimPin[] RemovePinFromArray(SimPin[] pins, int removePinID)
		{
			int matchCount = 0;
			for (int i = 0; i < pins.Length; i++)
			{
				if (pins[i].ID == removePinID) matchCount++;
			}

			if (matchCount == 0) return pins;

			SimPin[] next = pins.Length == matchCount ? Array.Empty<SimPin>() : new SimPin[pins.Length - matchCount];
			int w = 0;
			for (int i = 0; i < pins.Length; i++)
			{
				if (pins[i].ID != removePinID) next[w++] = pins[i];
			}

			return next;
		}

		public void AddSubChip(SimChip subChip)
		{
			Array.Resize(ref SubChips, SubChips.Length + 1);
			SubChips[^1] = subChip;
			subChipLookup = null;
		}

		public void AddConnection(PinAddress sourcePinAddress, PinAddress targetPinAddress)
		{
			if (!TryGetSimPinFromAddress(sourcePinAddress, out SimPin sourcePin)) return;
			if (!TryGetSimPinFromAddressWithChip(targetPinAddress, out SimPin targetPin, out SimChip targetChip)) return;

			Array.Resize(ref sourcePin.ConnectedTargetPins, sourcePin.ConnectedTargetPins.Length + 1);
			sourcePin.ConnectedTargetPins[^1] = targetPin;
			targetPin.numInputConnections++;
			if (targetPin.numInputConnections == 1 && targetChip != null) targetChip.numConnectedInputs++;
		}

		public void RemoveConnection(PinAddress sourcePinAddress, PinAddress targetPinAddress)
		{
			if (!TryGetSimPinFromAddress(sourcePinAddress, out SimPin sourcePin)) return;
			if (!TryGetSimPinFromAddressWithChip(targetPinAddress, out SimPin removeTargetPin, out SimChip targetChip)) return;

			SimPin[] targets = sourcePin.ConnectedTargetPins;
			// Remove first matching connection
			for (int i = 0; i < targets.Length; i++)
			{
				if (targets[i] == removeTargetPin)
				{
					SimPin[] newArray = targets.Length == 1 ? Array.Empty<SimPin>() : new SimPin[targets.Length - 1];
					Array.Copy(targets, 0, newArray, 0, i);
					Array.Copy(targets, i + 1, newArray, i, targets.Length - i - 1);
					sourcePin.ConnectedTargetPins = newArray;

					removeTargetPin.numInputConnections -= 1;
					if (removeTargetPin.numInputConnections == 0)
					{
						PinState.SetAllDisconnected(ref removeTargetPin.State);
						PinState.SetAllDisconnectedHi(ref removeTargetPin.StateHi);
						removeTargetPin.latestSourceID = -1;
						removeTargetPin.latestSourceParentChipID = -1;
						if (targetChip != null) removeTargetPin.parentChip.numConnectedInputs--;
					}

					break;
				}
			}
		}
	}
}