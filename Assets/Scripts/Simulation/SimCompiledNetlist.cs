using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using DLS.Description;

namespace DLS.Simulation
{
	// Flat Structure-of-Arrays (SoA) / Compressed Sparse Row (CSR) event-driven simulation engine.
	// Compiles a hierarchical SimChip tree into:
	//   - Direct flattened signals (all single-driver custom-chip & bus pass-through wires collapsed)
	//   - Native single-opcode 1-bit gates (Not, And, Nand, Or, Nor, Xor, Xnor, Buf1, inline Lut2/3/4, DLatch)
	//   - Shared 64-bit bit-sliced compiled LUTs for pure acyclic binary-output combinational subchips
	//   - High-fanout active-enable fanout gating for DLatch, And, and TriState (skips sleeping RAM cells!)
	//   - Dead-sink removal for BusTerminus, SevenSegmentDisplay, DisplayLED (synced on demand at UI rate)
	//   - Iterative Tarjan SCC condensation + Kahn's O(V + E) topological sort (upstream latches strictly precede downstream)
	//   - 4-level hierarchical ulong dirty bitset for O(1) amortized event-driven evaluation
	//   - Shared InternalState uint[] references with original SimChip objects (live ROM/Key/Pulse/Display sync)
	//   - On-demand SyncObservedChip() for UI rendering, embedded displays, wire colours, and View Mode
	internal sealed class SimCompiledNetlist
	{
		const uint Disconnected = PinState.AllDisconnected;
		const uint SingleBitMask = PinState.SingleBitMask;
		const uint NibbleMask = PinState.NibbleMask;

		const int SignalDisconnected = 0;
		const int SignalLow = 1;
		const int SignalHigh = 2;

		const int MaxLutInputBitsAlways = 10;     // up to 1024 entries
		const int MaxLutInputBitsLargeChip = 12;  // up to 4096 entries when >= 16 NANDs
		const int LargeChipMinNands = 16;
		const int MaxLutOutputBits = 32;
		const int MaxLutPins = 16;
		const int MaxDLatchNands = 14;
		const int GatedFanoutThreshold = 16;      // gate data/store signals fanning out to >= 16 DLatch/And/TriState nodes
		const int LargeBusThreshold = 64;         // O(1) incremental bit-counter for MultiDriver buses with >= 64 drivers

		const byte FlagHasBackEdgeIn = 1 << 0;
		const byte FlagHasBackEdgeOut = 1 << 1;
		const byte FlagIsBusMultiDriver = 1 << 2;
		const byte FlagIsGatedConsumer = 1 << 3;
		const byte FlagHasGatedFanout = 1 << 4;
		const byte FlagFeedsLargeBus = 1 << 5;
		const byte FlagDLatchInvertOut0 = 1 << 6;
		const byte FlagWide = 1 << 7; // node operates on a wide (17-32 bit) signal: also read/write signalsHi

		static readonly byte[] DeBruijn64 =
		{
			0, 1, 48, 2, 57, 49, 28, 3,
			61, 58, 50, 42, 38, 29, 17, 4,
			62, 55, 59, 36, 53, 51, 43, 22,
			45, 39, 33, 30, 24, 18, 12, 5,
			63, 47, 56, 27, 60, 41, 37, 16,
			54, 35, 52, 21, 44, 32, 23, 11,
			46, 26, 40, 15, 34, 20, 31, 10,
			25, 14, 19, 9, 13, 8, 7, 6
		};

		enum OpCode : byte
		{
			Nand,
			Not,
			And,
			Or,
			Nor,
			Xor,
			Xnor,
			Buf1,
			Copy,
			DLatch,      // In0 = Data, In1 = Enable (active-high transparent latch)
			Lut2_1,
			Lut3_1,
			Lut4_1,
			Lut1Out,
			LutMultiOut,
			TriState,         // In0 = Data, In1 = Enable
			MultiDriver,
			MultiDriverLarge, // Aux = largeBuses index (O(1) incremental bit count for >= 16 drivers)
			Clock,
			Pulse,
			Key,
			Split_4To1,
			Split_8To4,
			Split_8To1,
			Merge_1To4,
			Merge_4To8,
			Merge_1To8,
			DisplayRGB,
			DisplayRGB64,     // 64x64 12-bit double-buffered RGB display (X, Y, R, G, B, RST, WR, REF, CLK -> R, G, B)
			DisplayDot,
			DisplayDot128,    // 128x64 1-bit bit-packed double-buffered monochrome display (X, Y, PX, RST, WR, REF, CLK -> PX)
			Ram8Bit,
			RamPacked,        // Packed 4-bytes/uint synchronous byte RAM (256B, 4KB, 128KB, 1MB)
			Rom256x16,
			RomPacked,        // Packed 4-bytes/uint persistent byte ROM (4KB, 64KB)
			Keyboard,         // ASCII 64-byte FIFO input (NEXT, CLEAR, CLOCK -> KEY[8], READY[1])
			Rng8Bit,          // 8-bit hardware entropy PCG-32 (CLOCK -> OUT[8]; free-runs when CLOCK unwired)
			Halt,             // 1-bit rising-edge simulation pause breakpoint (HALT -> none)
			SplitVar,         // Variable-width splitter (Aux = big<<8 | small; Community-Edit port)
			MergeVar,         // Variable-width merger (Aux = big<<8 | small)
			CopyWide,         // Wide (17-32 bit) cycle-break copy: duplicates both packed words
			StateOut,         // Community-Edit port: BUTTON/TOGGLE/CONSTANT-8 (Aux = state index; Flags bit0 = 8-bit mask)
			Detector,         // Community-Edit port: 0/1/Z input detector ("0","1","Z" outputs)
			Eeprom256x16,     // Community-Edit port: persistent 256x16 EEPROM (rising-edge write)
			Rtc,              // Community-Edit port: unix TIME[32] output
			RgbTouch,         // Community-Edit port: 16x16 RGB touchscreen (touch -> TOUCH POS/TOUCHED)
			Sps               // Community-Edit port: SPCT[16], SPS[16] + overflow flags
		}

		// 32-byte compact node layout (2 nodes per 64-byte cache line)
		struct FlatNode
		{
			public OpCode Op;
			public byte Flags;
			public byte InCount;
			public byte OutCount;
			public int In0;         // sig0 (or aux start); for gated And/DLatch/TriState: ALWAYS the gated (data) input
			public int In1;         // sig1 (or aux end / lutIdx); for gated And/DLatch/TriState: ALWAYS the ungated (enable) input
			public int In2;         // sig2 / gated group index (when FlagIsGatedConsumer set)
			public int OutBase;     // first contiguous output signal index
			public int FanoutStart; // direct CSR slice when OutCount == 1
			public int FanoutEnd;
			public int Aux;         // inline LUT truth table / state index / gated slot index (when FlagIsGatedConsumer set)
		}

		// Dynamic 4-level bitset for high-fanout signals feeding disabled DLatch / And / TriState nodes
		// Supports up to 64^4 = 16,777,216 targets per signal with O(active) wakeups.
		sealed class GatedFanoutGroup
		{
			public readonly int[] Targets;      // consumer node indices in ascending topo order
			public readonly ulong[] ActiveL0;   // 1 bit per target: set iff target's enable input == 1
			public readonly ulong[] ActiveL1;   // summary of ActiveL0
			public readonly ulong[] ActiveL2;   // summary of ActiveL1
			public ulong ActiveL3;              // summary of ActiveL2
			public readonly bool HasBackEdge;

			public GatedFanoutGroup(int[] targets, bool hasBackEdge)
			{
				Targets = targets;
				HasBackEdge = hasBackEdge;
				int l0Len = (targets.Length + 63) >> 6;
				int l1Len = (l0Len + 63) >> 6;
				int l2Len = (l1Len + 63) >> 6;
				ActiveL0 = new ulong[l0Len];
				ActiveL1 = new ulong[l1Len];
				ActiveL2 = new ulong[l2Len];
			}

			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			public void SetActive(int slot, bool enabled)
			{
				int i0 = slot >> 6;
				ulong bit0 = 1UL << (slot & 63);
				ulong w0 = ActiveL0[i0];
				if (enabled)
				{
					if ((w0 & bit0) != 0) return;
					ActiveL0[i0] = w0 | bit0;
					if (w0 != 0) return;
					int i1 = i0 >> 6;
					ulong w1 = ActiveL1[i1];
					ActiveL1[i1] = w1 | (1UL << (i0 & 63));
					if (w1 != 0) return;
					int i2 = i1 >> 6;
					ulong w2 = ActiveL2[i2];
					ActiveL2[i2] = w2 | (1UL << (i1 & 63));
					if (w2 == 0) ActiveL3 |= 1UL << (i2 & 63);
				}
				else
				{
					if ((w0 & bit0) == 0) return;
					w0 &= ~bit0;
					ActiveL0[i0] = w0;
					if (w0 != 0) return;
					int i1 = i0 >> 6;
					ulong w1 = ActiveL1[i1] & ~(1UL << (i0 & 63));
					ActiveL1[i1] = w1;
					if (w1 != 0) return;
					int i2 = i1 >> 6;
					ulong w2 = ActiveL2[i2] & ~(1UL << (i1 & 63));
					ActiveL2[i2] = w2;
					if (w2 == 0) ActiveL3 &= ~(1UL << (i2 & 63));
				}
			}
		}

		// O(1) incremental active-driver bit counters for MultiDriver buses with >= LargeBusThreshold drivers
		sealed class LargeBus
		{
			public readonly int[] Count0 = new int[16];
			public readonly int[] Count1 = new int[16];
			public int Upper15ZeroCount; // fast path for 1-bit binary drivers (0x00000000 / 0x00000001): bits 1..15 all driven 0
			public uint Mask0;
			public uint Mask1;

			public void AddInitial(uint val, int weight)
			{
				if (val == Disconnected) return;
				if ((val & ~1u) == 0)
				{
					Upper15ZeroCount += weight;
					if (val == 0) { Count0[0] += weight; Mask0 |= 1u; }
					else { Count1[0] += weight; Mask1 |= 1u; }
					return;
				}
				uint drv = (~(val >> 16)) & 0xFFFFu;
				uint ones = val & drv;
				uint zeros = drv & ~ones;
				while (ones != 0)
				{
					int b = TrailingZeroCount(ones);
					ones &= ones - 1u;
					Count1[b] += weight;
					Mask1 |= 1u << b;
				}
				while (zeros != 0)
				{
					int b = TrailingZeroCount(zeros);
					zeros &= zeros - 1u;
					Count0[b] += weight;
					Mask0 |= 1u << b;
				}
			}

			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			public void UpdateValue(uint oldVal, uint newVal, int weight)
			{
				if (oldVal != Disconnected)
				{
					if ((oldVal & ~1u) == 0)
					{
						Upper15ZeroCount -= weight;
						if (oldVal == 0) { if ((Count0[0] -= weight) == 0) Mask0 &= ~1u; }
						else { if ((Count1[0] -= weight) == 0) Mask1 &= ~1u; }
					}
					else
					{
						RemoveGeneral(oldVal, weight);
					}
				}
				if (newVal != Disconnected)
				{
					if ((newVal & ~1u) == 0)
					{
						Upper15ZeroCount += weight;
						if (newVal == 0) { Count0[0] += weight; Mask0 |= 1u; }
						else { Count1[0] += weight; Mask1 |= 1u; }
					}
					else
					{
						AddGeneral(newVal, weight);
					}
				}
			}

			void RemoveGeneral(uint val, int weight)
			{
				uint drv = (~(val >> 16)) & 0xFFFFu;
				uint ones = val & drv;
				uint zeros = drv & ~ones;
				int[] c0 = Count0;
				int[] c1 = Count1;
				uint m0 = Mask0;
				uint m1 = Mask1;
				while (zeros != 0)
				{
					int b = TrailingZeroCount(zeros);
					zeros &= zeros - 1u;
					if ((c0[b] -= weight) == 0) m0 &= ~(1u << b);
				}
				while (ones != 0)
				{
					int b = TrailingZeroCount(ones);
					ones &= ones - 1u;
					if ((c1[b] -= weight) == 0) m1 &= ~(1u << b);
				}
				Mask0 = m0;
				Mask1 = m1;
			}

			void AddGeneral(uint val, int weight)
			{
				uint drv = (~(val >> 16)) & 0xFFFFu;
				uint ones = val & drv;
				uint zeros = drv & ~ones;
				int[] c0 = Count0;
				int[] c1 = Count1;
				uint m0 = Mask0;
				uint m1 = Mask1;
				while (zeros != 0)
				{
					int b = TrailingZeroCount(zeros);
					zeros &= zeros - 1u;
					c0[b] += weight;
					m0 |= 1u << b;
				}
				while (ones != 0)
				{
					int b = TrailingZeroCount(ones);
					ones &= ones - 1u;
					c1[b] += weight;
					m1 |= 1u << b;
				}
				Mask0 = m0;
				Mask1 = m1;
			}
		}

		struct BusDriverRef
		{
			public int BusIndex;
			public int Weight;
		}

		struct BuzzerBinding
		{
			public int FreqSignal;
			public int VolumeSignal;
		}

		struct CollapsedChipInfo
		{
			public SimChip Chip;
			public int[] InputSignals;
			public int OutputSignal0; // used for DLatch View Mode seeding
			public bool IsDLatch;
			public byte DLatchQPinIdx;
			public SimChip[] TopoOrder; // lazily computed only if user enters View Mode inside this chip
		}

		struct PinSyncBinding
		{
			public SimPin Pin;
			public int Signal;
			public int SignalHi; // -1 when the signal is not wide
		}

		struct ColorSyncBinding
		{
			public SimPin TargetPin;
			public SimPin[] DirectDrivers;
			public int[] DriverSignals;
			public int[] DriverSignalsHi; // null for narrow circuits; per-driver wide-signal index or -1 (Community-Edit port)
			public int SingleSourceID;
			public int SingleSourceParentID;
		}

		sealed class ObservedChipSync
		{
			public SimChip Chip;
			public int CollapsedIndex = -1; // >= 0 if Chip is inside a LUT/DLatch-collapsed subtree
			public PinSyncBinding[] InputPins;
			public PinSyncBinding[] OutputAndSubchipPins;
			public ColorSyncBinding[] ColorBindings;
		}

		sealed class LutTemplate
		{
			public OpCode SpecializedOp;
			public int ConstSignal = -1;
			public int InlineTruthTable;
			public uint[] Table;
			public byte[] InPinShifts;
			public uint[] InPinMasks;
			public byte[] OutPinShifts;
			public uint[] OutPinMasks;
			public bool[] OutPinIsDisconnected;
			public int BinaryOutCount;
			public int TotalInBits;
			public bool AllInputsSingleBit;
			public int NandCount;
			public bool IsDLatch;
			public byte DLatchDataPinIdx;
			public byte DLatchEnablePinIdx;
			public bool DLatchHasQBar;
			public bool DLatchInvertOut0;
		}

		// ---- Runtime flat arrays ----
		public readonly SimChip RootChip;
		public readonly int NodeCount;
		public readonly int SignalCount;
		public readonly int LutInstanceCount;
		public readonly int GatedGroupCount;

		readonly FlatNode[] nodes;
		readonly uint[] signals;
		readonly uint[] signalsHi; // null when no wide (17-32 bit) signals exist -> zero overhead for existing circuits
		readonly bool[] sigIsWide; // null when signalsHi is null
		readonly int[] auxInputs;
		readonly int[] fanoutNodes;
		readonly int[] sigFanoutStart;
		readonly int[] sigFanoutEnd;
		readonly int[] sigToGatedGroup;       // -1 if signal has no gated fanout group
		readonly GatedFanoutGroup[] gatedGroups;
		readonly LargeBus[] largeBuses;
		readonly int[] sigBusStart;           // null when largeBuses.Length == 0
		readonly int[] sigBusEnd;
		readonly BusDriverRef[] sigBusRefs;
		readonly uint[][] internalStates;
		readonly LutTemplate[] lutTemplates;
		readonly int[] clockNodes;
		readonly int[] keyNodes;
		readonly int[] keyboardNodes;
		readonly int[] freeRngNodes;
		// Nodes whose output depends on wall-clock / sim-speed rather than on their inputs (RTC, SPS).
		// Nothing else ever wakes them, so they are polled: scheduled every tick and at the start of every batch.
		readonly int[] polledNodes;
		readonly BuzzerBinding[] buzzers;
		readonly int[] cyclePartner;

		// 4-level hierarchical dirty bitset for current tick (supports up to 64^4 = 16,777,216 nodes)
		readonly ulong[] dirtyL0;
		readonly ulong[] dirtyL1;
		readonly ulong[] dirtyL2;
		ulong dirtyL3;

		// Dense next-tick dirty queue (deduplicated via nextDirtyBits)
		readonly ulong[] nextDirtyBits;
		readonly int[] nextDirtyList;
		int nextDirtyCount;

		// Thread-safe queue for main-thread internal-state edits (ROM, Key bind, Pulse width)
		readonly ConcurrentQueue<int> externalDirtyNodes = new();

		// Spontaneous change trackers
		uint lastClockOutput = 0xFFFFFFFFu;
		ulong lastKeyMask = ulong.MaxValue;
		ulong lastKeyMaskHi = ulong.MaxValue;
		int lastAsciiSeq = int.MinValue;
		uint raceSwapSeed;
		bool initializedFirstTick;

		// Mappings for UI / View Mode / live edits (never touched in inner sim loop)
		readonly Dictionary<int, int> rootInputPinIdToSignal;
		readonly Dictionary<SimPin, int> pinToSignal;
		readonly Dictionary<SimPin, List<SimPin>> multiDriverMap;
		readonly Dictionary<SimChip, int> chipToStateNodeIndex;
		readonly HashSet<SimChip> chipsContainingDisplays;
		readonly CollapsedChipInfo[] collapsedChips;
		Dictionary<SimChip, int> descendentToCollapsed;
		ObservedChipSync cachedObservedSync;

		public bool HasBuzzers => buzzers.Length > 0;
		public bool HasClocks => clockNodes.Length > 0;

		SimCompiledNetlist(
			SimChip rootChip,
			FlatNode[] nodes,
			uint[] signals,
			uint[] signalsHi,
			bool[] sigIsWide,
			int[] auxInputs,
			int[] fanoutNodes,
			int[] sigFanoutStart,
			int[] sigFanoutEnd,
			int[] sigToGatedGroup,
			GatedFanoutGroup[] gatedGroups,
			LargeBus[] largeBuses,
			int[] sigBusStart,
			int[] sigBusEnd,
			BusDriverRef[] sigBusRefs,
			uint[][] internalStates,
			LutTemplate[] lutTemplates,
			int[] clockNodes,
			int[] keyNodes,
			int[] keyboardNodes,
			int[] freeRngNodes,
			int[] polledNodes,
			BuzzerBinding[] buzzers,
			int[] cyclePartner,
			Dictionary<int, int> rootInputPinIdToSignal,
			Dictionary<SimPin, int> pinToSignal,
			Dictionary<SimPin, List<SimPin>> multiDriverMap,
			Dictionary<SimChip, int> chipToStateNodeIndex,
			HashSet<SimChip> chipsContainingDisplays,
			CollapsedChipInfo[] collapsedChips)
		{
			RootChip = rootChip;
			NodeCount = nodes.Length;
			SignalCount = signals.Length;
			LutInstanceCount = collapsedChips.Length;
			GatedGroupCount = gatedGroups.Length;
			this.nodes = nodes;
			this.signals = signals;
			this.signalsHi = signalsHi;
			this.sigIsWide = sigIsWide;
			this.auxInputs = auxInputs;
			this.fanoutNodes = fanoutNodes;
			this.sigFanoutStart = sigFanoutStart;
			this.sigFanoutEnd = sigFanoutEnd;
			this.sigToGatedGroup = sigToGatedGroup;
			this.gatedGroups = gatedGroups;
			this.largeBuses = largeBuses;
			this.sigBusStart = sigBusStart;
			this.sigBusEnd = sigBusEnd;
			this.sigBusRefs = sigBusRefs;
			this.internalStates = internalStates;
			this.lutTemplates = lutTemplates;
			this.clockNodes = clockNodes;
			this.keyNodes = keyNodes;
			this.keyboardNodes = keyboardNodes;
			this.freeRngNodes = freeRngNodes;
			this.polledNodes = polledNodes;
			this.buzzers = buzzers;
			this.cyclePartner = cyclePartner;
			this.rootInputPinIdToSignal = rootInputPinIdToSignal;
			this.pinToSignal = pinToSignal;
			this.multiDriverMap = multiDriverMap;
			this.chipToStateNodeIndex = chipToStateNodeIndex;
			this.chipsContainingDisplays = chipsContainingDisplays;
			this.collapsedChips = collapsedChips;

			int l0Len = (NodeCount + 63) >> 6;
			int l1Len = (l0Len + 63) >> 6;
			int l2Len = (l1Len + 63) >> 6;
			dirtyL0 = new ulong[l0Len];
			dirtyL1 = new ulong[l1Len];
			dirtyL2 = new ulong[l2Len];
			nextDirtyBits = new ulong[l0Len];
			nextDirtyList = new int[NodeCount];
			raceSwapSeed = Simulator.NextRandomUInt();

			ScheduleAllNow();
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static int TrailingZeroCount(ulong value)
		{
#if NETCOREAPP3_0_OR_GREATER
			return System.Numerics.BitOperations.TrailingZeroCount(value);
#else
			return DeBruijn64[((value & (0UL - value)) * 0x03F79D71B4CB0A89UL) >> 58];
#endif
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void ScheduleNow(int nodeIdx)
		{
			int i0 = nodeIdx >> 6;
			ulong bit0 = 1UL << (nodeIdx & 63);
			ulong w0 = dirtyL0[i0];
			if ((w0 & bit0) != 0) return;
			dirtyL0[i0] = w0 | bit0;
			if (w0 != 0) return;

			int i1 = i0 >> 6;
			ulong bit1 = 1UL << (i0 & 63);
			ulong w1 = dirtyL1[i1];
			dirtyL1[i1] = w1 | bit1;
			if (w1 != 0) return;

			int i2 = i1 >> 6;
			ulong bit2 = 1UL << (i1 & 63);
			ulong w2 = dirtyL2[i2];
			dirtyL2[i2] = w2 | bit2;
			if (w2 != 0) return;

			dirtyL3 |= 1UL << (i2 & 63);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		bool IsScheduledNow(int nodeIdx)
		{
			return (dirtyL0[nodeIdx >> 6] & (1UL << (nodeIdx & 63))) != 0;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void ClearScheduledNow(int nodeIdx)
		{
			int i0 = nodeIdx >> 6;
			ulong w0 = dirtyL0[i0] & ~(1UL << (nodeIdx & 63));
			dirtyL0[i0] = w0;
			if (w0 != 0) return;

			int i1 = i0 >> 6;
			ulong w1 = dirtyL1[i1] & ~(1UL << (i0 & 63));
			dirtyL1[i1] = w1;
			if (w1 != 0) return;

			int i2 = i1 >> 6;
			ulong w2 = dirtyL2[i2] & ~(1UL << (i1 & 63));
			dirtyL2[i2] = w2;
			if (w2 != 0) return;

			dirtyL3 &= ~(1UL << (i2 & 63));
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void ScheduleNext(int nodeIdx)
		{
			int wordIdx = nodeIdx >> 6;
			ulong bit = 1UL << (nodeIdx & 63);
			ulong w = nextDirtyBits[wordIdx];
			if ((w & bit) != 0) return;
			nextDirtyBits[wordIdx] = w | bit;
			nextDirtyList[nextDirtyCount++] = nodeIdx;
		}

		void ScheduleAllNow()
		{
			for (int i = 0; i < NodeCount; i++) ScheduleNow(i);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void ScheduleGatedGroup(int groupIdx, int currentFrontier, int alreadyRanNode)
		{
			GatedFanoutGroup grp = gatedGroups[groupIdx];
			ulong l3 = grp.ActiveL3;
			if (l3 == 0) return;

			ulong[] l2Arr = grp.ActiveL2;
			ulong[] l1Arr = grp.ActiveL1;
			ulong[] l0Arr = grp.ActiveL0;
			int[] targets = grp.Targets;
			bool checkBack = grp.HasBackEdge || alreadyRanNode >= 0;

			while (l3 != 0)
			{
				int b3 = TrailingZeroCount(l3);
				l3 &= l3 - 1UL;
				ulong l2 = l2Arr[b3];
				int base2 = b3 << 6;
				while (l2 != 0)
				{
					int b2 = TrailingZeroCount(l2);
					l2 &= l2 - 1UL;
					int i1 = base2 | b2;
					ulong l1 = l1Arr[i1];
					int base1 = i1 << 6;
					while (l1 != 0)
					{
						int b1 = TrailingZeroCount(l1);
						l1 &= l1 - 1UL;
						int i0 = base1 | b1;
						ulong l0 = l0Arr[i0];
						int base0 = i0 << 6;
						while (l0 != 0)
						{
							int b0 = TrailingZeroCount(l0);
							l0 &= l0 - 1UL;
							int dst = targets[base0 | b0];
							if (!checkBack || (dst > currentFrontier && dst != alreadyRanNode))
								ScheduleNow(dst);
							else
								ScheduleNext(dst);
						}
					}
				}
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void UpdateLargeBusesForSignal(int sigIdx, uint oldVal, uint newVal)
		{
			int bs = sigBusStart[sigIdx];
			int be = sigBusEnd[sigIdx];
			if (bs >= be) return;

			LargeBus[] buses = largeBuses;
			BusDriverRef[] refs = sigBusRefs;
			for (int i = bs; i < be; i++)
			{
				BusDriverRef r = refs[i];
				buses[r.BusIndex].UpdateValue(oldVal, newVal, r.Weight);
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void PromoteNextDirtyToCurrent()
		{
			int count = nextDirtyCount;
			if (count == 0) return;

			int[] list = nextDirtyList;
			ulong[] bits = nextDirtyBits;
			for (int i = 0; i < count; i++)
			{
				int idx = list[i];
				bits[idx >> 6] = 0;
				ScheduleNow(idx);
			}

			nextDirtyCount = 0;
		}

		public bool TryGetRootInputSignal(int pinID, out int signalIndex)
		{
			return rootInputPinIdToSignal.TryGetValue(pinID, out signalIndex);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void SetRootInputSignal(int signalIndex, uint value)
		{
			uint oldVal = signals[signalIndex];
			if (oldVal == value) return;
			signals[signalIndex] = value;
			if (sigBusStart != null) UpdateLargeBusesForSignal(signalIndex, oldVal, value);

			int start = sigFanoutStart[signalIndex];
			int end = sigFanoutEnd[signalIndex];
			int[] fanout = fanoutNodes;
			for (int i = start; i < end; i++)
			{
				ScheduleNow(fanout[i]);
			}

			int gIdx = sigToGatedGroup[signalIndex];
			if (gIdx >= 0) ScheduleGatedGroup(gIdx, -1, -1);
		}

		// Wide (17-32 bit) portion of a root dev input pin's player state. Handles its own fanout
		// scheduling because the player may toggle hi bits while the lo word stays unchanged.
		public void SetRootInputSignalHi(int signalIndex, uint value)
		{
			if (signalsHi == null || !sigIsWide[signalIndex]) return;
			if (signalsHi[signalIndex] == value) return;
			signalsHi[signalIndex] = value;

			int start = sigFanoutStart[signalIndex];
			int end = sigFanoutEnd[signalIndex];
			int[] fanout = fanoutNodes;
			for (int i = start; i < end; i++)
			{
				ScheduleNow(fanout[i]);
			}

			int gIdx = sigToGatedGroup[signalIndex];
			if (gIdx >= 0) ScheduleGatedGroup(gIdx, -1, -1);
		}

		// Thread-safe read of the live address currently applied to a built-in RAM chip
		public bool TryGetLiveRamAddress(SimChip chip, out int address)
		{
			address = 0;
			if (chip == null) return false;
			int byteCount = ChipTypeHelper.GetByteMemorySize(chip.ChipType);
			if (byteCount <= 0) return false;

			SimPin[] ins = chip.InputPins;
			uint raw;
			if (ins.Length == 2)
			{
				uint s0 = pinToSignal.TryGetValue(ins[0], out int i0) ? signals[i0] : 0u;
				uint s1 = pinToSignal.TryGetValue(ins[1], out int i1) ? signals[i1] : 0u;
				raw = ((s0 & 0xFFu) << 8) | (s1 & 0xFFu);
			}
			else if (ins.Length == 5)
			{
				uint s0 = pinToSignal.TryGetValue(ins[0], out int i0) ? signals[i0] : 0u;
				raw = s0 & 0xFFu;
			}
			else if (ins.Length == 6)
			{
				uint s0 = pinToSignal.TryGetValue(ins[0], out int i0) ? signals[i0] : 0u;
				uint s1 = pinToSignal.TryGetValue(ins[1], out int i1) ? signals[i1] : 0u;
				raw = ((s0 & 0xFu) << 8) | (s1 & 0xFFu);
			}
			else if (ins.Length == 7)
			{
				uint s0 = pinToSignal.TryGetValue(ins[0], out int i0) ? signals[i0] : 0u;
				uint s1 = pinToSignal.TryGetValue(ins[1], out int i1) ? signals[i1] : 0u;
				uint s2 = pinToSignal.TryGetValue(ins[2], out int i2) ? signals[i2] : 0u;
				raw = ((s0 & 0xFu) << 16) | ((s1 & 0xFFu) << 8) | (s2 & 0xFFu);
			}
			else
			{
				return false;
			}

			address = (int)(raw & (uint)(byteCount - 1));
			return true;
		}

		// Thread-safe: called from main thread when ROM/RAM contents, Key binding, or Pulse duration is edited live
		public void MarkChipInternalStateDirty(SimChip chip)
		{
			if (chip != null && chipToStateNodeIndex.TryGetValue(chip, out int nodeIdx))
			{
				externalDirtyNodes.Enqueue(nodeIdx);
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void DrainExternalDirtyNodes()
		{
			if (externalDirtyNodes.IsEmpty) return;
			while (externalDirtyNodes.TryDequeue(out int nodeIdx))
			{
				ScheduleNow(nodeIdx);
			}
		}

		// Execute one simulation tick. Assumes simulationFrame has already been incremented by caller.
		public void StepOneTick(long simFrame, int stepsPerClockTransition, ulong keyMask, SimAudio audioState, bool registerAudio)
		{
			if ((simFrame % 100L) == 0L)
			{
				raceSwapSeed = Simulator.NextRandomUInt();
			}

			if (nextDirtyCount > 0) PromoteNextDirtyToCurrent();
			DrainExternalDirtyNodes();

			// Wake clock nodes only when clock output actually changes
			int[] clocks = clockNodes;
			if (clocks.Length > 0)
			{
				uint clockVal = (stepsPerClockTransition > 0 && ((simFrame / stepsPerClockTransition) & 1L) == 0L) ? 1u : 0u;
				if (clockVal != lastClockOutput)
				{
					lastClockOutput = clockVal;
					for (int i = 0; i < clocks.Length; i++)
					{
						int cIdx = clocks[i];
						ref FlatNode cn = ref nodes[cIdx];
						int cOut = cn.OutBase;
						uint oldClockVal = signals[cOut];
						if (oldClockVal != clockVal)
						{
							signals[cOut] = clockVal;
							if ((cn.Flags & FlagFeedsLargeBus) != 0) UpdateLargeBusesForSignal(cOut, oldClockVal, clockVal);
							int fs = cn.FanoutStart;
							int fe = cn.FanoutEnd;
							int[] fo = fanoutNodes;
							for (int f = fs; f < fe; f++)
							{
								int dst = fo[f];
								if (dst > cIdx) ScheduleNow(dst);
								else ScheduleNext(dst);
							}
							if ((cn.Flags & FlagHasGatedFanout) != 0)
							{
								ScheduleGatedGroup(sigToGatedGroup[cOut], cIdx, -1);
							}
						}
					}
				}
			}

			// Wake key chips only when keyboard bitmask changes
			int[] keys = keyNodes;
			ulong keyMaskHi = SimKeyboardHelper.CurrentMaskHi;
			if (keys.Length > 0 && (keyMask != lastKeyMask || keyMaskHi != lastKeyMaskHi))
			{
				lastKeyMask = keyMask;
				lastKeyMaskHi = keyMaskHi;
				for (int i = 0; i < keys.Length; i++) ScheduleNow(keys[i]);
			}

			// Wake ASCII KEYBOARD FIFO chips only when new keystrokes arrive
			int[] kbds = keyboardNodes;
			if (kbds.Length > 0)
			{
				int curSeq = SimKeyboardHelper.AsciiSequence;
				if (curSeq != lastAsciiSeq)
				{
					lastAsciiSeq = curSeq;
					for (int i = 0; i < kbds.Length; i++) ScheduleNow(kbds[i]);
				}
			}

			// Wake free-running (unclocked) RNG chips every tick
			int[] rngs = freeRngNodes;
			for (int i = 0; i < rngs.Length; i++) ScheduleNow(rngs[i]);

			// Poll RTC / SPS chips (their outputs change with wall-clock time, not with their inputs)
			int[] polled = polledNodes;
			for (int i = 0; i < polled.Length; i++) ScheduleNow(polled[i]);

			if (dirtyL3 != 0)
			{
				DrainDirtyBitset(stepsPerClockTransition, simFrame, keyMask);
			}

			initializedFirstTick = true;

			if (registerAudio && buzzers.Length > 0 && audioState != null)
			{
				RegisterBuzzersOnce(audioState);
			}
		}

		// Execute a batch of ticks with exact quiescent fast-forwarding between clock transitions.
		// Optional deadlineTimestamp (Stopwatch ticks; 0 = unlimited) bounds wall-clock latency for responsive UI/edits.
		public int StepBatch(ref long simFrame, int stepsPerClockTransition, ulong keyMask, SimAudio audioState, int count, long deadlineTimestamp = 0)
		{
			if (count <= 0) return 0;

			DrainExternalDirtyNodes();
			// Polled nodes (RTC / SPS) must get at least one real tick per batch, otherwise the quiescent
			// fast-forward below would skip the whole batch and their outputs would never refresh.
			for (int i = 0; i < polledNodes.Length; i++) ScheduleNow(polledNodes[i]);
			if (keyNodes.Length > 0 && (keyMask != lastKeyMask || SimKeyboardHelper.CurrentMaskHi != lastKeyMaskHi))
			{
				lastKeyMask = keyMask;
				lastKeyMaskHi = SimKeyboardHelper.CurrentMaskHi;
				for (int i = 0; i < keyNodes.Length; i++) ScheduleNow(keyNodes[i]);
			}
			if (keyboardNodes.Length > 0)
			{
				int curSeq = SimKeyboardHelper.AsciiSequence;
				if (curSeq != lastAsciiSeq)
				{
					lastAsciiSeq = curSeq;
					for (int i = 0; i < keyboardNodes.Length; i++) ScheduleNow(keyboardNodes[i]);
				}
			}

			int remaining = count;
			int executed = 0;
			int activeTicksSinceCheck = 0;
			bool hasClocks = clockNodes.Length > 0;
			bool hasFreeRng = freeRngNodes.Length > 0;
			bool hasBuzzers = buzzers.Length > 0 && audioState != null;
			uint expectedClock = hasClocks
				? ((stepsPerClockTransition > 0 && (((simFrame + 1L) / stepsPerClockTransition) & 1L) == 0L) ? 1u : 0u)
				: 0u;

			while (remaining > 0)
			{
				if (initializedFirstTick && !hasFreeRng && dirtyL3 == 0 && nextDirtyCount == 0 && remaining > 1)
				{
					if (!hasClocks || stepsPerClockTransition <= 0)
					{
						if (!hasClocks || lastClockOutput == 0u)
						{
							long oldFrame = simFrame;
							simFrame += remaining;
							executed += remaining;
							if ((oldFrame / 100L) != (simFrame / 100L)) raceSwapSeed = Simulator.NextRandomUInt();
							if (hasBuzzers) RegisterBuzzersOnce(audioState);
							return executed;
						}
					}
					else if (lastClockOutput == expectedClock)
					{
						long nextFrame = simFrame + 1L;
						long period = stepsPerClockTransition;
						long mod = nextFrame % period;
						if (mod < 0) mod += period;
						long ticksUntilEdge = period - mod;
						if (ticksUntilEdge > 0)
						{
							int skip = ticksUntilEdge < remaining ? (int)ticksUntilEdge : remaining;
							long oldFrame = simFrame;
							simFrame += skip;
							if ((oldFrame / 100L) != (simFrame / 100L)) raceSwapSeed = Simulator.NextRandomUInt();
							remaining -= skip;
							executed += skip;
							if (remaining == 0)
							{
								if (hasBuzzers) RegisterBuzzersOnce(audioState);
								return executed;
							}
						}
					}
				}

				simFrame++;
				StepOneTick(simFrame, stepsPerClockTransition, keyMask, audioState, false);
				remaining--;
				executed++;

				// Stop immediately on the exact tick a HALT breakpoint chip fires
				if (Simulator.IsHaltRequested)
				{
					break;
				}

				if (deadlineTimestamp != 0 && remaining > 0 && (++activeTicksSinceCheck & 15) == 0)
				{
					if (Simulator.HasPendingModifications || Stopwatch.GetTimestamp() >= deadlineTimestamp)
					{
						break;
					}
				}

				if (hasClocks && remaining > 0)
				{
					expectedClock = (stepsPerClockTransition > 0 && (((simFrame + 1L) / stepsPerClockTransition) & 1L) == 0L) ? 1u : 0u;
				}
			}

			if (hasBuzzers) RegisterBuzzersOnce(audioState);
			return executed;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void RegisterBuzzersOnce(SimAudio audioState)
		{
			BuzzerBinding[] bz = buzzers;
			uint[] sigs = signals;
			for (int i = 0; i < bz.Length; i++)
			{
				int freqIdx = (int)(sigs[bz[i].FreqSignal] & 0xFFFFu);
				uint vol = sigs[bz[i].VolumeSignal] & 0xFFFFu;
				if (vol != 0) audioState.RegisterNote(freqIdx, vol);
			}
		}

		void DrainDirtyBitset(int stepsPerClockTransition, long simFrame, ulong keyMask)
		{
			ulong[] l0 = dirtyL0;
			ulong[] l1 = dirtyL1;
			ulong[] l2 = dirtyL2;
			FlatNode[] nodeArr = nodes;
			int[] partners = cyclePartner;
			uint swapSeed = raceSwapSeed;

			while (dirtyL3 != 0)
			{
				int i2 = TrailingZeroCount(dirtyL3);
				ulong w2 = l2[i2];
				int b2 = TrailingZeroCount(w2);
				int i1 = (i2 << 6) | b2;
				ulong w1 = l1[i1];
				int b1 = TrailingZeroCount(w1);
				int i0 = (i1 << 6) | b1;
				ulong w0 = l0[i0];
				int b0 = TrailingZeroCount(w0);

				w0 &= w0 - 1UL;
				l0[i0] = w0;
				if (w0 == 0)
				{
					w1 &= ~(1UL << b1);
					l1[i1] = w1;
					if (w1 == 0)
					{
						w2 &= ~(1UL << b2);
						l2[i2] = w2;
						if (w2 == 0) dirtyL3 &= ~(1UL << i2);
					}
				}

				int nodeIdx = (i0 << 6) | b0;
				ref FlatNode node = ref nodeArr[nodeIdx];

				// Symmetric cycle tie-breaker (preserves randomized SR-latch race outcomes)
				if ((node.Flags & FlagHasBackEdgeIn) != 0)
				{
					int partner = partners[nodeIdx];
					if (partner > nodeIdx && IsScheduledNow(partner))
					{
						// Full avalanche mix so even-strided repeated latch cells get independent 50/50 tie-breaks from tick 1
						uint hash = ((uint)nodeIdx * 0x9E3779B1u) ^ swapSeed;
						hash ^= hash >> 16;
						hash *= 0x85EBCA6Bu;
						hash ^= hash >> 13;
						if ((hash & 1u) != 0)
						{
							ClearScheduledNow(partner);
							EvaluateNode(partner, nodeIdx, -1, stepsPerClockTransition, simFrame, keyMask);
							EvaluateNode(nodeIdx, nodeIdx, partner, stepsPerClockTransition, simFrame, keyMask);
							continue;
						}
					}
				}

				EvaluateNode(nodeIdx, nodeIdx, -1, stepsPerClockTransition, simFrame, keyMask);
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		void EvaluateNode(int nodeIdx, int currentFrontier, int alreadyRanNode, int stepsPerClockTransition, long simFrame, ulong keyMask)
		{
			ref FlatNode node = ref nodes[nodeIdx];
			uint[] sigs = signals;
			uint newVal;
			// Community-Edit: hi-word tracking for wide ops (CopyWide / MultiDriver-wide). The hi word is
			// committed in the epilogue below so a hi-only change can still schedule fanout.
			uint newValHi = 0u;
			bool hiWritten = false;

			switch (node.Op)
			{
				case OpCode.Nand:
				{
					uint en = sigs[node.In1] & 1u;
					if ((node.Flags & FlagIsGatedConsumer) != 0)
					{
						gatedGroups[node.In2].SetActive(node.Aux, en != 0);
					}
					newVal = en != 0 ? ((sigs[node.In0] ^ 1u) & 1u) : 1u;
					break;
				}
				case OpCode.Not:
					newVal = (sigs[node.In0] ^ 1u) & 1u;
					break;
				case OpCode.And:
				{
					uint en = sigs[node.In1] & 1u;
					if ((node.Flags & FlagIsGatedConsumer) != 0)
					{
						gatedGroups[node.In2].SetActive(node.Aux, en != 0);
					}
					newVal = en != 0 ? (sigs[node.In0] & 1u) : 0u;
					break;
				}
				case OpCode.DLatch:
				{
					bool en = (sigs[node.In1] & 1u) != 0;
					if ((node.Flags & FlagIsGatedConsumer) != 0)
					{
						gatedGroups[node.In2].SetActive(node.Aux, en);
					}
					if (node.OutCount == 1)
					{
						if (en)
						{
							newVal = sigs[node.In0] & 1u;
						}
						else
						{
							uint cur = sigs[node.OutBase];
							if ((cur >> 16) == 0) return; // already initialized binary state: hold
							newVal = Simulator.RandomBool() ? 1u : 0u; // power-on latch state (like cross-coupled NANDs)
						}
					}
					else
					{
						int ob = node.OutBase;
						bool inv0 = (node.Flags & FlagDLatchInvertOut0) != 0;
						uint q;
						if (en)
						{
							q = sigs[node.In0] & 1u;
						}
						else
						{
							uint cur0 = sigs[ob];
							uint cur1 = sigs[ob + 1];
							if ((cur0 >> 16) == 0 && (cur1 >> 16) == 0) return; // already initialized: hold
							if ((cur0 >> 16) == 0) q = (cur0 & 1u) ^ (inv0 ? 1u : 0u);
							else if ((cur1 >> 16) == 0) q = (cur1 & 1u) ^ (inv0 ? 0u : 1u);
							else q = Simulator.RandomBool() ? 1u : 0u;
						}
						WriteMultiOutputSignal(ob, inv0 ? (q ^ 1u) : q, currentFrontier, alreadyRanNode);
						WriteMultiOutputSignal(ob + 1, inv0 ? q : (q ^ 1u), currentFrontier, alreadyRanNode);
						return;
					}
					break;
				}
				case OpCode.TriState:
				{
					bool en = (sigs[node.In1] & 1u) != 0;
					if ((node.Flags & FlagIsGatedConsumer) != 0)
					{
						gatedGroups[node.In2].SetActive(node.Aux, en);
					}
					newVal = en ? sigs[node.In0] : Disconnected;
					break;
				}
				case OpCode.Or:
					newVal = (sigs[node.In0] | sigs[node.In1]) & 1u;
					break;
				case OpCode.Nor:
					newVal = ((sigs[node.In0] | sigs[node.In1]) ^ 1u) & 1u;
					break;
				case OpCode.Xor:
					newVal = (sigs[node.In0] ^ sigs[node.In1]) & 1u;
					break;
				case OpCode.Xnor:
					newVal = ((sigs[node.In0] ^ sigs[node.In1]) ^ 1u) & 1u;
					break;
				case OpCode.Buf1:
					newVal = sigs[node.In0] & 1u;
					break;
				case OpCode.Copy:
					newVal = sigs[node.In0];
					break;
				case OpCode.CopyWide:
					newVal = sigs[node.In0];
					newValHi = signalsHi[node.In0];
					hiWritten = true;
					break;
				case OpCode.Lut2_1:
				{
					int idx = (int)((sigs[node.In0] & 1u) | ((sigs[node.In1] & 1u) << 1));
					newVal = (uint)((node.Aux >> idx) & 1);
					break;
				}
				case OpCode.Lut3_1:
				{
					int idx = (int)((sigs[node.In0] & 1u) | ((sigs[node.In1] & 1u) << 1) | ((sigs[node.In2] & 1u) << 2));
					newVal = (uint)((node.Aux >> idx) & 1);
					break;
				}
				case OpCode.Lut4_1:
				{
					int aStart = node.In0;
					int[] aux = auxInputs;
					int idx = (int)((sigs[aux[aStart]] & 1u)
						| ((sigs[aux[aStart + 1]] & 1u) << 1)
						| ((sigs[aux[aStart + 2]] & 1u) << 2)
						| ((sigs[aux[aStart + 3]] & 1u) << 3));
					newVal = (uint)((node.Aux >> idx) & 1);
					break;
				}
				case OpCode.Lut1Out:
				{
					LutTemplate tmpl = lutTemplates[node.In1];
					int idx = ComputeLutIndex(tmpl, node.In0, sigs);
					newVal = tmpl.Table[idx];
					break;
				}
				case OpCode.LutMultiOut:
				{
					LutTemplate tmpl = lutTemplates[node.In1];
					int idx = ComputeLutIndex(tmpl, node.In0, sigs);
					uint packed = tmpl.Table[idx];
					byte[] shifts = tmpl.OutPinShifts;
					uint[] masks = tmpl.OutPinMasks;
					int outBase = node.OutBase;
					int binCount = tmpl.BinaryOutCount;
					for (int o = 0; o < binCount; o++)
					{
						uint ov = (packed >> shifts[o]) & masks[o];
						WriteMultiOutputSignal(outBase + o, ov, currentFrontier, alreadyRanNode);
					}
					return;
				}
				case OpCode.MultiDriver:
				{
					int start = node.In0;
					int end = node.In1;
					int[] aux = auxInputs;
					uint driveOne = 0;
					uint driveZero = 0;

					for (int k = start; k < end; k++)
					{
						uint st = sigs[aux[k]];
						if (st == Disconnected) continue;
						uint driven = (~(st >> 16)) & 0xFFFFu;
						uint bits = st & driven;
						driveOne |= bits;
						driveZero |= driven & ~bits;
					}

					uint conflict = driveOne & driveZero;
					uint allTri = (~(driveOne | driveZero)) & 0xFFFFu;
					if (conflict == 0)
					{
						newVal = driveOne | (allTri << 16);
					}
					else
					{
						uint randBits = Simulator.NextRandomUInt() & conflict;
						newVal = (driveOne & ~conflict) | randBits | (allTri << 16);
						ScheduleNext(nodeIdx);
					}

					// Wide (17-32 bit) bus/pin: merge the hi words of all drivers the same way.
					// A driver is skipped for the hi word iff its lo word is fully disconnected
					// (wide runs drive/tristate as whole words).
					if ((node.Flags & FlagWide) != 0)
					{
						uint driveOneHi = 0;
						uint driveZeroHi = 0;
						for (int k = start; k < end; k++)
						{
							if (sigs[aux[k]] == Disconnected) continue;
							uint st = signalsHi[aux[k]];
							uint driven = (~(st >> 16)) & 0xFFFFu;
							uint bits = st & driven;
							driveOneHi |= bits;
							driveZeroHi |= driven & ~bits;
						}

					uint conflictHi = driveOneHi & driveZeroHi;
					uint allTriHi = (~(driveOneHi | driveZeroHi)) & 0xFFFFu;
					newValHi = conflictHi == 0
						? driveOneHi | (allTriHi << 16)
						: (driveOneHi & ~conflictHi) | (Simulator.NextRandomUInt() & conflictHi) | (allTriHi << 16);
					hiWritten = true;
					if (conflictHi != 0 && conflict == 0) ScheduleNext(nodeIdx);
					}
					break;
				}
				case OpCode.MultiDriverLarge:
				{
					LargeBus bus = largeBuses[node.Aux];
					uint m0 = bus.Mask0 | (bus.Upper15ZeroCount > 0 ? 0xFFFEu : 0u);
					uint m1 = bus.Mask1;
					uint conflict = m0 & m1;
					uint allTri = (~(m0 | m1)) & 0xFFFFu;
					if (conflict == 0)
					{
						newVal = m1 | (allTri << 16);
					}
					else
					{
						uint randBits = Simulator.NextRandomUInt() & conflict;
						newVal = (m1 & ~conflict) | randBits | (allTri << 16);
						ScheduleNext(nodeIdx);
					}
					break;
				}
				case OpCode.Clock:
					newVal = (stepsPerClockTransition > 0 && ((simFrame / stepsPerClockTransition) & 1L) == 0L) ? 1u : 0u;
					lastClockOutput = newVal;
					break;
				case OpCode.Pulse:
				{
					uint[] state = internalStates[node.Aux];
					uint inputState = sigs[node.In0];
					bool inputHigh = (inputState & 1u) == 1u;
					uint ticksRem = state[1];

					if (ticksRem == 0 && inputHigh && state[2] == 0)
					{
						ticksRem = state[0];
						state[1] = ticksRem;
					}

					if (ticksRem > 0)
					{
						state[1]--;
						newVal = PinState.LogicHigh;
						ScheduleNext(nodeIdx);
					}
					else
					{
						newVal = (inputState >> 16) != 0 ? Disconnected : PinState.LogicLow;
					}

					state[2] = inputHigh ? 1u : 0u;
					break;
				}
				case OpCode.Key:
				{
					uint[] state = internalStates[node.Aux];
					newVal = SimKeyboardHelper.KeyIsHeldFast(keyMask, SimKeyboardHelper.CurrentMaskHi, state[0]) ? 1u : 0u;
					break;
				}
				case OpCode.Split_4To1:
				{
					uint v = sigs[node.In0];
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, (v >> 3) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 1, (v >> 2) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 2, (v >> 1) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 3, v & SingleBitMask, currentFrontier, alreadyRanNode);
					return;
				}
				case OpCode.Split_8To4:
				{
					uint v = sigs[node.In0];
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, (v >> 4) & NibbleMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 1, v & NibbleMask, currentFrontier, alreadyRanNode);
					return;
				}
				case OpCode.Split_8To1:
				{
					uint v = sigs[node.In0];
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, (v >> 7) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 1, (v >> 6) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 2, (v >> 5) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 3, (v >> 4) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 4, (v >> 3) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 5, (v >> 2) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 6, (v >> 1) & SingleBitMask, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 7, v & SingleBitMask, currentFrontier, alreadyRanNode);
					return;
				}
				case OpCode.Merge_1To4:
				{
					int s = node.In0;
					int[] aux = auxInputs;
					newVal = (sigs[aux[s + 3]] & SingleBitMask)
						| ((sigs[aux[s + 2]] & SingleBitMask) << 1)
						| ((sigs[aux[s + 1]] & SingleBitMask) << 2)
						| ((sigs[aux[s + 0]] & SingleBitMask) << 3);
					break;
				}
				case OpCode.Merge_4To8:
				{
					uint inA = sigs[node.In0];
					uint inB = sigs[node.In1];
					uint bits = ((inB & 0xFFFFu) | (inA << 4)) & 0xFFFFu;
					uint tri = (inB & 0x000F0000u) | ((inA & 0x000F0000u) << 4);
					newVal = bits | tri;
					break;
				}
				case OpCode.Merge_1To8:
				{
					int s = node.In0;
					int[] aux = auxInputs;
					newVal = (sigs[aux[s + 7]] & SingleBitMask)
						| ((sigs[aux[s + 6]] & SingleBitMask) << 1)
						| ((sigs[aux[s + 5]] & SingleBitMask) << 2)
						| ((sigs[aux[s + 4]] & SingleBitMask) << 3)
						| ((sigs[aux[s + 3]] & SingleBitMask) << 4)
						| ((sigs[aux[s + 2]] & SingleBitMask) << 5)
						| ((sigs[aux[s + 1]] & SingleBitMask) << 6)
						| ((sigs[aux[s + 0]] & SingleBitMask) << 7);
					break;
				}
				case OpCode.SplitVar:
				{
					// Variable-width splitter: MSB-first groups of `small` bits (Aux = big << 8 | small)
					int small = node.Aux & 0xFF;
					int big = (node.Aux >> 8) & 0xFF;
					int count = big / small;
					int ob = node.OutBase;
					uint lo = sigs[node.In0];
					// No hi word -> bits 16-31 are disconnected, not driven LOW (0 would mean "all driven LOW")
					uint hi = (signalsHi != null && sigIsWide[node.In0]) ? signalsHi[node.In0] : PinState.AllDisconnectedHi;
					uint smallMask = (1u << small) - 1u;
					for (int i = 0; i < count; i++)
					{
						int loBit = big - (i + 1) * small; // lowest bit index of this group
						uint outVal;
						if (loBit + small <= 16)
						{
							outVal = ((lo >> loBit) & smallMask) | (((lo >> (loBit + 16)) & smallMask) << 16);
						}
						else if (loBit >= 16)
						{
							outVal = ((hi >> (loBit - 16)) & smallMask) | (((hi >> loBit) & smallMask) << 16);
						}
						else
						{
							// Group spans the 16-bit word boundary: compose per bit
							uint bits = 0;
							uint tri = 0;
							for (int b = 0; b < small; b++)
							{
								int idx = loBit + b;
								if (idx < 16)
								{
									bits |= ((lo >> idx) & 1u) << b;
									tri |= ((lo >> (idx + 16)) & 1u) << b;
								}
								else
								{
									bits |= ((hi >> (idx - 16)) & 1u) << b;
									tri |= ((hi >> idx) & 1u) << b;
								}
							}
							outVal = bits | (tri << 16);
						}
						WriteMultiOutputSignal(ob + i, outVal, currentFrontier, alreadyRanNode);
					}
					return;
				}
				case OpCode.MergeVar:
				{
					// Variable-width merger: MSB-first groups of `small` bits (Aux = big << 8 | small)
					int small = node.Aux & 0xFF;
					int big = (node.Aux >> 8) & 0xFF;
					int count = big / small;
					int s = node.In0;
					int[] aux = auxInputs;
					uint smallMask = (1u << small) - 1u;
					uint loRes = 0;
					uint hiRes = 0;
					for (int i = 0; i < count; i++)
					{
						int loBit = big - (i + 1) * small;
						uint v = sigs[aux[s + i]];
						uint bits = v & smallMask;
						uint tri = (v >> 16) & smallMask;
						if (loBit + small <= 16)
						{
							loRes |= bits << loBit;
							loRes |= tri << (loBit + 16);
						}
						else if (loBit >= 16)
						{
							hiRes |= bits << (loBit - 16);
							hiRes |= tri << loBit;
						}
						else
						{
							// Group spans the 16-bit word boundary: compose per bit
							for (int b = 0; b < small; b++)
							{
								int idx = loBit + b;
								uint bit = (v >> b) & 1u;
								uint bitTri = (v >> (b + 16)) & 1u;
								if (idx < 16)
								{
									loRes |= bit << idx;
									loRes |= bitTri << (idx + 16);
								}
								else
								{
									hiRes |= bit << (idx - 16);
									hiRes |= bitTri << idx;
								}
							}
						}
					}
					WriteMultiOutputSignal(node.OutBase, loRes, hiRes, currentFrontier, alreadyRanNode);
					return;
				}
				case OpCode.DisplayRGB:
				{
					const int addressSpace = 256;
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];

					uint addr = sigs[aux[s + 0]] & 0xFFu;
					bool clockHigh = (sigs[aux[s + 7]] & 1u) == 1u;
					bool isRisingEdge = clockHigh && state[addressSpace * 2] == 0;
					state[addressSpace * 2] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if ((sigs[aux[s + 4]] & 1u) == 1u)
						{
							Array.Clear(state, addressSpace, addressSpace);
						}
						else if ((sigs[aux[s + 5]] & 1u) == 1u)
						{
							uint r = sigs[aux[s + 1]] & 0xFFFFu;
							uint g = sigs[aux[s + 2]] & 0xFFFFu;
							uint b = sigs[aux[s + 3]] & 0xFFFFu;
							state[addr + addressSpace] = r | (g << 4) | (b << 8);
						}

						if ((sigs[aux[s + 6]] & 1u) == 1u)
						{
							Array.Copy(state, addressSpace, state, 0, addressSpace);
						}
					}

					uint colData = state[addr];
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, colData & 0xFu, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 1, (colData >> 4) & 0xFu, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 2, (colData >> 8) & 0xFu, currentFrontier, alreadyRanNode);
					return;
				}
				case OpCode.RgbTouch: // Community-Edit port: RGB touchscreen (touch outputs fed by draw thread via state)
				{
					const int addressSpace = 256;
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];

					uint addr = sigs[aux[s + 0]] & 0xFFu;
					bool clockHigh = (sigs[aux[s + 7]] & 1u) == 1u;
					bool isRisingEdge = clockHigh && state[addressSpace * 2] == 0;
					state[addressSpace * 2] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if ((sigs[aux[s + 4]] & 1u) == 1u)
						{
							Array.Clear(state, addressSpace, addressSpace);
						}
						else if ((sigs[aux[s + 5]] & 1u) == 1u)
						{
							uint r = sigs[aux[s + 1]] & 0xFu;
							uint g = sigs[aux[s + 2]] & 0xFu;
							uint b = sigs[aux[s + 3]] & 0xFu;
							state[addr + addressSpace] = r | (g << 4) | (b << 8);
						}

						if ((sigs[aux[s + 6]] & 1u) == 1u)
						{
							Array.Copy(state, addressSpace, state, 0, addressSpace);
						}
					}

					uint colData = state[addr];
					uint touchAddr = state[addressSpace * 2 + 1];
					uint touched = state[addressSpace * 2 + 2];
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, colData & 0xFu, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 1, (colData >> 4) & 0xFu, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 2, (colData >> 8) & 0xFu, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 3, touchAddr & 0xFFu, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 4, touched, currentFrontier, alreadyRanNode);
					return;
				}
				case OpCode.DisplayDot:
				{
					const int addressSpace = 256;
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];

					uint addr = sigs[aux[s + 0]] & 0xFFu;
					bool clockHigh = (sigs[aux[s + 5]] & 1u) == 1u;
					bool isRisingEdge = clockHigh && state[addressSpace * 2] == 0;
					state[addressSpace * 2] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if ((sigs[aux[s + 2]] & 1u) == 1u)
						{
							Array.Clear(state, addressSpace, addressSpace);
						}
						else if ((sigs[aux[s + 3]] & 1u) == 1u)
						{
							state[addr + addressSpace] = sigs[aux[s + 1]] & 0xFFFFu;
						}

						if ((sigs[aux[s + 4]] & 1u) == 1u)
						{
							Array.Copy(state, addressSpace, state, 0, addressSpace);
						}
					}

					newVal = (ushort)state[addr];
					break;
				}
				case OpCode.Ram8Bit:
				{
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];

					uint addr = sigs[aux[s + 0]] & 0xFFu;
					bool clockHigh = (sigs[aux[s + 4]] & 1u) == 1u;
					bool isRisingEdge = clockHigh && state[256] == 0;
					state[256] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if ((sigs[aux[s + 3]] & 1u) == 1u)
						{
							Array.Clear(state, 0, 256);
						}
						else if ((sigs[aux[s + 2]] & 1u) == 1u)
						{
							state[addr] = sigs[aux[s + 1]] & 0xFFFFu;
						}
					}

					newVal = (ushort)state[addr];
					break;
				}
				case OpCode.RamPacked:
				{
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];
					int wordCount = state.Length - 1;
					uint addr;
					int dIdx;
					if (node.InCount == 5)
					{
						addr = sigs[aux[s + 0]] & 0xFFu;
						dIdx = s + 1;
					}
					else if (node.InCount == 6)
					{
						addr = ((sigs[aux[s + 0]] & 0xFu) << 8) | (sigs[aux[s + 1]] & 0xFFu);
						dIdx = s + 2;
					}
					else
					{
						addr = (((sigs[aux[s + 0]] & 0xFu) << 16) | ((sigs[aux[s + 1]] & 0xFFu) << 8) | (sigs[aux[s + 2]] & 0xFFu)) & (uint)node.In1;
						dIdx = s + 3;
					}

					bool clockHigh = (sigs[aux[dIdx + 3]] & 1u) == 1u;
					bool isRisingEdge = clockHigh && state[wordCount] == 0;
					state[wordCount] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if ((sigs[aux[dIdx + 2]] & 1u) == 1u)
						{
							Array.Clear(state, 0, wordCount);
						}
						else if ((sigs[aux[dIdx + 1]] & 1u) == 1u)
						{
							int wIdx = (int)(addr >> 2);
							int sh = (int)((addr & 3u) << 3);
							uint val = sigs[aux[dIdx]] & 0xFFu;
							state[wIdx] = (state[wIdx] & ~(0xFFu << sh)) | (val << sh);
						}
					}

					newVal = (state[addr >> 2] >> (int)((addr & 3u) << 3)) & 0xFFu;
					break;
				}
				case OpCode.Rom256x16:
				{
					uint[] state = internalStates[node.Aux];
					uint addr = sigs[node.In0] & 0xFFu;
					uint data = state[addr];
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, (data >> 8) & 0xFFu, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 1, data & 0xFFu, currentFrontier, alreadyRanNode);
					return;
				}
			case OpCode.StateOut: // Community-Edit port: BUTTON / TOGGLE / CONSTANT-8 (state word -> output)
				{
					// In0 = output mask (1 or 0xFF), In1 = state word index (see EmitBuiltinNode)
					newVal = internalStates[node.Aux][node.In1] & (uint)node.In0;
					break;
				}
			case OpCode.Detector: // Community-Edit port: classify input as 0 / 1 / Z
				{
					uint s = sigs[node.In0];
					uint tri = (s >> 16) & 1u;
					uint bit = s & 1u;
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, ~tri & ~bit & 1u, currentFrontier, alreadyRanNode); // "0" pin
					WriteMultiOutputSignal(ob + 1, ~tri & bit & 1u, currentFrontier, alreadyRanNode); // "1" pin
					WriteMultiOutputSignal(ob + 2, tri, currentFrontier, alreadyRanNode); // "Z" pin
					return;
				}
			case OpCode.Eeprom256x16: // Community-Edit port: persistent 256x16 EEPROM (rising-edge write)
				{
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];
					uint addr = sigs[aux[s + 0]] & 0xFFu;
					bool clockHigh = (sigs[aux[s + 4]] & 1u) == 1u;
					bool isRisingEdge = clockHigh && state[256] == 0;
					state[256] = clockHigh ? 1u : 0u;

					if (isRisingEdge && (sigs[aux[s + 3]] & 1u) == 1u)
					{
						uint writeData = ((sigs[aux[s + 1]] & 0xFFu) << 8) | (sigs[aux[s + 2]] & 0xFFu);
						state[addr] = writeData;
					}

					uint data = state[addr];
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, (data >> 8) & 0xFFu, currentFrontier, alreadyRanNode); // OUT B (hi)
					WriteMultiOutputSignal(ob + 1, data & 0xFFu, currentFrontier, alreadyRanNode); // OUT A (lo)
					return;
				}
			case OpCode.Rtc: // Community-Edit port: unix TIME[32] (wide pin)
				{
					uint t = Simulator.CachedUnixTimeSeconds;
					internalStates[node.Aux][0] = t;
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, t & 0xFFFFu, (t >> 16) & 0xFFFFu, currentFrontier, alreadyRanNode);
					return;
				}
			case OpCode.Sps: // Community-Edit port: SPCT[16], SPS[16] + overflow flags
				{
					uint sps = Simulator.StepsPerSecond;
					uint spct = Simulator.StepsPerClockStat;
					internalStates[node.Aux][0] = sps;
					internalStates[node.Aux][1] = spct;
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, spct & 0xFFFFu, 0u, currentFrontier, alreadyRanNode); // SPCT[16]
					WriteMultiOutputSignal(ob + 1, sps & 0xFFFFu, 0u, currentFrontier, alreadyRanNode); // SPS[16]
					WriteMultiOutputSignal(ob + 2, (spct >> 16) != 0 ? 1u : 0u, 0u, currentFrontier, alreadyRanNode); // SPCT overflow
					WriteMultiOutputSignal(ob + 3, (sps >> 16) != 0 ? 1u : 0u, 0u, currentFrontier, alreadyRanNode); // SPS overflow
					return;
				}
				case OpCode.RomPacked:
				{
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];
					uint addr = (((sigs[aux[s + 0]] & 0xFFu) << 8) | (sigs[aux[s + 1]] & 0xFFu)) & (uint)node.In1;
					newVal = (state[addr >> 2] >> (int)((addr & 3u) << 3)) & 0xFFu;
					break;
				}
				case OpCode.DisplayRGB64:
				{
					const int pixelCount = 4096;
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];

					uint x = sigs[aux[s + 0]] & 0x3Fu;
					uint y = sigs[aux[s + 1]] & 0x3Fu;
					uint addr = (y << 6) | x;

					bool clockHigh = (sigs[aux[s + 8]] & 1u) == 1u;
					bool isRisingEdge = clockHigh && state[pixelCount * 2] == 0u;
					state[pixelCount * 2] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if ((sigs[aux[s + 5]] & 1u) == 1u)
						{
							Array.Clear(state, pixelCount, pixelCount);
						}
						else if ((sigs[aux[s + 6]] & 1u) == 1u)
						{
							uint r = sigs[aux[s + 2]] & 0xFu;
							uint g = sigs[aux[s + 3]] & 0xFu;
							uint b = sigs[aux[s + 4]] & 0xFu;
							state[addr + pixelCount] = r | (g << 4) | (b << 8);
						}

						if ((sigs[aux[s + 7]] & 1u) == 1u)
						{
							Array.Copy(state, pixelCount, state, 0, pixelCount);
						}
					}

					uint colData = state[addr];
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, colData & 0xFu, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 1, (colData >> 4) & 0xFu, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 2, (colData >> 8) & 0xFu, currentFrontier, alreadyRanNode);
					return;
				}
				case OpCode.DisplayDot128:
				{
					const int wordCount = 256; // 128 * 64 / 32
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];

					uint x = sigs[aux[s + 0]] & 0x7Fu;
					uint y = sigs[aux[s + 1]] & 0x3Fu;
					int wordIdx = (int)((y << 2) | (x >> 5));
					uint bitMask = 1u << (int)(x & 31u);

					bool clockHigh = (sigs[aux[s + 6]] & 1u) == 1u;
					bool isRisingEdge = clockHigh && state[wordCount * 2] == 0u;
					state[wordCount * 2] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if ((sigs[aux[s + 3]] & 1u) == 1u)
						{
							Array.Clear(state, wordCount, wordCount);
						}
						else if ((sigs[aux[s + 4]] & 1u) == 1u)
						{
							if ((sigs[aux[s + 2]] & 1u) == 1u) state[wordCount + wordIdx] |= bitMask;
							else state[wordCount + wordIdx] &= ~bitMask;
						}

						if ((sigs[aux[s + 5]] & 1u) == 1u)
						{
							Array.Copy(state, wordCount, state, 0, wordCount);
						}
					}

					newVal = (state[wordIdx] & bitMask) != 0u ? PinState.LogicHigh : PinState.LogicLow;
					break;
				}
				case OpCode.Keyboard:
				{
					int s = node.In0;
					int[] aux = auxInputs;
					uint[] state = internalStates[node.Aux];
					SimKeyboardHelper.StepKeyboardChip(
						state,
						(sigs[aux[s + 0]] & 1u) == 1u,
						(sigs[aux[s + 1]] & 1u) == 1u,
						(sigs[aux[s + 2]] & 1u) == 1u,
						out uint outKey,
						out uint outReady);
					int ob = node.OutBase;
					WriteMultiOutputSignal(ob + 0, outKey, currentFrontier, alreadyRanNode);
					WriteMultiOutputSignal(ob + 1, outReady, currentFrontier, alreadyRanNode);
					return;
				}
				case OpCode.Rng8Bit:
				{
					uint[] state = internalStates[node.Aux];
					if (node.In1 != 0)
					{
						newVal = SimChip.NextChipRngByte(state);
					}
					else
					{
						bool clockHigh = (sigs[node.In0] & 1u) == 1u;
						bool isRisingEdge = clockHigh && state[1] == 0u;
						state[1] = clockHigh ? 1u : 0u;
						if (isRisingEdge) SimChip.NextChipRngByte(state);
						newVal = state[0] & 0xFFu;
					}
					break;
				}
				case OpCode.Halt:
				{
					uint[] state = internalStates[node.Aux];
					bool haltHigh = (sigs[node.In0] & 1u) == 1u;
					bool isRisingEdge = haltHigh && state[0] == 0u;
					state[0] = haltHigh ? 1u : 0u;
					if (isRisingEdge) Simulator.TriggerHaltBreakpoint();
					return;
				}
				default:
					return;
			}

			int outSig = node.OutBase;
			uint oldVal = sigs[outSig];
			if (oldVal != newVal)
			{
				sigs[outSig] = newVal;
				if ((node.Flags & FlagFeedsLargeBus) != 0)
				{
					UpdateLargeBusesForSignal(outSig, oldVal, newVal);
				}
				int fStart = node.FanoutStart;
				int fEnd = node.FanoutEnd;
				int[] fo = fanoutNodes;

				if ((node.Flags & FlagHasBackEdgeOut) == 0 && alreadyRanNode < 0)
				{
					for (int f = fStart; f < fEnd; f++) ScheduleNow(fo[f]);
				}
				else
				{
					for (int f = fStart; f < fEnd; f++)
					{
						int dst = fo[f];
						if (dst > currentFrontier && dst != alreadyRanNode) ScheduleNow(dst);
						else ScheduleNext(dst);
					}
				}

				if ((node.Flags & FlagHasGatedFanout) != 0)
				{
					ScheduleGatedGroup(sigToGatedGroup[outSig], currentFrontier, alreadyRanNode);
				}
			}

			// Community-Edit fix: wide ops (CopyWide / MultiDriver-wide) may change ONLY the hi word.
			// The lo-gated block above skips fanout entirely when the lo word is unchanged, leaving
			// downstream nodes reading the stale hi word until the lo word happened to change
			// ("top bits of wide wires only updated when the bottom half changed"). Commit the hi
			// word here and schedule fanout explicitly on hi-only changes.
			if (hiWritten && signalsHi != null && sigIsWide[outSig] && signalsHi[outSig] != newValHi)
			{
				signalsHi[outSig] = newValHi;
				if (oldVal == newVal)
				{
					int fStart = node.FanoutStart;
					int fEnd = node.FanoutEnd;
					int[] fo = fanoutNodes;

					if ((node.Flags & FlagHasBackEdgeOut) == 0 && alreadyRanNode < 0)
					{
						for (int f = fStart; f < fEnd; f++) ScheduleNow(fo[f]);
					}
					else
					{
						for (int f = fStart; f < fEnd; f++)
						{
							int dst = fo[f];
							if (dst > currentFrontier && dst != alreadyRanNode) ScheduleNow(dst);
							else ScheduleNext(dst);
						}
					}

					if ((node.Flags & FlagHasGatedFanout) != 0)
					{
						ScheduleGatedGroup(sigToGatedGroup[outSig], currentFrontier, alreadyRanNode);
					}
				}
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		int ComputeLutIndex(LutTemplate tmpl, int auxStart, uint[] sigs)
		{
			int[] aux = auxInputs;
			int pinCount = tmpl.InPinShifts.Length;
			uint idx = 0;

			if (tmpl.AllInputsSingleBit)
			{
				for (int i = 0; i < pinCount; i++)
				{
					idx |= (sigs[aux[auxStart + i]] & 1u) << i;
				}
			}
			else
			{
				byte[] shifts = tmpl.InPinShifts;
				uint[] masks = tmpl.InPinMasks;
				for (int i = 0; i < pinCount; i++)
				{
					idx |= (sigs[aux[auxStart + i]] & masks[i]) << shifts[i];
				}
			}

			return (int)idx;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		// Hi-word-aware variant used by wide producers (MergeVar). The hi value is stored when the target
		// signal is wide. Community-Edit fix: when only the hi word changes (lo unchanged), the standard
		// lo write early-returns without scheduling fanout — downstream nodes kept the stale hi word until
		// the lo word happened to change. Schedule the fanout explicitly in that case.
		void WriteMultiOutputSignal(int sigIdx, uint newVal, uint newValHi, int currentFrontier, int alreadyRanNode)
		{
			if (signalsHi == null || !sigIsWide[sigIdx])
			{
				WriteMultiOutputSignal(sigIdx, newVal, currentFrontier, alreadyRanNode);
				return;
			}

			uint oldLo = signals[sigIdx];
			uint oldHi = signalsHi[sigIdx];
			if (oldLo == newVal)
			{
				if (oldHi == newValHi) return;
				signalsHi[sigIdx] = newValHi;
				int fStart = sigFanoutStart[sigIdx];
				int fEnd = sigFanoutEnd[sigIdx];
				int[] fo = fanoutNodes;
				for (int f = fStart; f < fEnd; f++)
				{
					int dst = fo[f];
					if (dst > currentFrontier && dst != alreadyRanNode) ScheduleNow(dst);
					else ScheduleNext(dst);
				}
				int gIdx = sigToGatedGroup[sigIdx];
				if (gIdx >= 0) ScheduleGatedGroup(gIdx, currentFrontier, alreadyRanNode);
				return;
			}

			signalsHi[sigIdx] = newValHi;
			WriteMultiOutputSignal(sigIdx, newVal, currentFrontier, alreadyRanNode);
		}

		void WriteMultiOutputSignal(int sigIdx, uint newVal, int currentFrontier, int alreadyRanNode)
		{
			uint oldVal = signals[sigIdx];
			if (oldVal == newVal) return;
			signals[sigIdx] = newVal;
			if (sigBusStart != null) UpdateLargeBusesForSignal(sigIdx, oldVal, newVal);

			int fStart = sigFanoutStart[sigIdx];
			int fEnd = sigFanoutEnd[sigIdx];
			int[] fo = fanoutNodes;
			for (int f = fStart; f < fEnd; f++)
			{
				int dst = fo[f];
				if (dst > currentFrontier && dst != alreadyRanNode) ScheduleNow(dst);
				else ScheduleNext(dst);
			}

			int gIdx = sigToGatedGroup[sigIdx];
			if (gIdx >= 0) ScheduleGatedGroup(gIdx, currentFrontier, alreadyRanNode);
		}

		// ---- On-demand UI / View Mode / Display synchronization (called ~60 Hz, NOT per sim tick) ----
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		bool SigIsWide(int sig) => sigIsWide != null && sigIsWide[sig];

		public void SyncObservedChip(SimChip viewedChip)
		{
			if (viewedChip == null) return;

			ObservedChipSync sync = cachedObservedSync;
			if (sync == null || sync.Chip != viewedChip)
			{
				sync = BuildObservedChipSync(viewedChip);
				cachedObservedSync = sync;
			}

			uint[] sigs = signals;

			if (sync.CollapsedIndex >= 0)
			{
				ref CollapsedChipInfo info = ref collapsedChips[sync.CollapsedIndex];
				SimChip collapsedRoot = info.Chip;
				if (collapsedRoot.IsLazy)
				{
					collapsedRoot.EnsureMaterialized();
					descendentToCollapsed = null; // allow entering newly materialized child chips
				}
				for (int i = 0; i < collapsedRoot.InputPins.Length; i++)
				{
					collapsedRoot.InputPins[i].State = sigs[info.InputSignals[i]];
				}

				if (info.TopoOrder == null)
				{
					info.TopoOrder = BuildCombinationalEvalOrder(collapsedRoot);
				}

				if (info.IsDLatch)
				{
					// Seed latch output Q so internal cross-coupled NANDs settle into exact live stored state
					int qIdx = info.DLatchQPinIdx;
					uint liveQ = sigs[info.OutputSignal0 + qIdx] & 1u;
					SimPin outPin = collapsedRoot.OutputPins[qIdx];
					for (int i = 0; i < collapsedRoot.SubChips.Length; i++)
					{
						SimChip s = collapsedRoot.SubChips[i];
						for (int o = 0; o < s.OutputPins.Length; o++)
						{
							SimPin[] tgs = s.OutputPins[o].ConnectedTargetPins;
							for (int t = 0; t < tgs.Length; t++)
							{
								if (tgs[t] == outPin) s.OutputPins[o].State = liveQ;
							}
						}
					}

					EvaluateCombinationalTree(collapsedRoot, info.TopoOrder);
					EvaluateCombinationalTree(collapsedRoot, info.TopoOrder);
					for (int o = 0; o < collapsedRoot.OutputPins.Length; o++)
					{
						collapsedRoot.OutputPins[o].State = sigs[info.OutputSignal0 + o];
					}
				}
				else
				{
					EvaluateCombinationalTree(collapsedRoot, info.TopoOrder);
				}
				return;
			}

			PinSyncBinding[] ins = sync.InputPins;
			for (int i = 0; i < ins.Length; i++)
			{
				ins[i].Pin.State = sigs[ins[i].Signal];
				// A -1 SignalHi means "this signal carries no high word" (16-bit or narrower).
				// That word must read as ALL DISCONNECTED (0xFFFF0000), not 0: 0 means "all 16 bits
				// driven LOW", so an unconnected / narrow pin drew its top row as OFF on wide pins.
				ins[i].Pin.StateHi = (signalsHi != null && ins[i].SignalHi >= 0) ? signalsHi[ins[i].SignalHi] : PinState.AllDisconnectedHi;
			}

			PinSyncBinding[] outs = sync.OutputAndSubchipPins;
			for (int i = 0; i < outs.Length; i++)
			{
				outs[i].Pin.State = sigs[outs[i].Signal];
				outs[i].Pin.StateHi = (signalsHi != null && outs[i].SignalHi >= 0) ? signalsHi[outs[i].SignalHi] : PinState.AllDisconnectedHi;
			}

			ColorSyncBinding[] cols = sync.ColorBindings;
			for (int i = 0; i < cols.Length; i++)
			{
				ref ColorSyncBinding cb = ref cols[i];
				if (cb.DirectDrivers == null)
				{
					cb.TargetPin.latestSourceID = cb.SingleSourceID;
					cb.TargetPin.latestSourceParentChipID = cb.SingleSourceParentID;
				}
			else
			{
				uint targetState = cb.TargetPin.State;
				uint targetStateHi = signalsHi != null ? cb.TargetPin.StateHi : 0u;
				SimPin chosen = cb.DirectDrivers[0];
				bool foundMatch = false;

				for (int d = 0; d < cb.DirectDrivers.Length; d++)
				{
					uint ds = sigs[cb.DriverSignals[d]];
					bool connected = (ds >> 16) != 0xFFFFu;
					bool valueMatches = ds == targetState;

					if (signalsHi != null && cb.DriverSignalsHi != null && cb.DriverSignalsHi[d] >= 0)
					{
						uint dsh = signalsHi[cb.DriverSignalsHi[d]];
						connected |= (dsh >> 16) != 0xFFFFu;
						valueMatches &= dsh == targetStateHi;
					}

					if (connected)
					{
						chosen = cb.DirectDrivers[d];
						if (valueMatches)
						{
							foundMatch = true;
							break;
						}
					}
				}

				if (!foundMatch && (targetState >> 16) == 0xFFFFu && (signalsHi == null || (targetStateHi >> 16) == 0xFFFFu))
				{
					chosen = cb.DirectDrivers[0];
				}

				cb.TargetPin.latestSourceID = chosen.ID;
				cb.TargetPin.latestSourceParentChipID = chosen.parentChip.ID;
			}
			}
		}

		// Flush all mapped signals back to SimPin.State before live structural editing so latches/registers keep state
		public void FlushAllSignalsToSimChips()
		{
			uint[] sigs = signals;
			if (signalsHi == null)
			{
				foreach (KeyValuePair<SimPin, int> kv in pinToSignal)
				{
					kv.Key.State = sigs[kv.Value];
					// No wide signals in this netlist: clear any stale hi word so it can't seed the next compile
					kv.Key.StateHi = PinState.AllDisconnectedHi;
				}
			}
			else
			{
				uint[] sigsHi = signalsHi;
				bool[] wide = sigIsWide;
				foreach (KeyValuePair<SimPin, int> kv in pinToSignal)
				{
					int s = kv.Value;
					kv.Key.State = sigs[s];
					kv.Key.StateHi = (sigsHi != null && wide[s]) ? sigsHi[s] : PinState.AllDisconnectedHi;
				}
			}
		}

		ObservedChipSync BuildObservedChipSync(SimChip viewedChip)
		{
			ObservedChipSync sync = new ObservedChipSync { Chip = viewedChip };

			if (viewedChip != RootChip && collapsedChips.Length > 0)
			{
				if (descendentToCollapsed == null)
				{
					descendentToCollapsed = new Dictionary<SimChip, int>();
					for (int i = 0; i < collapsedChips.Length; i++)
					{
						RegisterDescendants(collapsedChips[i].Chip, i, descendentToCollapsed);
					}
				}

				if (descendentToCollapsed.TryGetValue(viewedChip, out int cIdx))
				{
					sync.CollapsedIndex = cIdx;
					return sync;
				}
			}

			List<PinSyncBinding> inList = new List<PinSyncBinding>(viewedChip.InputPins.Length);
			for (int i = 0; i < viewedChip.InputPins.Length; i++)
			{
				SimPin p = viewedChip.InputPins[i];
				if (pinToSignal.TryGetValue(p, out int sig)) inList.Add(new PinSyncBinding { Pin = p, Signal = sig, SignalHi = SigIsWide(sig) ? sig : -1 });
			}

			// Build single-driver color lookup on demand ONLY for this viewed chip (avoids pinning millions of entries in RAM)
			Dictionary<SimPin, SimPin> localSingleDriver = new Dictionary<SimPin, SimPin>();
			for (int i = 0; i < viewedChip.InputPins.Length; i++)
			{
				SimPin src = viewedChip.InputPins[i];
				SimPin[] tgs = src.ConnectedTargetPins;
				for (int t = 0; t < tgs.Length; t++) localSingleDriver[tgs[t]] = src;
			}
			for (int i = 0; i < viewedChip.SubChips.Length; i++)
			{
				SimChip sub = viewedChip.SubChips[i];
				for (int o = 0; o < sub.OutputPins.Length; o++)
				{
					SimPin src = sub.OutputPins[o];
					SimPin[] tgs = src.ConnectedTargetPins;
					for (int t = 0; t < tgs.Length; t++) localSingleDriver[tgs[t]] = src;
				}
			}

			List<PinSyncBinding> outList = new List<PinSyncBinding>();
			List<ColorSyncBinding> colList = new List<ColorSyncBinding>();

			for (int i = 0; i < viewedChip.OutputPins.Length; i++)
			{
				SimPin p = viewedChip.OutputPins[i];
				if (pinToSignal.TryGetValue(p, out int sig)) outList.Add(new PinSyncBinding { Pin = p, Signal = sig, SignalHi = SigIsWide(sig) ? sig : -1 });
				TryAddColorBinding(p, colList, localSingleDriver);
			}

			for (int i = 0; i < viewedChip.SubChips.Length; i++)
			{
				SimChip sub = viewedChip.SubChips[i];
				for (int o = 0; o < sub.OutputPins.Length; o++)
				{
					SimPin p = sub.OutputPins[o];
					if (pinToSignal.TryGetValue(p, out int sig)) outList.Add(new PinSyncBinding { Pin = p, Signal = sig, SignalHi = SigIsWide(sig) ? sig : -1 });
				}

				if (ChipTypeHelper.IsBusOriginType(sub.ChipType) && sub.InputPins.Length > 0)
				{
					SimPin busIn = sub.InputPins[0];
					if (pinToSignal.TryGetValue(busIn, out int sig)) outList.Add(new PinSyncBinding { Pin = busIn, Signal = sig, SignalHi = SigIsWide(sig) ? sig : -1 });
					TryAddColorBinding(busIn, colList, localSingleDriver);
				}

				CollectDisplayPinBindings(sub, outList);
			}

			sync.InputPins = inList.ToArray();
			sync.OutputAndSubchipPins = outList.ToArray();
			sync.ColorBindings = colList.ToArray();
			return sync;
		}

		static void RegisterDescendants(SimChip chip, int collapsedIdx, Dictionary<SimChip, int> map)
		{
			map[chip] = collapsedIdx;
			for (int i = 0; i < chip.SubChips.Length; i++)
			{
				RegisterDescendants(chip.SubChips[i], collapsedIdx, map);
			}
		}

		void TryAddColorBinding(SimPin targetPin, List<ColorSyncBinding> colList, Dictionary<SimPin, SimPin> localSingleDriver)
		{
			if (multiDriverMap.TryGetValue(targetPin, out List<SimPin> drivers) && drivers.Count > 1)
			{
				SimPin[] arr = drivers.ToArray();
				int[] dSigs = new int[arr.Length];
				for (int i = 0; i < arr.Length; i++)
				{
					dSigs[i] = pinToSignal.TryGetValue(arr[i], out int s) ? s : SignalDisconnected;
				}
				int[] dSigsHi = null;
				if (signalsHi != null) // wide circuit: track per-driver hi words for exact color attribution
				{
					dSigsHi = new int[arr.Length];
					for (int i = 0; i < arr.Length; i++)
					{
						dSigsHi[i] = dSigs[i] != SignalDisconnected && sigIsWide[dSigs[i]] ? dSigs[i] : -1;
					}
				}
				colList.Add(new ColorSyncBinding
				{
					TargetPin = targetPin,
					DirectDrivers = arr,
					DriverSignals = dSigs,
					DriverSignalsHi = dSigsHi
				});
			}
			else if (localSingleDriver.TryGetValue(targetPin, out SimPin single))
			{
				colList.Add(new ColorSyncBinding
				{
					TargetPin = targetPin,
					SingleSourceID = single.ID,
					SingleSourceParentID = single.parentChip.ID
				});
			}
			else
			{
				targetPin.latestSourceID = -1;
				targetPin.latestSourceParentChipID = -1;
			}
		}

		void CollectDisplayPinBindings(SimChip chip, List<PinSyncBinding> outList)
		{
			if (chip.ChipType is ChipType.SevenSegmentDisplay or ChipType.DisplayLED)
			{
				for (int i = 0; i < chip.InputPins.Length; i++)
				{
					SimPin p = chip.InputPins[i];
					if (pinToSignal.TryGetValue(p, out int sig)) outList.Add(new PinSyncBinding { Pin = p, Signal = sig, SignalHi = SigIsWide(sig) ? sig : -1 });
				}
				return;
			}

			if (chip.ChipType == ChipType.Custom && chipsContainingDisplays.Contains(chip))
			{
				for (int i = 0; i < chip.SubChips.Length; i++)
				{
					CollectDisplayPinBindings(chip.SubChips[i], outList);
				}
			}
		}

		static SimChip[] BuildCombinationalEvalOrder(SimChip chip)
		{
			int n = chip.SubChips.Length;
			if (n == 0) return Array.Empty<SimChip>();

			Dictionary<SimChip, int> idxMap = new Dictionary<SimChip, int>(n);
			for (int i = 0; i < n; i++) idxMap[chip.SubChips[i]] = i;

			int[] inDeg = new int[n];
			List<int>[] adj = new List<int>[n];
			for (int i = 0; i < n; i++) adj[i] = new List<int>();

			for (int i = 0; i < n; i++)
			{
				SimChip sub = chip.SubChips[i];
				for (int o = 0; o < sub.OutputPins.Length; o++)
				{
					SimPin[] targets = sub.OutputPins[o].ConnectedTargetPins;
					for (int t = 0; t < targets.Length; t++)
					{
						SimChip tc = targets[t].parentChip;
						if (tc != chip && idxMap.TryGetValue(tc, out int ti))
						{
							adj[i].Add(ti);
							inDeg[ti]++;
						}
					}
				}
			}

			Queue<int> q = new Queue<int>();
			for (int i = 0; i < n; i++) if (inDeg[i] == 0) q.Enqueue(i);

			SimChip[] order = new SimChip[n];
			int w = 0;
			while (q.Count > 0)
			{
				int u = q.Dequeue();
				order[w++] = chip.SubChips[u];
				List<int> nexts = adj[u];
				for (int i = 0; i < nexts.Count; i++)
				{
					if (--inDeg[nexts[i]] == 0) q.Enqueue(nexts[i]);
				}
			}

			if (w < n)
			{
				for (int i = 0; i < n; i++) if (inDeg[i] > 0) order[w++] = chip.SubChips[i];
			}

			return order;
		}

		static void EvaluateCombinationalTree(SimChip chip, SimChip[] order)
		{
			for (int i = 0; i < chip.InputPins.Length; i++)
			{
				chip.InputPins[i].PropagateSingleDriverDeterministic();
			}

			for (int i = 0; i < order.Length; i++)
			{
				SimChip sub = order[i];
				if (sub.IsBuiltin)
				{
					Simulator.ProcessBuiltinChip(sub);
				}
				else
				{
					EvaluateCombinationalTree(sub, BuildCombinationalEvalOrder(sub));
				}

				for (int o = 0; o < sub.OutputPins.Length; o++)
				{
					sub.OutputPins[o].PropagateSingleDriverDeterministic();
				}
			}
		}

		// =========================================================================
		//  COMPILER: SimChip hierarchy -> SimCompiledNetlist
		// =========================================================================

		struct TempNode
		{
			public OpCode Op;
			public byte Flags;
			public int OutBase;
			public int OutCount;
			public int[] InputSignals;
			public int LutTemplateIndex;
			public int InlineTruthTable;
			public int StateIndex;
			public int Aux; // packed SplitVar/MergeVar dims (big << 8 | small); unused for other ops (Aux assigned at FlatNode emission)
			public SimChip OwnerChip;
		}

		public static SimCompiledNetlist Compile(SimChip rootChip, int prevNodeHint = 0, int prevSignalHint = 0)
		{
			CompilerState cs = new CompilerState(rootChip, prevNodeHint, prevSignalHint);
			return cs.Build();
		}

		// Used by Simulator.BuildSimChip to decide if subsequent instances of a custom chip can be created lazily.
		internal static bool IsCollapsibleTemplate(SimChip chip)
		{
			if (chip == null || chip.IsBuiltin) return false;
			if (chip.InputPins.Length > MaxLutPins || chip.OutputPins.Length == 0 || chip.OutputPins.Length > MaxLutPins)
				return false;
			return CompilerState.CompileTemplateForCheck(chip) != null;
		}

		sealed class CompilerState
		{
			readonly SimChip root;
			readonly Dictionary<string, LutTemplate> templateCacheByName = new Dictionary<string, LutTemplate>(ChipDescription.NameComparer);
			readonly Dictionary<LutTemplate, int> lutTemplateToIndex = new Dictionary<LutTemplate, int>();
			readonly List<LutTemplate> lutTemplates = new List<LutTemplate>();
			readonly HashSet<SimChip> chipsContainingDisplays = new HashSet<SimChip>();

			readonly Dictionary<SimPin, SimPin> singleDriver;
			readonly Dictionary<SimPin, List<SimPin>> multiDrivers = new Dictionary<SimPin, List<SimPin>>();
			readonly Dictionary<SimPin, int> pinSignal;
			readonly Dictionary<int, int> rootInputSignals = new Dictionary<int, int>();

			readonly List<uint> initialSignals;
			readonly List<TempNode> tempNodes;
			readonly List<uint[]> internalStates = new List<uint[]>();
			readonly List<SimChip> buzzerChips = new List<SimChip>();
			readonly List<(SimChip chip, LutTemplate tmpl, int nodeIdx, int outSig0)> collapsedEntries;
			readonly List<SimPin> multiDriverPins = new List<SimPin>();
			readonly Dictionary<SimPin, int> multiDriverNodeOfPin = new Dictionary<SimPin, int>();
			readonly List<(SimChip chip, int nodeIdx)> builtinEntries = new List<(SimChip, int)>();
			readonly HashSet<SimPin> resolvingStack = new HashSet<SimPin>();

			public CompilerState(SimChip root, int prevNodeHint, int prevSignalHint)
			{
				this.root = root;
				int nodeCap = prevNodeHint > 256 ? prevNodeHint + (prevNodeHint >> 3) : 256;
				int sigCap = prevSignalHint > 256 ? prevSignalHint + (prevSignalHint >> 3) : 256;
				int pinCap = sigCap > 256 ? sigCap * 2 : 256;
				singleDriver = new Dictionary<SimPin, SimPin>(pinCap);
				pinSignal = new Dictionary<SimPin, int>(pinCap);
				initialSignals = new List<uint>(sigCap);
				tempNodes = new List<TempNode>(nodeCap);
				collapsedEntries = new List<(SimChip, LutTemplate, int, int)>(nodeCap);
				initialSignals.Add(Disconnected);       // 0 = SignalDisconnected
				initialSignals.Add(PinState.LogicLow);  // 1 = SignalLow
				initialSignals.Add(PinState.LogicHigh); // 2 = SignalHigh
			}

			int AllocSignal(uint initialVal)
			{
				int id = initialSignals.Count;
				initialSignals.Add(initialVal);
				return id;
			}

			public SimCompiledNetlist Build()
			{
				for (int i = 0; i < root.InputPins.Length; i++)
				{
					SimPin p = root.InputPins[i];
					int sig = AllocSignal(p.State);
					pinSignal[p] = sig;
					rootInputSignals[p.ID] = sig;
				}

				// 1) Traverse hierarchy, collapse eligible combinational & DLatch subchips
				CollectHierarchy(root);

				// 2) Allocate MultiDriver nodes for every pin with > 1 incoming wire
				for (int i = 0; i < multiDriverPins.Count; i++)
				{
					SimPin mp = multiDriverPins[i];
					int sig = AllocSignal(mp.State);
					pinSignal[mp] = sig;
					bool isBus = ChipTypeHelper.IsBusOriginType(mp.parentChip.ChipType);
					int nIdx = tempNodes.Count;
					tempNodes.Add(new TempNode
					{
						Op = OpCode.MultiDriver,
						Flags = isBus ? FlagIsBusMultiDriver : (byte)0,
						OutBase = sig,
						OutCount = 1,
						StateIndex = -1,
						LutTemplateIndex = -1
					});
					multiDriverNodeOfPin[mp] = nIdx;
				}

				// 3) Resolve all pass-through wires to direct signal IDs
				for (int i = 0; i < builtinEntries.Count; i++)
				{
					(SimChip chip, int nIdx) = builtinEntries[i];
					TempNode tn = tempNodes[nIdx];
					int inLen = chip.InputPins.Length;
					if (inLen > 0)
					{
						int[] ins = new int[inLen];
						for (int k = 0; k < inLen; k++) ins[k] = ResolveSignal(chip.InputPins[k]);
						tn.InputSignals = ins;
					}
					else
					{
						tn.InputSignals = Array.Empty<int>();
					}

					if (tn.Op == OpCode.Nand && tn.InputSignals.Length == 2 && tn.InputSignals[0] == tn.InputSignals[1])
					{
						tn.Op = OpCode.Not;
						tn.InputSignals = new[] { tn.InputSignals[0] };
					}

					tempNodes[nIdx] = tn;
				}

				CollapsedChipInfo[] collapsedInfos = new CollapsedChipInfo[collapsedEntries.Count];
				for (int i = 0; i < collapsedEntries.Count; i++)
				{
					(SimChip chip, LutTemplate tmpl, int nIdx, int outSig0) = collapsedEntries[i];
					int inLen = chip.InputPins.Length;
					int[] ins = inLen == 0 ? Array.Empty<int>() : new int[inLen];
					for (int k = 0; k < inLen; k++) ins[k] = ResolveSignal(chip.InputPins[k]);

					collapsedInfos[i] = new CollapsedChipInfo
					{
						Chip = chip,
						InputSignals = ins,
						OutputSignal0 = outSig0,
						IsDLatch = tmpl.IsDLatch,
						DLatchQPinIdx = (byte)(tmpl.DLatchInvertOut0 ? 1 : 0)
					};

					if (nIdx >= 0)
					{
						TempNode tn = tempNodes[nIdx];
						if (tmpl.IsDLatch)
						{
							// Normalize to In0 = Data, In1 = Enable
							tn.InputSignals = new[] { ins[tmpl.DLatchDataPinIdx], ins[tmpl.DLatchEnablePinIdx] };
						}
						else
						{
							tn.InputSignals = ins;
						}
						tempNodes[nIdx] = tn;
					}
				}

				for (int i = 0; i < multiDriverPins.Count; i++)
				{
					SimPin mp = multiDriverPins[i];
					int nIdx = multiDriverNodeOfPin[mp];
					List<SimPin> drivers = multiDrivers[mp];
					int[] ins = new int[drivers.Count];
					for (int k = 0; k < drivers.Count; k++) ins[k] = ResolveSignal(drivers[k]);
					TempNode tn = tempNodes[nIdx];
					tn.InputSignals = ins;
					tempNodes[nIdx] = tn;
				}

				BuzzerBinding[] buzzerBindings = buzzerChips.Count == 0 ? Array.Empty<BuzzerBinding>() : new BuzzerBinding[buzzerChips.Count];
				for (int i = 0; i < buzzerChips.Count; i++)
				{
					SimChip b = buzzerChips[i];
					buzzerBindings[i] = new BuzzerBinding
					{
						FreqSignal = ResolveSignal(b.InputPins[0]),
						VolumeSignal = ResolveSignal(b.InputPins[1])
					};
				}

				List<SimPin> allPassPins = new List<SimPin>(singleDriver.Keys);
				for (int i = 0; i < allPassPins.Count; i++)
				{
					SimPin p = allPassPins[i];
					if (!pinSignal.ContainsKey(p)) ResolveSignal(p);
				}

				EnsureUnconnectedMapped(root);

				// 4) Iterative Tarjan's SCC condensation + Kahn's topological sort
				int sigCount = initialSignals.Count;
				int nodeCount = tempNodes.Count;
				int[] sigProducer = new int[sigCount];
				for (int i = 0; i < sigCount; i++) sigProducer[i] = -1;
				for (int n = 0; n < nodeCount; n++)
				{
					TempNode tn = tempNodes[n];
					for (int o = 0; o < tn.OutCount; o++) sigProducer[tn.OutBase + o] = n;
				}

				// 3b) Direct Split(Merge(b0..bN)) lane bypass before SCC decomposition.
				// Eliminates redundant bus pack/unpack steps and decouples vectorized 4-bit/8-bit
				// latch feedback loops into independent 1-bit latches so every bit initializes with
				// independent random power-on garbage instead of coupling bytes to 0x00 / 0xFF.
				int[] laneRemap = null;
				bool[] dropSplit = null;
				for (int n = 0; n < nodeCount; n++)
				{
					TempNode tn = tempNodes[n];
					OpCode wantMerge;
					int width;
					if (tn.Op == OpCode.Split_8To1) { wantMerge = OpCode.Merge_1To8; width = 8; }
					else if (tn.Op == OpCode.Split_4To1) { wantMerge = OpCode.Merge_1To4; width = 4; }
					else continue;

					int srcSig = tn.InputSignals[0];
					int prod = sigProducer[srcSig];
					int hops = 0;
					while (prod >= 0 && tempNodes[prod].Op == OpCode.Copy && hops++ < 16)
					{
						srcSig = tempNodes[prod].InputSignals[0];
						prod = sigProducer[srcSig];
					}
					if (prod < 0 || tempNodes[prod].Op != wantMerge) continue;

					int[] mergeIns = tempNodes[prod].InputSignals;
					int bypassed = 0;
					for (int k = 0; k < width; k++)
					{
						int dstSig = tn.OutBase + k;
						int laneSig = mergeIns[k];
						if (laneSig == dstSig) continue;
						if (!IsPureBinary1BitSignal(laneSig, sigProducer, tempNodes)) continue;

						if (laneRemap == null)
						{
							laneRemap = new int[sigCount];
							for (int s = 0; s < sigCount; s++) laneRemap[s] = s;
						}
						laneRemap[dstSig] = laneSig;
						bypassed++;
					}
					if (bypassed == width)
					{
						if (dropSplit == null) dropSplit = new bool[nodeCount];
						dropSplit[n] = true;
					}
				}

				if (laneRemap != null)
				{
					// Resolve transitive remap chains (e.g. Merge -> Split -> Merge -> Split) with cycle guard
					for (int s = 0; s < sigCount; s++)
					{
						int cur = laneRemap[s];
						if (cur == s) continue;
						int hops = 0;
						while (laneRemap[cur] != cur && laneRemap[cur] != s && hops++ < 32)
						{
							cur = laneRemap[cur];
						}
						laneRemap[s] = cur;
					}

					int keptPre = 0;
					for (int n = 0; n < nodeCount; n++)
					{
						if (dropSplit != null && dropSplit[n]) continue;
						TempNode tn = tempNodes[n];
						int[] ins = tn.InputSignals;
						for (int k = 0; k < ins.Length; k++) ins[k] = laneRemap[ins[k]];
						tempNodes[keptPre++] = tn;
					}
					if (keptPre < nodeCount)
					{
						tempNodes.RemoveRange(keptPre, nodeCount - keptPre);
						nodeCount = keptPre;
					}

					for (int i = 0; i < sigCount; i++) sigProducer[i] = -1;
					for (int n = 0; n < nodeCount; n++)
					{
						TempNode tn = tempNodes[n];
						for (int o = 0; o < tn.OutCount; o++) sigProducer[tn.OutBase + o] = n;
					}

					List<SimPin> mappedPre = new List<SimPin>(pinSignal.Keys);
					for (int i = 0; i < mappedPre.Count; i++)
					{
						SimPin p = mappedPre[i];
						pinSignal[p] = laneRemap[pinSignal[p]];
					}
					for (int i = 0; i < buzzerBindings.Length; i++)
					{
						buzzerBindings[i].FreqSignal = laneRemap[buzzerBindings[i].FreqSignal];
						buzzerBindings[i].VolumeSignal = laneRemap[buzzerBindings[i].VolumeSignal];
					}
					for (int i = 0; i < collapsedInfos.Length; i++)
					{
						int[] cins = collapsedInfos[i].InputSignals;
						for (int k = 0; k < cins.Length; k++) cins[k] = laneRemap[cins[k]];
						collapsedInfos[i].OutputSignal0 = laneRemap[collapsedInfos[i].OutputSignal0];
					}
				}

				int[] oldToNew = ComputeSccTopologicalOrder(nodeCount, sigProducer, out bool[] oldInCycle);

				TempNode[] orderedTemp = new TempNode[nodeCount];
				bool[] orderedInCycle = new bool[nodeCount];
				for (int oldIdx = 0; oldIdx < nodeCount; oldIdx++)
				{
					int newIdx = oldToNew[oldIdx];
					orderedTemp[newIdx] = tempNodes[oldIdx];
					orderedInCycle[newIdx] = oldInCycle[oldIdx];
				}

				// 4b) Single-pass topological Common Subexpression Elimination (CSE) on acyclic pure stateless nodes.
				// Deduplicates replicated address splitters, row/col decoders, and shared enable logic (e.g. 128x in RAM-256x8).
				int[] sigRemap = new int[sigCount];
				for (int s = 0; s < sigCount; s++) sigRemap[s] = s;

				Dictionary<CseKey, int> cseTable = new Dictionary<CseKey, int>(nodeCount);
				int keptCount = 0;
				for (int n = 0; n < nodeCount; n++)
				{
					TempNode tn = orderedTemp[n];
					int[] ins = tn.InputSignals;
					for (int k = 0; k < ins.Length; k++)
					{
						ins[k] = sigRemap[ins[k]];
					}

					if (!orderedInCycle[n] && IsPureCseOp(tn.Op))
					{
						if (tn.Op == OpCode.Copy)
						{
							// Pure acyclic Copy collapses directly to its source signal
							sigRemap[tn.OutBase] = ins[0];
							continue;
						}

						CseKey key = MakeCseKey(tn.Op, tn.LutTemplateIndex, tn.InlineTruthTable, ins);
						if (cseTable.TryGetValue(key, out int existingOutBase))
						{
							for (int o = 0; o < tn.OutCount; o++)
							{
								sigRemap[tn.OutBase + o] = existingOutBase + o;
							}
							continue;
						}

						cseTable[key] = tn.OutBase;
					}

					orderedTemp[keptCount++] = tn;
				}

				if (keptCount < nodeCount)
				{
					nodeCount = keptCount;
					// Remap UI pin map, buzzers, and collapsed chip sync bindings
					List<SimPin> mappedPins = new List<SimPin>(pinSignal.Keys);
					for (int i = 0; i < mappedPins.Count; i++)
					{
						SimPin p = mappedPins[i];
						pinSignal[p] = sigRemap[pinSignal[p]];
					}
					for (int i = 0; i < buzzerBindings.Length; i++)
					{
						buzzerBindings[i].FreqSignal = sigRemap[buzzerBindings[i].FreqSignal];
						buzzerBindings[i].VolumeSignal = sigRemap[buzzerBindings[i].VolumeSignal];
					}
					for (int i = 0; i < collapsedInfos.Length; i++)
					{
						int[] cins = collapsedInfos[i].InputSignals;
						for (int k = 0; k < cins.Length; k++) cins[k] = sigRemap[cins[k]];
						collapsedInfos[i].OutputSignal0 = sigRemap[collapsedInfos[i].OutputSignal0];
					}
				}

				int[] newSigProducer = new int[sigCount];
				for (int i = 0; i < sigCount; i++) newSigProducer[i] = -1;
				for (int n = 0; n < nodeCount; n++)
				{
					TempNode tn = orderedTemp[n];
					for (int o = 0; o < tn.OutCount; o++) newSigProducer[tn.OutBase + o] = n;
				}

				// 4c) Infer per-signal widths from pin descriptions and tag wide (17-32 bit) nodes.
				// Widths are uniform along a connected wire run, so only Copy / MultiDriver / TriState
				// need propagation (Split/MergeVar carry explicit dims; everything else is 1-8 bit).
				int[] sigWidth = new int[sigCount];
				foreach (KeyValuePair<SimPin, int> kv in pinSignal)
				{
					int w = kv.Key.BitCount;
					if (w > sigWidth[kv.Value]) sigWidth[kv.Value] = w;
				}

				bool widthChanged = true;
				for (int pass = 0; pass < 16 && widthChanged; pass++)
				{
					widthChanged = false;
					for (int n = 0; n < nodeCount; n++)
					{
						TempNode tn = orderedTemp[n];
						int[] ins = tn.InputSignals;
						switch (tn.Op)
						{
							case OpCode.Copy:
							{
								int inSig = ins[0];
								int w = sigWidth[inSig] > sigWidth[tn.OutBase] ? sigWidth[inSig] : sigWidth[tn.OutBase];
								if (w > sigWidth[inSig]) { sigWidth[inSig] = w; widthChanged = true; }
								if (w > sigWidth[tn.OutBase]) { sigWidth[tn.OutBase] = w; widthChanged = true; }
								break;
							}
							case OpCode.TriState:
							{
								int inSig = ins[0];
								int w = sigWidth[inSig] > sigWidth[tn.OutBase] ? sigWidth[inSig] : sigWidth[tn.OutBase];
								if (w > sigWidth[inSig]) { sigWidth[inSig] = w; widthChanged = true; }
								if (w > sigWidth[tn.OutBase]) { sigWidth[tn.OutBase] = w; widthChanged = true; }
								break;
							}
							case OpCode.MultiDriver:
							{
								int outW = sigWidth[tn.OutBase];
								for (int k = 0; k < ins.Length; k++)
								{
									int s = ins[k];
									if (s >= 3 && sigWidth[s] > outW) outW = sigWidth[s];
								}
								if (outW > sigWidth[tn.OutBase]) { sigWidth[tn.OutBase] = outW; widthChanged = true; }
								// All drivers sit on the same wire run: lift driver widths to match
								for (int k = 0; k < ins.Length; k++)
								{
									int s = ins[k];
									if (s >= 3 && outW > sigWidth[s]) { sigWidth[s] = outW; widthChanged = true; }
								}
								break;
							}
						}
					}
				}

				// Include the three sentinel signals (0 = disconnected, 1 = low, 2 = high) in this scan.
				// A wide dev output pin wired straight to a constant belongs to one of them, so starting
				// at s = 3 missed it and left signalsHi null for the whole netlist -- which silently
				// disabled every hi word: StateHi reads fell through to the "no high word" branch (so the
				// top row of the pin and its wires could never show the real value) and
				// SetRootInputSignalHi returned immediately, so bits 16-31 of a wide input could not be
				// driven at all. Their hi words are fixed constants below, never seeded from pin state.
				bool hasWideSignals = false;
				for (int s = 0; s < sigCount; s++)
				{
					if (sigWidth[s] > 16) { hasWideSignals = true; break; }
				}

				uint[] finalSignalsHi = null;
				bool[] finalSigIsWide = null;
				if (hasWideSignals)
				{
					finalSignalsHi = new uint[sigCount];
					finalSigIsWide = new bool[sigCount];
					for (int s = 0; s < sigCount; s++) finalSigIsWide[s] = sigWidth[s] > 16;

					// Seed hi words from the pins mapped to each wide signal.
					// The sentinels (0 = disconnected, 1 = low, 2 = high) are constants with no producer node,
					// so nothing would ever correct a seeded value. Seeding them from pins let a stale StateHi
					// (e.g. a pass-through pin left over after its driving wire was deleted) become the hi word
					// of SignalDisconnected; FlushAllSignalsToSimChips then wrote it back into every undriven pin,
					// so bits 16-31 of every disconnected wide wire/bus/output stuck at the old value (usually LOW)
					// while bits 0-15 (constant initialSignals[0] = Disconnected) correctly read disconnected.
					foreach (KeyValuePair<SimPin, int> kv in pinSignal)
					{
						int s = kv.Value;
						if (s > SignalHigh && finalSigIsWide[s]) finalSignalsHi[s] = kv.Key.StateHi;
					}
					finalSignalsHi[SignalDisconnected] = PinState.AllDisconnectedHi;
					finalSignalsHi[SignalLow] = 0u;  // driven LOW (matches PinState.LogicLow lo word)
					finalSignalsHi[SignalHigh] = 0u; // only bit 0 is high; bits 16-31 driven LOW

					// Tag surviving wide nodes
					for (int n = 0; n < nodeCount; n++)
					{
						TempNode tn = orderedTemp[n];
						if (tn.Op == OpCode.Copy && finalSigIsWide[tn.OutBase])
						{
							tn.Op = OpCode.CopyWide;
							orderedTemp[n] = tn;
						}
						else if (tn.Op == OpCode.MultiDriver && finalSigIsWide[tn.OutBase])
						{
							tn.Flags |= FlagWide;
							orderedTemp[n] = tn;
						}
					}
				}

				// 5) Detect high-fanout gated signals (DLatch.D, TriState.Data, And high-fanout input)
				int[] totalRawDeg = new int[sigCount];
				for (int n = 0; n < nodeCount; n++)
				{
					int[] ins = orderedTemp[n].InputSignals;
					for (int k = 0; k < ins.Length; k++)
					{
						int s = ins[k];
						if (s >= 3) totalRawDeg[s]++;
					}
				}

				// Pick at most one gated input per eligible node (stored as orderedTemp[n].InputSignals[0])
				int[] gatedInputSigOfNode = new int[nodeCount];
				int[] gatedCandCount = new int[sigCount];
				for (int n = 0; n < nodeCount; n++)
				{
					gatedInputSigOfNode[n] = -1;
					ref TempNode tn = ref orderedTemp[n];
					if (tn.Op is OpCode.DLatch or OpCode.TriState)
					{
						int dataSig = tn.InputSignals[0];
						int enSig = tn.InputSignals[1];
						if (dataSig >= 3 && dataSig != enSig)
						{
							gatedInputSigOfNode[n] = dataSig;
							gatedCandCount[dataSig]++;
						}
					}
					else if (tn.Op is OpCode.And or OpCode.Nand)
					{
						int a = tn.InputSignals[0];
						int b = tn.InputSignals[1];
						if (a != b)
						{
							int degA = a >= 3 ? totalRawDeg[a] : 0;
							int degB = b >= 3 ? totalRawDeg[b] : 0;
							// Gate the higher-fanout input by the lower-fanout enable input
							if (degA >= GatedFanoutThreshold && degA >= degB)
							{
								gatedInputSigOfNode[n] = a;
								gatedCandCount[a]++;
							}
							else if (degB >= GatedFanoutThreshold)
							{
								// Swap so In0 is gated (data) and In1 is ungated (enable)
								tn.InputSignals[0] = b;
								tn.InputSignals[1] = a;
								gatedInputSigOfNode[n] = b;
								gatedCandCount[b]++;
							}
						}
					}
				}

				int[] sigToGatedGroup = new int[sigCount];
				for (int s = 0; s < sigCount; s++) sigToGatedGroup[s] = -1;

				List<List<int>> groupTargetLists = new List<List<int>>();
				int[] nodeGatedGroup = new int[nodeCount];
				int[] nodeGatedSlot = new int[nodeCount];
				for (int n = 0; n < nodeCount; n++)
				{
					nodeGatedGroup[n] = -1;
					int gs = gatedInputSigOfNode[n];
					if (gs >= 3 && gatedCandCount[gs] >= GatedFanoutThreshold && gatedCandCount[gs] <= 16777216)
					{
						int gIdx = sigToGatedGroup[gs];
						if (gIdx < 0)
						{
							gIdx = groupTargetLists.Count;
							sigToGatedGroup[gs] = gIdx;
							groupTargetLists.Add(new List<int>(gatedCandCount[gs]));
						}
						nodeGatedGroup[n] = gIdx;
						nodeGatedSlot[n] = groupTargetLists[gIdx].Count;
						groupTargetLists[gIdx].Add(n); // ascending topo order!
					}
					else
					{
						gatedInputSigOfNode[n] = -1;
					}
				}

				GatedFanoutGroup[] gatedGroups = groupTargetLists.Count == 0
					? Array.Empty<GatedFanoutGroup>()
					: new GatedFanoutGroup[groupTargetLists.Count];
				for (int s = 0; s < sigCount; s++)
				{
					int gIdx = sigToGatedGroup[s];
					if (gIdx < 0) continue;
					int[] targets = groupTargetLists[gIdx].ToArray();
					int prod = newSigProducer[s];
					bool hasBack = prod >= 0 && targets.Length > 0 && targets[0] <= prod;
					gatedGroups[gIdx] = new GatedFanoutGroup(targets, hasBack);
				}

				// 6) Build unconditional CSR fanout (excluding gated edges, which live in GatedFanoutGroup)
				int[] sigDeg = new int[sigCount];
				int[] lastSeenNodeForSig = new int[sigCount];
				for (int i = 0; i < sigCount; i++) lastSeenNodeForSig[i] = -1;

				for (int n = 0; n < nodeCount; n++)
				{
					int[] ins = orderedTemp[n].InputSignals;
					int gatedSig = gatedInputSigOfNode[n];
					for (int k = 0; k < ins.Length; k++)
					{
						int s = ins[k];
						if (s >= 3 && s != gatedSig && lastSeenNodeForSig[s] != n)
						{
							lastSeenNodeForSig[s] = n;
							sigDeg[s]++;
						}
					}
				}

				int[] sigFanoutStart = new int[sigCount];
				int[] sigFanoutEnd = new int[sigCount];
				int totalFanout = 0;
				for (int s = 0; s < sigCount; s++)
				{
					sigFanoutStart[s] = totalFanout;
					totalFanout += sigDeg[s];
					sigFanoutEnd[s] = totalFanout;
					lastSeenNodeForSig[s] = -1;
				}

				int[] fanoutNodes = totalFanout == 0 ? Array.Empty<int>() : new int[totalFanout];
				int[] cursor = new int[sigCount];
				Array.Copy(sigFanoutStart, cursor, sigCount);

				for (int n = 0; n < nodeCount; n++)
				{
					int[] ins = orderedTemp[n].InputSignals;
					int gatedSig = gatedInputSigOfNode[n];
					for (int k = 0; k < ins.Length; k++)
					{
						int s = ins[k];
						if (s >= 3 && s != gatedSig && lastSeenNodeForSig[s] != n)
						{
							lastSeenNodeForSig[s] = n;
							fanoutNodes[cursor[s]++] = n;
						}
					}
				}

				// 7) Build O(1) incremental LargeBus tables for MultiDriver buses with >= LargeBusThreshold inputs
				List<LargeBus> largeBusList = null;
				int[] nodeLargeBusIdx = null;
				List<int> busRefSig = null;
				List<BusDriverRef> busRefVal = null;
				Dictionary<int, int> busSigWeights = null;
				for (int n = 0; n < nodeCount; n++)
				{
					TempNode tn = orderedTemp[n];
					if (tn.Op == OpCode.MultiDriver && (tn.Flags & FlagWide) == 0 && tn.InputSignals.Length >= LargeBusThreshold)
					{
						if (largeBusList == null)
						{
							largeBusList = new List<LargeBus>();
							nodeLargeBusIdx = new int[nodeCount];
							for (int k = 0; k < nodeCount; k++) nodeLargeBusIdx[k] = -1;
							busRefSig = new List<int>();
							busRefVal = new List<BusDriverRef>();
							busSigWeights = new Dictionary<int, int>();
						}
						int bIdx = largeBusList.Count;
						LargeBus bus = new LargeBus();
						busSigWeights.Clear();
						int[] ins = tn.InputSignals;
						for (int k = 0; k < ins.Length; k++)
						{
							int s = ins[k];
							busSigWeights.TryGetValue(s, out int w);
							busSigWeights[s] = w + 1;
						}
						foreach (KeyValuePair<int, int> kv in busSigWeights)
						{
							bus.AddInitial(initialSignals[kv.Key], kv.Value);
							// Skip constant signals 0, 1, 2 (never change after init)
							if (kv.Key >= 3)
							{
								busRefSig.Add(kv.Key);
								busRefVal.Add(new BusDriverRef { BusIndex = bIdx, Weight = kv.Value });
							}
						}
						largeBusList.Add(bus);
						nodeLargeBusIdx[n] = bIdx;
					}
				}

				LargeBus[] finalLargeBuses = largeBusList == null ? Array.Empty<LargeBus>() : largeBusList.ToArray();
				int[] sigBusStart = null;
				int[] sigBusEnd = null;
				BusDriverRef[] sigBusRefs = null;
				if (largeBusList != null && busRefSig.Count > 0)
				{
					sigBusStart = new int[sigCount];
					sigBusEnd = new int[sigCount];
					for (int i = 0; i < busRefSig.Count; i++) sigBusEnd[busRefSig[i]]++;
					int busCursor = 0;
					for (int s = 0; s < sigCount; s++)
					{
						sigBusStart[s] = busCursor;
						busCursor += sigBusEnd[s];
						sigBusEnd[s] = sigBusStart[s];
					}
					sigBusRefs = new BusDriverRef[busCursor];
					for (int i = 0; i < busRefSig.Count; i++)
					{
						int s = busRefSig[i];
						sigBusRefs[sigBusEnd[s]++] = busRefVal[i];
					}
				}

				// 8) Emit compact 32-byte FlatNodes
				FlatNode[] finalNodes = new FlatNode[nodeCount];
				List<int> auxList = new List<int>();
				List<int> clocks = new List<int>();
				List<int> keys = new List<int>();
				List<int> keyboards = new List<int>();
				List<int> freeRngs = new List<int>();
				List<int> polled = new List<int>();
				Dictionary<SimChip, int> chipToStateNode = new Dictionary<SimChip, int>();
				int[] cyclePartner = new int[nodeCount];
				for (int i = 0; i < nodeCount; i++) cyclePartner[i] = -1;

				for (int n = 0; n < nodeCount; n++)
				{
					TempNode tn = orderedTemp[n];
					FlatNode fn = new FlatNode
					{
						Op = tn.Op,
						Flags = tn.Flags,
						InCount = (byte)Math.Min(tn.InputSignals.Length, 255),
						OutCount = (byte)tn.OutCount,
						OutBase = tn.OutBase,
						FanoutStart = tn.OutCount == 1 ? sigFanoutStart[tn.OutBase] : 0,
						FanoutEnd = tn.OutCount == 1 ? sigFanoutEnd[tn.OutBase] : 0
					};

					if (tn.OutCount == 1)
					{
						if (sigToGatedGroup[tn.OutBase] >= 0) fn.Flags |= FlagHasGatedFanout;
						if (sigBusStart != null && sigBusStart[tn.OutBase] < sigBusEnd[tn.OutBase]) fn.Flags |= FlagFeedsLargeBus;
					}

					int[] ins = tn.InputSignals;
					switch (tn.Op)
					{
						case OpCode.Not:
						case OpCode.Buf1:
						case OpCode.Copy:
						case OpCode.CopyWide:
						case OpCode.Split_4To1:
						case OpCode.Split_8To4:
						case OpCode.Split_8To1:
							fn.In0 = ins[0];
							break;
						case OpCode.SplitVar:
							fn.In0 = ins[0];
							fn.Aux = tn.Aux;
							break;
						case OpCode.And:
						case OpCode.Nand:
						case OpCode.DLatch:
						case OpCode.TriState:
							fn.In0 = ins[0];
							fn.In1 = ins[1];
							if (nodeGatedGroup[n] >= 0)
							{
								fn.Flags |= FlagIsGatedConsumer;
								fn.In2 = nodeGatedGroup[n];
								fn.Aux = nodeGatedSlot[n];
							}
							break;
						case OpCode.Or:
						case OpCode.Nor:
						case OpCode.Xor:
						case OpCode.Xnor:
						case OpCode.Merge_4To8:
							fn.In0 = ins[0];
							fn.In1 = ins[1];
							break;
						case OpCode.Lut2_1:
							fn.In0 = ins[0];
							fn.In1 = ins[1];
							fn.Aux = tn.InlineTruthTable;
							break;
						case OpCode.Lut3_1:
							fn.In0 = ins[0];
							fn.In1 = ins[1];
							fn.In2 = ins[2];
							fn.Aux = tn.InlineTruthTable;
							break;
						case OpCode.Lut4_1:
							fn.In0 = auxList.Count;
							for (int k = 0; k < 4; k++) auxList.Add(ins[k]);
							fn.Aux = tn.InlineTruthTable;
							break;
						case OpCode.Lut1Out:
						case OpCode.LutMultiOut:
							fn.In0 = auxList.Count;
							for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
							fn.In1 = tn.LutTemplateIndex;
							break;
						case OpCode.MultiDriver:
							if (nodeLargeBusIdx != null && nodeLargeBusIdx[n] >= 0)
							{
								fn.Op = OpCode.MultiDriverLarge;
								fn.Aux = nodeLargeBusIdx[n];
							}
							else
							{
								fn.In0 = auxList.Count;
								for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
								fn.In1 = auxList.Count;
							}
							break;
						case OpCode.Clock:
							clocks.Add(n);
							break;
						case OpCode.Key:
							fn.Aux = tn.StateIndex;
							keys.Add(n);
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.Pulse:
						case OpCode.Rom256x16:
							fn.In0 = ins[0];
							fn.Aux = tn.StateIndex;
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
					case OpCode.Merge_1To4:
					case OpCode.Merge_1To8:
						fn.In0 = auxList.Count;
						for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
						break;
					case OpCode.MergeVar:
						fn.In0 = auxList.Count;
						for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
						fn.Aux = tn.Aux;
						break;
						case OpCode.DisplayRGB:
						case OpCode.DisplayRGB64:
						case OpCode.DisplayDot:
						case OpCode.DisplayDot128:
						case OpCode.Ram8Bit:
							fn.In0 = auxList.Count;
							for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
							fn.Aux = tn.StateIndex;
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.RamPacked:
							fn.In0 = auxList.Count;
							for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
							fn.In1 = tn.OwnerChip != null ? ChipTypeHelper.GetRamByteCount(tn.OwnerChip.ChipType) - 1 : 255;
							fn.Aux = tn.StateIndex;
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.RomPacked:
							fn.In0 = auxList.Count;
							for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
							fn.In1 = tn.OwnerChip != null ? ChipTypeHelper.GetByteRomSize(tn.OwnerChip.ChipType) - 1 : 4095;
							fn.Aux = tn.StateIndex;
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.Keyboard:
							fn.In0 = auxList.Count;
							for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
							fn.Aux = tn.StateIndex;
							keyboards.Add(n);
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.Rng8Bit:
							fn.In0 = ins[0];
							fn.In1 = (tn.OwnerChip != null && tn.OwnerChip.InputPins[0].numInputConnections == 0) ? 1 : 0;
							fn.Aux = tn.StateIndex;
							if (fn.In1 != 0) freeRngs.Add(n);
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.Halt:
							fn.In0 = ins[0];
							fn.Aux = tn.StateIndex;
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.StateOut: // Community-Edit port: BUTTON / TOGGLE / CONSTANT-8
							fn.Aux = tn.StateIndex;
							fn.In0 = (tn.Aux & 1) != 0 ? 0xFF : 1; // output mask
							fn.In1 = tn.Aux >> 1;                  // state word index
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.Detector: // Community-Edit port: 0/1/Z input classification
							fn.In0 = ins[0];
							break;
						case OpCode.Eeprom256x16: // Community-Edit port: persistent EEPROM
							fn.In0 = auxList.Count;
							for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
							fn.Aux = tn.StateIndex;
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.Rtc: // Community-Edit port: unix TIME[32]
							fn.Aux = tn.StateIndex;
							polled.Add(n);
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.Sps: // Community-Edit port: speed statistics
							fn.Aux = tn.StateIndex;
							polled.Add(n);
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
						case OpCode.RgbTouch: // Community-Edit port: RGB touchscreen
							fn.In0 = auxList.Count;
							for (int k = 0; k < ins.Length; k++) auxList.Add(ins[k]);
							fn.Aux = tn.StateIndex;
							if (tn.OwnerChip != null) chipToStateNode[tn.OwnerChip] = n;
							break;
					}

					if (tn.OutCount == 1)
					{
						for (int f = fn.FanoutStart; f < fn.FanoutEnd; f++)
						{
							if (fanoutNodes[f] <= n)
							{
								fn.Flags |= FlagHasBackEdgeOut;
								break;
							}
						}
					}

					// Only apply symmetric runtime cycle tie-breaking on mutual 2-node combinational pairs
					// (e.g. raw cross-coupled NAND/NOR SR latches). Multi-node cycles (e.g. OR+NOT latches,
					// 6-NAND loops) are already ordered in forward Kahn flow from a random seed node; swapping
					// non-mutual back-edges across long loops can inject period-3 standing-wave oscillations.
					// Never swap sequential state elements against Stage 2 combinational feedback.
					bool isStateNode = IsSequentialStateOp(tn.Op);
					if (!isStateNode)
					{
						for (int k = 0; k < ins.Length; k++)
						{
							int prod = newSigProducer[ins[k]];
							if (prod > n && (orderedTemp[prod].Flags & FlagIsBusMultiDriver) == 0)
							{
								if (IsSequentialStateOp(orderedTemp[prod].Op))
									continue;
								fn.Flags |= FlagHasBackEdgeIn;
								if (cyclePartner[n] < 0)
								{
									int[] pIns = orderedTemp[prod].InputSignals;
									for (int m = 0; m < pIns.Length; m++)
									{
										if (newSigProducer[pIns[m]] == n)
										{
											cyclePartner[n] = prod;
											break;
										}
									}
								}
							}
						}
					}

					finalNodes[n] = fn;
				}

				return new SimCompiledNetlist(
					root,
					finalNodes,
					initialSignals.ToArray(),
					finalSignalsHi,
					finalSigIsWide,
					auxList.Count == 0 ? Array.Empty<int>() : auxList.ToArray(),
					fanoutNodes,
					sigFanoutStart,
					sigFanoutEnd,
					sigToGatedGroup,
					gatedGroups,
					finalLargeBuses,
					sigBusStart,
					sigBusEnd,
					sigBusRefs,
					internalStates.Count == 0 ? Array.Empty<uint[]>() : internalStates.ToArray(),
					lutTemplates.Count == 0 ? Array.Empty<LutTemplate>() : lutTemplates.ToArray(),
					clocks.Count == 0 ? Array.Empty<int>() : clocks.ToArray(),
					keys.Count == 0 ? Array.Empty<int>() : keys.ToArray(),
					keyboards.Count == 0 ? Array.Empty<int>() : keyboards.ToArray(),
					freeRngs.Count == 0 ? Array.Empty<int>() : freeRngs.ToArray(),
					polled.Count == 0 ? Array.Empty<int>() : polled.ToArray(),
					buzzerBindings,
					cyclePartner,
					rootInputSignals,
					pinSignal,
					multiDrivers,
					chipToStateNode,
					chipsContainingDisplays,
					collapsedInfos);
			}

			readonly struct CseKey : IEquatable<CseKey>
			{
				readonly OpCode op;
				readonly int meta;
				readonly int a;
				readonly int b;
				readonly int c;
				readonly int[] extra;
				readonly int hash;

				public CseKey(OpCode op, int meta, int a, int b, int c, int[] extra)
				{
					this.op = op;
					this.meta = meta;
					this.a = a;
					this.b = b;
					this.c = c;
					this.extra = extra;
					unchecked
					{
						int h = ((int)op * 397) ^ meta;
						h = (h * 397) ^ a;
						h = (h * 397) ^ b;
						h = (h * 397) ^ c;
						if (extra != null)
						{
							for (int i = 0; i < extra.Length; i++) h = (h * 397) ^ extra[i];
						}
						hash = h;
					}
				}

				public bool Equals(CseKey other)
				{
					if (hash != other.hash || op != other.op || meta != other.meta || a != other.a || b != other.b || c != other.c)
						return false;
					if (ReferenceEquals(extra, other.extra)) return true;
					if (extra == null || other.extra == null || extra.Length != other.extra.Length) return false;
					for (int i = 0; i < extra.Length; i++)
					{
						if (extra[i] != other.extra[i]) return false;
					}
					return true;
				}

				public override bool Equals(object obj) => obj is CseKey k && Equals(k);
				public override int GetHashCode() => hash;
			}

			static bool IsSequentialStateOp(OpCode op) => op is OpCode.DLatch or OpCode.Ram8Bit or OpCode.RamPacked or OpCode.Eeprom256x16
				or OpCode.Pulse or OpCode.DisplayDot or OpCode.DisplayDot128
				or OpCode.DisplayRGB or OpCode.DisplayRGB64 or OpCode.RgbTouch
				or OpCode.Keyboard or OpCode.Rng8Bit or OpCode.Halt;

			static bool IsPureBinary1BitSignal(int sig, int[] sigProducer, List<TempNode> nodes)
			{
				if (sig == SignalLow || sig == SignalHigh) return true;
				int p = sigProducer[sig];
				if (p < 0) return false;
				return nodes[p].Op is OpCode.Nand or OpCode.Not or OpCode.And or OpCode.Or or OpCode.Nor
					or OpCode.Xor or OpCode.Xnor or OpCode.Buf1 or OpCode.Lut2_1 or OpCode.Lut3_1
					or OpCode.Lut4_1 or OpCode.DLatch or OpCode.Clock or OpCode.Key;
			}

			static bool IsPureCseOp(OpCode op)
			{
				return op switch
				{
					OpCode.Nand or OpCode.Not or OpCode.And or OpCode.Or or OpCode.Nor or OpCode.Xor or OpCode.Xnor
						or OpCode.Buf1 or OpCode.Copy
						or OpCode.Lut2_1 or OpCode.Lut3_1 or OpCode.Lut4_1 or OpCode.Lut1Out or OpCode.LutMultiOut
						or OpCode.Split_4To1 or OpCode.Split_8To4 or OpCode.Split_8To1
						or OpCode.Merge_1To4 or OpCode.Merge_4To8 or OpCode.Merge_1To8 => true,
					_ => false
				};
			}

			static CseKey MakeCseKey(OpCode op, int lutTemplateIdx, int inlineTT, int[] ins)
			{
				int meta = op is OpCode.Lut1Out or OpCode.LutMultiOut ? lutTemplateIdx : inlineTT;
				int len = ins.Length;
				if (len == 1) return new CseKey(op, meta, ins[0], -1, -1, null);
				if (len == 2)
				{
					int i0 = ins[0], i1 = ins[1];
					if (op is OpCode.Nand or OpCode.And or OpCode.Or or OpCode.Nor or OpCode.Xor or OpCode.Xnor && i0 > i1)
					{
						int tmp = i0; i0 = i1; i1 = tmp;
					}
					return new CseKey(op, meta, i0, i1, -1, null);
				}
				if (len == 3) return new CseKey(op, meta, ins[0], ins[1], ins[2], null);
				return new CseKey(op, meta, len, len > 0 ? ins[0] : -1, len > 1 ? ins[1] : -1, ins);
			}

			// Iterative Tarjan's Strongly Connected Components (O(V + E), zero stack overflow risk).
			// Tarjan outputs SCCs in REVERSE topological order — reversing yields an exact topological
			// ordering of the condensation DAG so upstream registers/latches ALWAYS execute before downstream logic.
			int[] ComputeSccTopologicalOrder(int nodeCount, int[] sigProducer, out bool[] oldInCycle)
			{
				oldInCycle = nodeCount == 0 ? Array.Empty<bool>() : new bool[nodeCount];
				if (nodeCount == 0) return Array.Empty<int>();

				int[] lastSrc = new int[nodeCount];
				for (int i = 0; i < nodeCount; i++) lastSrc[i] = -1;

				int[] outDeg = new int[nodeCount];
				for (int dst = 0; dst < nodeCount; dst++)
				{
					int[] ins = tempNodes[dst].InputSignals;
					for (int k = 0; k < ins.Length; k++)
					{
						int src = sigProducer[ins[k]];
						if (src >= 0 && src != dst && lastSrc[src] != dst)
						{
							lastSrc[src] = dst;
							outDeg[src]++;
						}
					}
				}

				int[] adjStart = new int[nodeCount];
				int totalEdges = 0;
				for (int i = 0; i < nodeCount; i++)
				{
					adjStart[i] = totalEdges;
					totalEdges += outDeg[i];
					lastSrc[i] = -1;
				}

				int[] adj = totalEdges == 0 ? Array.Empty<int>() : new int[totalEdges];
				int[] cursor = new int[nodeCount];
				Array.Copy(adjStart, cursor, nodeCount);

				for (int dst = 0; dst < nodeCount; dst++)
				{
					int[] ins = tempNodes[dst].InputSignals;
					for (int k = 0; k < ins.Length; k++)
					{
						int src = sigProducer[ins[k]];
						if (src >= 0 && src != dst && lastSrc[src] != dst)
						{
							lastSrc[src] = dst;
							adj[cursor[src]++] = dst;
						}
					}
				}

				int[] disc = new int[nodeCount];
				int[] low = new int[nodeCount];
				bool[] onStack = new bool[nodeCount];
				int[] tarjanStack = new int[nodeCount];
				int tTop = 0;
				int timer = 1; // 0 = unvisited

				// Iterative DFS call stack: node + edge cursor
				int[] dfsNode = new int[nodeCount];
				int[] dfsEdge = new int[nodeCount];
				int dTop = 0;

				// Store SCC members flat in reverse topological order
				int[] sccNodes = new int[nodeCount];
				int sccNodesLen = 0;
				List<(int start, int count)> sccs = new List<(int, int)>(nodeCount);

				for (int rootNode = 0; rootNode < nodeCount; rootNode++)
				{
					if (disc[rootNode] != 0) continue;

					disc[rootNode] = low[rootNode] = timer++;
					tarjanStack[tTop++] = rootNode;
					onStack[rootNode] = true;
					dfsNode[dTop] = rootNode;
					dfsEdge[dTop] = adjStart[rootNode];
					dTop++;

					while (dTop > 0)
					{
						int u = dfsNode[dTop - 1];
						int e = dfsEdge[dTop - 1];
						int eEnd = adjStart[u] + outDeg[u];

						if (e < eEnd)
						{
							dfsEdge[dTop - 1] = e + 1;
							int v = adj[e];
							if (disc[v] == 0)
							{
								disc[v] = low[v] = timer++;
								tarjanStack[tTop++] = v;
								onStack[v] = true;
								dfsNode[dTop] = v;
								dfsEdge[dTop] = adjStart[v];
								dTop++;
							}
							else if (onStack[v] && disc[v] < low[u])
							{
								low[u] = disc[v];
							}
						}
						else
						{
							dTop--;
							if (dTop > 0)
							{
								int parent = dfsNode[dTop - 1];
								if (low[u] < low[parent]) low[parent] = low[u];
							}

							if (low[u] == disc[u])
							{
								int start = sccNodesLen;
								while (true)
								{
									int w = tarjanStack[--tTop];
									onStack[w] = false;
									sccNodes[sccNodesLen++] = w;
									if (w == u) break;
								}
								sccs.Add((start, sccNodesLen - start));
							}
						}
					}
				}

				// Emit SCCs in forward topological order (reverse of Tarjan pop order)
				int[] oldToNew = new int[nodeCount];
				int assigned = 0;
				List<int> busBuf = new List<int>();
				List<int> nonBusBuf = new List<int>();

				for (int s = sccs.Count - 1; s >= 0; s--)
				{
					(int start, int count) = sccs[s];
					if (count == 1)
					{
						int u = sccNodes[start];
						oldToNew[u] = assigned++;
						// Check self-loop
						int[] uIns = tempNodes[u].InputSignals;
						for (int k = 0; k < uIns.Length; k++)
						{
							if (sigProducer[uIns[k]] == u) { oldInCycle[u] = true; break; }
						}
					}
					else
					{
						// Mark all nodes in multi-node SCC as cyclic
						bool hasStateNodes = false;
						for (int k = 0; k < count; k++)
						{
							int u = sccNodes[start + k];
							oldInCycle[u] = true;
							if (IsSequentialStateOp(tempNodes[u].Op))
							{
								hasStateNodes = true;
							}
						}

						if (!hasStateNodes)
						{
							// Pure combinational cycle (e.g. raw NAND/NOR/OR+NOT SR/D latch, 6-NAND DFF, or ring oscillator):
							// Tarjan pops cycles in REVERSE edge order, which creates (k - 1) back-edges and causes multi-node
							// even-inversion latches (like OR+NOT or raw NAND NOR latches) to trap standing-wave oscillations
							// for hundreds of ticks at power-on. Use forward Kahn flow starting from a random non-bus node
							// (matching original DLS ChooseNextSubChip) so latches settle in 1 tick with 50/50 random state
							// while odd-inversion ring oscillators continue to oscillate cleanly.
							if (count == 2)
							{
								int u0 = sccNodes[start];
								int u1 = sccNodes[start + 1];
								bool b0 = (tempNodes[u0].Flags & FlagIsBusMultiDriver) != 0;
								bool b1 = (tempNodes[u1].Flags & FlagIsBusMultiDriver) != 0;
								if (b0 && !b1) { oldToNew[u1] = assigned++; oldToNew[u0] = assigned++; }
								else if (b1 && !b0) { oldToNew[u0] = assigned++; oldToNew[u1] = assigned++; }
								else if ((Simulator.NextRandomUInt() & 1u) != 0) { oldToNew[u1] = assigned++; oldToNew[u0] = assigned++; }
								else { oldToNew[u0] = assigned++; oldToNew[u1] = assigned++; }
							}
							else
							{
								OrderCombinationalScc(sccNodes, start, count, sigProducer, oldToNew, ref assigned);
							}
						}
						else
						{
							// Sequential feedback SCC (e.g. CPU register -> ALU -> bus -> register):
							// Cut feedback edges at sequential state outputs (Logisim/Verilator scheduling).
							// Stage 1: State elements (ordered by state->state edges so master precedes slave).
							//          All bits of registers & RAM capture settled pre-edge values atomically,
							//          eliminating multi-tick bit tearing and master-slave shoot-through.
							// Stage 2: Combinational logic in true Kahn topological order (single-tick propagation!),
							//          with bus multi-drivers scheduled after their drivers.
							OrderSequentialScc(sccNodes, start, count, sigProducer, oldToNew, ref assigned, nonBusBuf, busBuf);
						}
					}
				}

				return oldToNew;
			}

			void OrderCombinationalScc(int[] sccNodes, int start, int count, int[] sigProducer, int[] oldToNew, ref int assigned)
			{
				// Map node index -> local index [0..count-1] (linear scan for tiny latch SCCs avoids Dictionary allocs)
				Dictionary<int, int> localIdx = count > 16 ? new Dictionary<int, int>(count) : null;
				if (localIdx != null)
				{
					for (int k = 0; k < count; k++) localIdx[sccNodes[start + k]] = k;
				}

				int[] inDeg = new int[count];
				int[] origInDeg = new int[count];
				bool[] emitted = new bool[count];
				List<int>[] outAdj = new List<int>[count];

				for (int dstLocal = 0; dstLocal < count; dstLocal++)
				{
					int dstNode = sccNodes[start + dstLocal];
					int[] ins = tempNodes[dstNode].InputSignals;
					for (int e = 0; e < ins.Length; e++)
					{
						int prod = sigProducer[ins[e]];
						if (prod < 0 || prod == dstNode) continue;

						int srcLocal = -1;
						if (localIdx != null)
						{
							if (!localIdx.TryGetValue(prod, out srcLocal)) continue;
						}
						else
						{
							for (int k = 0; k < count; k++)
							{
								if (sccNodes[start + k] == prod) { srcLocal = k; break; }
							}
							if (srcLocal < 0) continue;
						}

						List<int> list = outAdj[srcLocal];
						if (list == null)
						{
							list = new List<int>(4);
							outAdj[srcLocal] = list;
						}
						list.Add(dstLocal);
						inDeg[dstLocal]++;
						origInDeg[dstLocal]++;
					}
				}

				int[] ready = new int[count];
				int rHead = 0, rTail = 0;
				int[] readyBus = new int[count];
				int bHead = 0, bTail = 0;

				for (int lk = 0; lk < count; lk++)
				{
					if (inDeg[lk] == 0)
					{
						if ((tempNodes[sccNodes[start + lk]].Flags & FlagIsBusMultiDriver) != 0) readyBus[bTail++] = lk;
						else ready[rTail++] = lk;
					}
				}

				int done = 0;
				while (done < count)
				{
					int cur;
					if (rHead < rTail) cur = ready[rHead++];
					else if (bHead < bTail) cur = readyBus[bHead++];
					else
					{
						// Break cycle at a random symmetric best non-bus node:
						//   1. Non-bus before bus multi-driver
						//   2. Lowest remaining in-degree
						//   3. Prefer nodes feeding an already partially-satisfied fan-in (e.g. Merge node)
						//   4. Highest remaining out-degree (e.g. Split node, so all parallel lanes advance in lockstep)
						//   5. Random starting offset breaks all symmetric latch ties 50/50
						int startOff = (int)(Simulator.NextRandomUInt() % (uint)count);
						int best = -1;
						int bestBus = 2;
						int bestDeg = int.MaxValue;
						int bestPartial = 2;
						int bestOut = -1;

						for (int i = 0; i < count; i++)
						{
							int lk = (startOff + i) % count;
							if (emitted[lk]) continue;

							int bus = (tempNodes[sccNodes[start + lk]].Flags & FlagIsBusMultiDriver) != 0 ? 1 : 0;
							if (bus > bestBus) continue;

							int d = inDeg[lk];
							if (bus == bestBus && d > bestDeg) continue;

							// Only apply out-degree lockstep preference to bus Split nodes (keeps vectorized
							// bus latches synchronized without biasing asymmetric feedback on regular gates).
							OpCode lkOp = tempNodes[sccNodes[start + lk]].Op;
							bool isSplit = lkOp is OpCode.Split_4To1 or OpCode.Split_8To4 or OpCode.Split_8To1;
							int partial = 1;
							int od = 0;
							List<int> lkOuts = outAdj[lk];
							if (lkOuts != null)
							{
								for (int j = 0; j < lkOuts.Count; j++)
								{
									int nx = lkOuts[j];
									if (!emitted[nx])
									{
										if (isSplit) od++;
										if (inDeg[nx] < origInDeg[nx]) partial = 0;
									}
								}
							}
							if (bus == bestBus && d == bestDeg && partial > bestPartial) continue;
							if (bus == bestBus && d == bestDeg && partial == bestPartial && od <= bestOut) continue;

							best = lk;
							bestBus = bus;
							bestDeg = d;
							bestPartial = partial;
							bestOut = od;
						}
						cur = best;
					}

					if (emitted[cur]) continue;
					emitted[cur] = true;
					done++;
					oldToNew[sccNodes[start + cur]] = assigned++;

					List<int> outs = outAdj[cur];
					if (outs != null)
					{
						for (int j = 0; j < outs.Count; j++)
						{
							int nxt = outs[j];
							if (emitted[nxt]) continue;
							if (--inDeg[nxt] == 0)
							{
								if ((tempNodes[sccNodes[start + nxt]].Flags & FlagIsBusMultiDriver) != 0) readyBus[bTail++] = nxt;
								else ready[rTail++] = nxt;
							}
						}
					}
				}
			}

			void OrderSequentialScc(int[] sccNodes, int start, int count, int[] sigProducer, int[] oldToNew, ref int assigned, List<int> stateBuf, List<int> combBuf)
			{
				stateBuf.Clear();
				combBuf.Clear();

				Dictionary<int, int> localIdx = new Dictionary<int, int>(count);
				bool[] isState = new bool[count];
				for (int k = 0; k < count; k++)
				{
					int u = sccNodes[start + k];
					localIdx[u] = k;
					if (IsSequentialStateOp(tempNodes[u].Op))
					{
						isState[k] = true;
						stateBuf.Add(k);
					}
					else
					{
						combBuf.Add(k);
					}
				}

				int nextAssigned = assigned;

				// Helper: Kahn topological sort on a subset of local indices
				void EmitKahnSubset(List<int> subset, bool pushBusLast)
				{
					int m = subset.Count;
					if (m == 0) return;

					int[] inDeg = new int[count];
					int[] origInDeg = new int[count];
					bool[] inSub = new bool[count];
					bool[] emitted = new bool[count];
					List<int>[] outAdj = new List<int>[count];

					for (int i = 0; i < m; i++) inSub[subset[i]] = true;

					for (int i = 0; i < m; i++)
					{
						int dstLocal = subset[i];
						int dstNode = sccNodes[start + dstLocal];
						int[] ins = tempNodes[dstNode].InputSignals;
						for (int e = 0; e < ins.Length; e++)
						{
							int prod = sigProducer[ins[e]];
							if (prod < 0 || prod == dstNode) continue;
							if (localIdx.TryGetValue(prod, out int srcLocal) && inSub[srcLocal])
							{
								List<int> list = outAdj[srcLocal];
								if (list == null)
								{
									list = new List<int>(4);
									outAdj[srcLocal] = list;
								}
								list.Add(dstLocal);
								inDeg[dstLocal]++;
								origInDeg[dstLocal]++;
							}
						}
					}

					Queue<int> ready = new Queue<int>(m);
					Queue<int> readyBus = pushBusLast ? new Queue<int>() : null;
					for (int i = 0; i < m; i++)
					{
						int lk = subset[i];
						if (inDeg[lk] == 0)
						{
							if (pushBusLast && (tempNodes[sccNodes[start + lk]].Flags & FlagIsBusMultiDriver) != 0)
								readyBus.Enqueue(lk);
							else
								ready.Enqueue(lk);
						}
					}

					int done = 0;
					int scanPos = 0;
					while (done < m)
					{
						int cur;
						if (ready.Count > 0) cur = ready.Dequeue();
						else if (readyBus != null && readyBus.Count > 0) cur = readyBus.Dequeue();
						else
						{
							// Break any remaining sub-cycle (e.g. raw NAND/NOR/vectorized latch inside a CPU/RAM)
							// using the same lockstep forward-Kahn tie-breaker (bus last, min inDeg, partial fan-in, max outDeg)
							int randOff = pushBusLast ? (int)(Simulator.NextRandomUInt() % (uint)m) : scanPos;
							int best = -1;
							int bestBus = 2;
							int bestDeg = int.MaxValue;
							int bestPartial = 2;
							int bestOut = -1;
							for (int i = 0; i < m; i++)
							{
								int lk = subset[(randOff + i) % m];
								if (emitted[lk]) continue;
								int bus = (pushBusLast && (tempNodes[sccNodes[start + lk]].Flags & FlagIsBusMultiDriver) != 0) ? 1 : 0;
								if (bus > bestBus) continue;
								int d = inDeg[lk];
								if (bus == bestBus && d > bestDeg) continue;
								OpCode lkOp = tempNodes[sccNodes[start + lk]].Op;
								bool isSplit = lkOp is OpCode.Split_4To1 or OpCode.Split_8To4 or OpCode.Split_8To1;
								int partial = 1;
								int od = 0;
								List<int> lkOuts = outAdj[lk];
								if (lkOuts != null)
								{
									for (int j = 0; j < lkOuts.Count; j++)
									{
										int nx = lkOuts[j];
										if (!emitted[nx])
										{
											if (isSplit) od++;
											if (inDeg[nx] < origInDeg[nx]) partial = 0;
										}
									}
								}
								if (bus == bestBus && d == bestDeg && partial > bestPartial) continue;
								if (bus == bestBus && d == bestDeg && partial == bestPartial && od <= bestOut) continue;
								best = lk;
								bestBus = bus;
								bestDeg = d;
								bestPartial = partial;
								bestOut = od;
							}
							scanPos = (scanPos + 1) % m;
							cur = best;
						}

						if (emitted[cur]) continue;
						emitted[cur] = true;
						done++;
						oldToNew[sccNodes[start + cur]] = nextAssigned++;

						List<int> outs = outAdj[cur];
						if (outs != null)
						{
							for (int j = 0; j < outs.Count; j++)
							{
								int nxt = outs[j];
								if (emitted[nxt]) continue;
								if (--inDeg[nxt] == 0)
								{
									if (pushBusLast && (tempNodes[sccNodes[start + nxt]].Flags & FlagIsBusMultiDriver) != 0)
										readyBus.Enqueue(nxt);
									else
										ready.Enqueue(nxt);
								}
							}
						}
					}
				}

				// Stage 1: sequential state elements (master latches precede slave latches)
				EmitKahnSubset(stateBuf, false);
				// Stage 2: combinational nodes in forward topological order (bus multi-drivers last)
				EmitKahnSubset(combBuf, true);
				assigned = nextAssigned;
			}

			void RecordEdge(SimPin src, SimPin dst)
			{
				if (multiDrivers.TryGetValue(dst, out List<SimPin> list))
				{
					list.Add(src);
				}
				else if (singleDriver.TryGetValue(dst, out SimPin first))
				{
					singleDriver.Remove(dst);
					multiDrivers[dst] = new List<SimPin>(4) { first, src };
					multiDriverPins.Add(dst);
				}
				else
				{
					singleDriver[dst] = src;
				}
			}

			void CollectHierarchy(SimChip chip)
			{
				for (int i = 0; i < chip.InputPins.Length; i++)
				{
					SimPin src = chip.InputPins[i];
					SimPin[] targets = src.ConnectedTargetPins;
					for (int t = 0; t < targets.Length; t++) RecordEdge(src, targets[t]);
				}

				bool hasDisplayChild = false;
				SimChip[] subs = chip.SubChips;

				for (int i = 0; i < subs.Length; i++)
				{
					SimChip sub = subs[i];

					for (int o = 0; o < sub.OutputPins.Length; o++)
					{
						SimPin src = sub.OutputPins[o];
						SimPin[] targets = src.ConnectedTargetPins;
						for (int t = 0; t < targets.Length; t++) RecordEdge(src, targets[t]);
					}

					if (!sub.IsBuiltin)
					{
						LutTemplate tmpl = TryGetOrCompileTemplate(sub);
						if (tmpl != null)
						{
							EmitCollapsedInstance(sub, tmpl);
							continue;
						}

						if (sub.IsLazy) sub.EnsureMaterialized();
						CollectHierarchy(sub);
						if (chipsContainingDisplays.Contains(sub)) hasDisplayChild = true;
					}
					else
					{
						ChipType ct = sub.ChipType;
						if (ct is ChipType.SevenSegmentDisplay or ChipType.DisplayLED)
						{
							hasDisplayChild = true;
							continue;
						}

						if (ChipTypeHelper.IsBusTerminusType(ct) || ChipTypeHelper.IsBusOriginType(ct))
						{
							continue;
						}

						if (ct == ChipType.Buzzer)
						{
							buzzerChips.Add(sub);
							continue;
						}

						if (ct == ChipType.Const_Low)
						{
							pinSignal[sub.OutputPins[0]] = SignalLow;
							continue;
						}

						if (ct == ChipType.Const_High)
						{
							pinSignal[sub.OutputPins[0]] = SignalHigh;
							continue;
						}

						EmitBuiltinNode(sub);
					}
				}

				if (hasDisplayChild) chipsContainingDisplays.Add(chip);
			}

			void EmitCollapsedInstance(SimChip sub, LutTemplate tmpl)
			{
				if (tmpl.IsDLatch)
				{
					int sig0 = AllocSignal(sub.OutputPins[0].State);
					pinSignal[sub.OutputPins[0]] = sig0;
					int outCount = 1;
					byte flags = 0;
					if (tmpl.DLatchHasQBar)
					{
						int sig1 = AllocSignal(sub.OutputPins[1].State);
						pinSignal[sub.OutputPins[1]] = sig1;
						outCount = 2;
						if (tmpl.DLatchInvertOut0) flags = FlagDLatchInvertOut0;
					}
					int latchNodeIdx = tempNodes.Count;
					tempNodes.Add(new TempNode
					{
						Op = OpCode.DLatch,
						Flags = flags,
						OutBase = sig0,
						OutCount = outCount,
						LutTemplateIndex = -1,
						StateIndex = -1
					});
					collapsedEntries.Add((sub, tmpl, latchNodeIdx, sig0));
					return;
				}

				if (tmpl.ConstSignal >= 0)
				{
					pinSignal[sub.OutputPins[0]] = tmpl.ConstSignal;
					collapsedEntries.Add((sub, tmpl, -1, tmpl.ConstSignal));
					return;
				}

				int outBase = initialSignals.Count;
				int binAssigned = 0;
				for (int o = 0; o < sub.OutputPins.Length; o++)
				{
					if (tmpl.OutPinIsDisconnected[o])
					{
						pinSignal[sub.OutputPins[o]] = SignalDisconnected;
					}
					else
					{
						int sig = AllocSignal(sub.OutputPins[o].State);
						pinSignal[sub.OutputPins[o]] = sig;
						binAssigned++;
					}
				}

				if (binAssigned == 0)
				{
					collapsedEntries.Add((sub, tmpl, -1, SignalDisconnected));
					return;
				}

				int tmplIdx = -1;
				if (tmpl.SpecializedOp is OpCode.Lut1Out or OpCode.LutMultiOut)
				{
					if (!lutTemplateToIndex.TryGetValue(tmpl, out tmplIdx))
					{
						tmplIdx = lutTemplates.Count;
						lutTemplates.Add(tmpl);
						lutTemplateToIndex[tmpl] = tmplIdx;
					}
				}

				int nIdx = tempNodes.Count;
				tempNodes.Add(new TempNode
				{
					Op = tmpl.SpecializedOp,
					OutBase = outBase,
					OutCount = binAssigned,
					LutTemplateIndex = tmplIdx,
					InlineTruthTable = tmpl.InlineTruthTable,
					StateIndex = -1
				});
				collapsedEntries.Add((sub, tmpl, nIdx, outBase));
			}

		void EmitBuiltinNode(SimChip sub)
		{
			OpCode op;
			int stateIdx = -1;
			SimChip stateOwner = null;
			int varDims = 0; // SplitVar/MergeVar packed dims (big << 8 | small)
			int stateOpFlags = 0; // StateOut mask flag (0 = 1-bit, 1 = 8-bit)

			switch (sub.ChipType)
			{
				case ChipType.Nand: op = OpCode.Nand; break;
				case ChipType.TriStateBuffer: op = OpCode.TriState; break;
				case ChipType.Clock: op = OpCode.Clock; break;
				case ChipType.Pulse:
						op = OpCode.Pulse;
						stateIdx = AddBuiltinState(sub, PulseStateWords);
						stateOwner = sub;
						break;
					case ChipType.Key:
						op = OpCode.Key;
						stateIdx = AddBuiltinState(sub, 1);
						stateOwner = sub;
						break;
				case ChipType.Split_4To1Bit: op = OpCode.Split_4To1; break;
				case ChipType.Split_8To4Bit: op = OpCode.Split_8To4; break;
				case ChipType.Split_8To1Bit: op = OpCode.Split_8To1; break;
				case ChipType.Merge_1To4Bit: op = OpCode.Merge_1To4; break;
				case ChipType.Merge_4To8Bit: op = OpCode.Merge_4To8; break;
				case ChipType.Merge_1To8Bit: op = OpCode.Merge_1To8; break;
				case ChipType.Split_Var:
					op = OpCode.SplitVar;
					varDims = (sub.InputPins[0].BitCount << 8) | sub.OutputPins[0].BitCount;
					break;
				case ChipType.Merge_Var:
					op = OpCode.MergeVar;
					varDims = (sub.OutputPins[0].BitCount << 8) | sub.InputPins[0].BitCount;
					break;
					case ChipType.DisplayRGB:
						op = OpCode.DisplayRGB;
						stateIdx = AddBuiltinState(sub, 256 * 2 + 1);
						stateOwner = sub;
						break;
					case ChipType.DisplayRGB_64x64:
						op = OpCode.DisplayRGB64;
						stateIdx = AddBuiltinState(sub, 4096 * 2 + 1);
						stateOwner = sub;
						break;
					case ChipType.DisplayDot:
						op = OpCode.DisplayDot;
						stateIdx = AddBuiltinState(sub, 256 * 2 + 1);
						stateOwner = sub;
						break;
					case ChipType.DisplayDot_128x64:
						op = OpCode.DisplayDot128;
						stateIdx = AddBuiltinState(sub, 256 * 2 + 1);
						stateOwner = sub;
						break;
					case ChipType.dev_Ram_8Bit:
						op = OpCode.Ram8Bit;
						stateIdx = AddBuiltinState(sub, 257);
						stateOwner = sub;
						break;
					case ChipType.Ram_256x8:
					case ChipType.Ram_4Kx8:
					case ChipType.Ram_128Kx8:
					case ChipType.Ram_1Mx8:
						op = OpCode.RamPacked;
						stateIdx = AddBuiltinState(sub, (ChipTypeHelper.GetRamByteCount(sub.ChipType) >> 2) + 1);
						stateOwner = sub;
						break;
					case ChipType.Rom_256x16:
						op = OpCode.Rom256x16;
						stateIdx = AddBuiltinState(sub, 256);
						stateOwner = sub;
						break;
					case ChipType.Rom_4Kx8:
					case ChipType.Rom_64Kx8:
						op = OpCode.RomPacked;
						stateIdx = AddBuiltinState(sub, ChipTypeHelper.GetByteRomSize(sub.ChipType) >> 2);
						stateOwner = sub;
						break;
					case ChipType.Keyboard:
						op = OpCode.Keyboard;
						stateIdx = AddBuiltinState(sub, Math.Max(20, sub.InternalState?.Length ?? 0));
						stateOwner = sub;
						break;
					case ChipType.Rng_8Bit:
						op = OpCode.Rng8Bit;
						stateIdx = AddBuiltinState(sub, 4);
						stateOwner = sub;
						break;
					case ChipType.Halt:
						op = OpCode.Halt;
						stateIdx = AddBuiltinState(sub, 1);
						stateOwner = sub;
						break;
					// StateOut config is packed into TempNode.Aux as (wordIndex << 1) | is8Bit (NOT into Flags: Flags bits 0/1
				// are FlagHasBackEdgeIn/Out and get OR-ed in by the emitter).
				case ChipType.Button:
						op = OpCode.StateOut; // 1-bit pressed state (word 1; word 0 = colour) -> OUT
						stateIdx = AddBuiltinState(sub, 2);
						stateOwner = sub;
						varDims = 1 << 1;
						break;
					case ChipType.Toggle:
						op = OpCode.StateOut; // 1-bit state -> OUT
						stateIdx = AddBuiltinState(sub, 1);
						stateOwner = sub;
						break;
					case ChipType.Const_8Bit:
						op = OpCode.StateOut; // 8-bit state -> VALUE OUT
						stateIdx = AddBuiltinState(sub, 1);
						stateOwner = sub;
						varDims = 1;
						break;
					case ChipType.Detector:
						op = OpCode.Detector;
						break;
					case ChipType.EEPROM_256x16:
						op = OpCode.Eeprom256x16;
						stateIdx = AddBuiltinState(sub, 257);
						stateOwner = sub;
						break;
					case ChipType.RTC:
						op = OpCode.Rtc;
						stateIdx = AddBuiltinState(sub, 1);
						stateOwner = sub;
						break;
					case ChipType.SPS:
						op = OpCode.Sps;
						stateIdx = AddBuiltinState(sub, 2);
						stateOwner = sub;
						break;
					case ChipType.DisplayRGBTouch:
						op = OpCode.RgbTouch;
						stateIdx = AddBuiltinState(sub, 256 * 2 + 3);
						stateOwner = sub;
						break;
					default:
						return;
				}

				int outBase = initialSignals.Count;
				int outCount = sub.OutputPins.Length;
				for (int o = 0; o < outCount; o++)
				{
					int sig = AllocSignal(sub.OutputPins[o].State);
					pinSignal[sub.OutputPins[o]] = sig;
				}

				int nIdx = tempNodes.Count;
				tempNodes.Add(new TempNode
				{
					Op = op,
					OutBase = outBase,
					OutCount = outCount,
					LutTemplateIndex = -1,
					StateIndex = stateIdx,
					OwnerChip = stateOwner,
					Aux = varDims,
					Flags = (byte)stateOpFlags
				});
				builtinEntries.Add((sub, nIdx));
			}

			int AddState(uint[] state)
			{
				int idx = internalStates.Count;
				internalStates.Add(state);
				return idx;
			}

			// PULSE state layout: [0] = pulse width in ticks, [1] = ticks remaining, [2] = prev input level.
			const int PulseStateWords = 3;

			// State regions for these builtins are sized by SimChip's constructor. Chips created by older
			// saves or by hand-built descriptions can arrive with a missing or truncated InternalData,
			// which would make the per-op state accesses below throw (IndexOutOfRange / NRE) on the
			// first simulated tick. Substituting a correctly sized zeroed array keeps those chips inert
			// (default values) instead of crashing the whole simulation.
			uint[] SafeState(SimChip chip, int wordCount)
			{
				uint[] st = chip.InternalState;
				if (st != null && st.Length >= wordCount) return st;
				uint[] padded = new uint[wordCount];
				if (st != null && st.Length > 0) Array.Copy(st, padded, st.Length);
				return padded;
			}

			int AddBuiltinState(SimChip chip, int wordCount)
			{
				return AddState(SafeState(chip, wordCount));
			}

			int ResolveSignal(SimPin pin)
			{
				if (pinSignal.TryGetValue(pin, out int existing)) return existing;

				if (!resolvingStack.Add(pin))
				{
					int cycleSig = AllocSignal(pin.State);
					pinSignal[pin] = cycleSig;
					tempNodes.Add(new TempNode
					{
						Op = OpCode.Copy,
						OutBase = cycleSig,
						OutCount = 1,
						InputSignals = new[] { cycleSig },
						LutTemplateIndex = -1,
						StateIndex = -1
					});
					return cycleSig;
				}

				int resolved;
				if (!pin.isInput && ChipTypeHelper.IsBusOriginType(pin.parentChip.ChipType) && pin.parentChip.InputPins.Length > 0)
				{
					resolved = ResolveSignal(pin.parentChip.InputPins[0]);
				}
				else if (singleDriver.TryGetValue(pin, out SimPin driver))
				{
					resolved = ResolveSignal(driver);
				}
				else
				{
					resolved = SignalDisconnected;
				}

				resolvingStack.Remove(pin);

				if (pinSignal.TryGetValue(pin, out int brokenSig))
				{
					for (int i = tempNodes.Count - 1; i >= 0; i--)
					{
						if (tempNodes[i].OutBase == brokenSig && tempNodes[i].Op == OpCode.Copy)
						{
							TempNode tn = tempNodes[i];
							tn.InputSignals = new[] { resolved };
							tempNodes[i] = tn;
							break;
						}
					}
					return brokenSig;
				}

				pinSignal[pin] = resolved;
				return resolved;
			}

			void EnsureUnconnectedMapped(SimChip chip)
			{
				for (int i = 0; i < chip.OutputPins.Length; i++)
				{
					if (!pinSignal.ContainsKey(chip.OutputPins[i])) pinSignal[chip.OutputPins[i]] = SignalDisconnected;
				}
				for (int i = 0; i < chip.SubChips.Length; i++)
				{
					SimChip sub = chip.SubChips[i];
					if (sub.ChipType is ChipType.SevenSegmentDisplay or ChipType.DisplayLED)
					{
						for (int k = 0; k < sub.InputPins.Length; k++)
						{
							if (!pinSignal.ContainsKey(sub.InputPins[k])) pinSignal[sub.InputPins[k]] = SignalDisconnected;
						}
					}
					else if (!sub.IsBuiltin && chipsContainingDisplays.Contains(sub))
					{
						EnsureUnconnectedMapped(sub);
					}
				}
			}

			// =========================================================================
			//  64-BIT BIT-SLICED COMBINATIONAL LUT + TRANSPARENT D-LATCH COMPILER
			// =========================================================================

			LutTemplate TryGetOrCompileTemplate(SimChip chip)
			{
				if (chip.InputPins.Length > MaxLutPins || chip.OutputPins.Length == 0 || chip.OutputPins.Length > MaxLutPins)
					return null;

				string name = chip.ChipName;
				bool useCache = !string.IsNullOrEmpty(name);
				if (useCache && templateCacheByName.TryGetValue(name, out LutTemplate cached))
				{
					if (cached == null) return null;
					if (cached.InPinShifts.Length == chip.InputPins.Length && cached.OutPinIsDisconnected.Length == chip.OutputPins.Length)
						return cached;
				}

				LutTemplate compiled = CompileTemplateInternal(chip);
				if (useCache) templateCacheByName[name] = compiled;
				return compiled;
			}

			internal static LutTemplate CompileTemplateForCheck(SimChip chip) => CompileTemplateInternal(chip);

			static LutTemplate CompileTemplateInternal(SimChip chip)
			{
				// Truth tables pack one row per input combination into a single uint word:
				// pins wider than 8 bits would explode the table and overflow packed outputs.
				for (int i = 0; i < chip.InputPins.Length; i++)
				{
					if (chip.InputPins[i].BitCount > 8) return null;
				}
				for (int i = 0; i < chip.OutputPins.Length; i++)
				{
					if (chip.OutputPins[i].BitCount > 8) return null;
				}

				int totalInBits = 0;
				byte[] inShifts = new byte[chip.InputPins.Length];
				uint[] inMasks = new uint[chip.InputPins.Length];
				bool allInSingle = true;

				for (int i = 0; i < chip.InputPins.Length; i++)
				{
					int w = chip.InputPins[i].BitCount;
					if (w != 1) allInSingle = false;
					inShifts[i] = (byte)totalInBits;
					inMasks[i] = (1u << w) - 1u;
					totalInBits += w;
					if (totalInBits > MaxLutInputBitsLargeChip) return null;
				}

				List<SimChip> nands = new List<SimChip>();
				Dictionary<SimPin, SimPin> localDriver = new Dictionary<SimPin, SimPin>();
				Dictionary<SimChip, int> nandIndexMap = new Dictionary<SimChip, int>();

				if (!CollectPureNandNetwork(chip, nands, nandIndexMap, localDriver))
					return null;

				if (nands.Count == 0) return null;
				if (totalInBits > MaxLutInputBitsAlways && nands.Count < LargeChipMinNands) return null;

				Dictionary<SimPin, int> rootInBitBase = new Dictionary<SimPin, int>(chip.InputPins.Length);
				for (int i = 0; i < chip.InputPins.Length; i++) rootInBitBase[chip.InputPins[i]] = inShifts[i];

				Dictionary<(SimPin, int), int> bitCache = new Dictionary<(SimPin, int), int>();
				HashSet<(SimPin, int)> bitVisiting = new HashSet<(SimPin, int)>();
				bool wireCycle = false;

				int ResolveBit(SimPin pin, int bit)
				{
					(SimPin, int) key = (pin, bit);
					if (bitCache.TryGetValue(key, out int res)) return res;
					if (!bitVisiting.Add(key)) { wireCycle = true; return -1; }

					int val = -1;
					if (rootInBitBase.TryGetValue(pin, out int inBase))
					{
						val = bit < pin.BitCount ? inBase + bit : -1;
					}
					else if (!pin.isInput && pin.parentChip.IsBuiltin)
					{
						SimChip p = pin.parentChip;
						switch (p.ChipType)
						{
							case ChipType.Nand:
								val = bit == 0 ? totalInBits + nandIndexMap[p] : -1;
								break;
							case ChipType.Split_4To1Bit:
							{
								int outIdx = IndexOfPin(p.OutputPins, pin);
								val = bit == 0 && outIdx >= 0 ? ResolveBit(p.InputPins[0], 3 - outIdx) : -1;
								break;
							}
							case ChipType.Split_8To1Bit:
							{
								int outIdx = IndexOfPin(p.OutputPins, pin);
								val = bit == 0 && outIdx >= 0 ? ResolveBit(p.InputPins[0], 7 - outIdx) : -1;
								break;
							}
							case ChipType.Split_8To4Bit:
							{
								int outIdx = IndexOfPin(p.OutputPins, pin);
								if (bit < 4 && outIdx == 0) val = ResolveBit(p.InputPins[0], bit + 4);
								else if (bit < 4 && outIdx == 1) val = ResolveBit(p.InputPins[0], bit);
								break;
							}
							case ChipType.Merge_1To4Bit:
								val = bit < 4 ? ResolveBit(p.InputPins[3 - bit], 0) : -1;
								break;
							case ChipType.Merge_1To8Bit:
								val = bit < 8 ? ResolveBit(p.InputPins[7 - bit], 0) : -1;
								break;
							case ChipType.Merge_4To8Bit:
								val = bit < 4 ? ResolveBit(p.InputPins[1], bit) : (bit < 8 ? ResolveBit(p.InputPins[0], bit - 4) : -1);
								break;
							// Variable-width split/merge (same MSB-first group layout as OpCode.SplitVar / MergeVar).
							// These are accepted by CollectPureNandNetwork, so they MUST be resolved here: falling
							// through to default resolved every bit to -1, which the truth-table pass treats as a
							// constant 0 and silently baked a wrong LUT for e.g. "8-bit in -> Split_Var -> NOTs".
							case ChipType.Split_Var:
							{
								int outIdx = IndexOfPin(p.OutputPins, pin);
								int small = pin.BitCount;
								int big = p.InputPins.Length > 0 ? p.InputPins[0].BitCount : 0;
								int loBit = big - (outIdx + 1) * small;
								if (outIdx >= 0 && bit < small && loBit >= 0) val = ResolveBit(p.InputPins[0], loBit + bit);
								break;
							}
							case ChipType.Merge_Var:
							{
								int big = pin.BitCount;
								int small = p.InputPins.Length > 0 ? p.InputPins[0].BitCount : 0;
								if (small > 0 && bit < big)
								{
									int grp = (big - 1 - bit) / small;
									int inBit = bit - (big - (grp + 1) * small);
									if (grp < p.InputPins.Length && inBit >= 0) val = ResolveBit(p.InputPins[grp], inBit);
								}
								break;
							}
							default:
								if (ChipTypeHelper.IsBusOriginType(p.ChipType)) val = ResolveBit(p.InputPins[0], bit);
								break;
						}
					}
					else if (localDriver.TryGetValue(pin, out SimPin drv))
					{
						val = ResolveBit(drv, bit);
					}

					bitVisiting.Remove(key);
					bitCache[key] = val;
					return val;
				}

				int nCount = nands.Count;
				int[] nandInA = new int[nCount];
				int[] nandInB = new int[nCount];
				for (int g = 0; g < nCount; g++)
				{
					SimChip nd = nands[g];
					nandInA[g] = ResolveBit(nd.InputPins[0], 0);
					nandInB[g] = ResolveBit(nd.InputPins[1], 0);
					if (wireCycle) return null;
				}

				int outPinCount = chip.OutputPins.Length;
				bool[] outIsDisc = new bool[outPinCount];
				int[] outBitNodes = new int[MaxLutOutputBits];
				List<byte> binOutShifts = new List<byte>(outPinCount);
				List<uint> binOutMasks = new List<uint>(outPinCount);
				int totalOutBits = 0;

				for (int o = 0; o < outPinCount; o++)
				{
					SimPin op = chip.OutputPins[o];
					int w = op.BitCount;
					bool anyDisc = false;
					bool anyNand = false;

					for (int b = 0; b < w; b++)
					{
						int bn = ResolveBit(op, b);
						if (wireCycle) return null;
						if (bn == -1) anyDisc = true;
						else if (bn >= totalInBits) anyNand = true;
						else return null; // direct pass-through (could be tristated)
					}

					if (anyDisc && anyNand) return null; // partial tristate output

					if (anyDisc)
					{
						outIsDisc[o] = true;
					}
					else
					{
						if (totalOutBits + w > MaxLutOutputBits) return null;
						binOutShifts.Add((byte)totalOutBits);
						binOutMasks.Add((1u << w) - 1u);
						for (int b = 0; b < w; b++) outBitNodes[totalOutBits++] = ResolveBit(op, b);
					}
				}

				if (totalOutBits == 0) return null;

				// Topological sort internal NANDs
				int[] inDeg = new int[nCount];
				List<int>[] adj = new List<int>[nCount];
				for (int g = 0; g < nCount; g++) adj[g] = new List<int>(2);

				for (int g = 0; g < nCount; g++)
				{
					int a = nandInA[g] - totalInBits;
					int b = nandInB[g] - totalInBits;
					if (a >= 0) { adj[a].Add(g); inDeg[g]++; }
					if (b >= 0 && b != a) { adj[b].Add(g); inDeg[g]++; }
				}

				int[] topo = new int[nCount];
				int qh = 0, qt = 0;
				for (int g = 0; g < nCount; g++) if (inDeg[g] == 0) topo[qt++] = g;
				while (qh < qt)
				{
					int u = topo[qh++];
					List<int> nx = adj[u];
					for (int i = 0; i < nx.Count; i++)
					{
						int v = nx[i];
						if (--inDeg[v] == 0) topo[qt++] = v;
					}
				}

				// If cyclic, check if it is a mathematically verified active-high transparent 1-bit D-Latch
				// (either 1-output Q or 2-output complementary Q & Q_bar in either pin order).
				if (qt != nCount)
				{
					if (allInSingle && totalInBits == 2 && nCount <= MaxDLatchNands)
					{
						if (outPinCount == 1 && totalOutBits == 1 && outBitNodes[0] >= 2)
						{
							return TryVerifyTransparentDLatch(nCount, nandInA, nandInB, outBitNodes[0] - 2, -1, inShifts, inMasks, outIsDisc);
						}
						if (outPinCount == 2 && totalOutBits == 2 && !outIsDisc[0] && !outIsDisc[1] && outBitNodes[0] >= 2 && outBitNodes[1] >= 2)
						{
							return TryVerifyTransparentDLatch(nCount, nandInA, nandInB, outBitNodes[0] - 2, outBitNodes[1] - 2, inShifts, inMasks, outIsDisc);
						}
					}
					return null;
				}

				// 64-bit bit-sliced truth-table evaluation (64 rows per pass)
				int numRows = 1 << totalInBits;
				uint[] table = new uint[numRows];
				ulong[] vals = new ulong[totalInBits + nCount];

				for (int baseRow = 0; baseRow < numRows; baseRow += 64)
				{
					int batchCount = Math.Min(64, numRows - baseRow);

					for (int ib = 0; ib < totalInBits; ib++)
					{
						ulong pattern = 0;
						for (int lane = 0; lane < batchCount; lane++)
						{
							if ((((baseRow + lane) >> ib) & 1) != 0) pattern |= 1UL << lane;
						}
						vals[ib] = pattern;
					}

					for (int ti = 0; ti < nCount; ti++)
					{
						int g = topo[ti];
						int ia = nandInA[g];
						int ib = nandInB[g];
						ulong va = ia >= 0 ? vals[ia] : 0UL;
						ulong vb = ib >= 0 ? vals[ib] : 0UL;
						vals[totalInBits + g] = ~(va & vb);
					}

					for (int ob = 0; ob < totalOutBits; ob++)
					{
						ulong ov = vals[outBitNodes[ob]];
						uint bitMask = 1u << ob;
						for (int lane = 0; lane < batchCount; lane++)
						{
							if (((ov >> lane) & 1UL) != 0) table[baseRow + lane] |= bitMask;
						}
					}
				}

				LutTemplate tmpl = new LutTemplate
				{
					InPinShifts = inShifts,
					InPinMasks = inMasks,
					OutPinShifts = binOutShifts.ToArray(),
					OutPinMasks = binOutMasks.ToArray(),
					OutPinIsDisconnected = outIsDisc,
					BinaryOutCount = binOutShifts.Count,
					TotalInBits = totalInBits,
					AllInputsSingleBit = allInSingle,
					NandCount = nCount
				};

				if (outPinCount == 1 && !outIsDisc[0] && totalOutBits == 1)
				{
					bool allZero = true, allOne = true;
					for (int r = 0; r < numRows; r++)
					{
						if (table[r] != 0) allZero = false;
						else allOne = false;
					}

					if (allZero) { tmpl.ConstSignal = SignalLow; return tmpl; }
					if (allOne) { tmpl.ConstSignal = SignalHigh; return tmpl; }

					if (allInSingle && totalInBits == 1)
					{
						tmpl.SpecializedOp = (table[0] == 1 && table[1] == 0) ? OpCode.Not : OpCode.Buf1;
						return tmpl;
					}

					if (allInSingle && totalInBits == 2)
					{
						int tt = (int)(table[0] | (table[1] << 1) | (table[2] << 2) | (table[3] << 3));
						switch (tt)
						{
							case 0b1000: tmpl.SpecializedOp = OpCode.And; return tmpl;
							case 0b0111: tmpl.SpecializedOp = OpCode.Nand; return tmpl;
							case 0b1110: tmpl.SpecializedOp = OpCode.Or; return tmpl;
							case 0b0001: tmpl.SpecializedOp = OpCode.Nor; return tmpl;
							case 0b0110: tmpl.SpecializedOp = OpCode.Xor; return tmpl;
							case 0b1001: tmpl.SpecializedOp = OpCode.Xnor; return tmpl;
							default:
								tmpl.SpecializedOp = OpCode.Lut2_1;
								tmpl.InlineTruthTable = tt;
								return tmpl;
						}
					}

					if (allInSingle && totalInBits == 3)
					{
						int tt = 0;
						for (int r = 0; r < 8; r++) tt |= (int)(table[r] << r);
						tmpl.SpecializedOp = OpCode.Lut3_1;
						tmpl.InlineTruthTable = tt;
						return tmpl;
					}

					if (allInSingle && totalInBits == 4)
					{
						int tt = 0;
						for (int r = 0; r < 16; r++) tt |= (int)(table[r] << r);
						tmpl.SpecializedOp = OpCode.Lut4_1;
						tmpl.InlineTruthTable = tt;
						return tmpl;
					}
				}

				tmpl.Table = table;
				tmpl.SpecializedOp = tmpl.BinaryOutCount == 1 ? OpCode.Lut1Out : OpCode.LutMultiOut;
				return tmpl;
			}

			// Exhaustively verify whether a tiny 2-in, 1-out (Q) or 2-out (Q, Q_bar) cyclic NAND network
			// is a pure active-high transparent D-Latch (not an edge-triggered flip-flop, SR latch, or oscillator).
			static LutTemplate TryVerifyTransparentDLatch(int nCount, int[] nandInA, int[] nandInB, int out0NandIdx, int out1NandIdx, byte[] inShifts, uint[] inMasks, bool[] outIsDisc)
			{
				bool hasTwo = out1NandIdx >= 0;
				int outOrders = hasTwo ? 2 : 1;

				for (int inv = 0; inv < outOrders; inv++)
				{
					int qIdx = inv == 0 ? out0NandIdx : out1NandIdx;
					int qBarIdx = hasTwo ? (inv == 0 ? out1NandIdx : out0NandIdx) : -1;

					// Check both pin assignments: (data=0, en=1) and (data=1, en=0)
					for (int dataPin = 0; dataPin < 2; dataPin++)
					{
						int enPin = 1 - dataPin;
						if (MatchesTransparentDLatch(nCount, nandInA, nandInB, qIdx, qBarIdx, dataPin, enPin))
						{
							return new LutTemplate
							{
								SpecializedOp = OpCode.DLatch,
								IsDLatch = true,
								DLatchDataPinIdx = (byte)dataPin,
								DLatchEnablePinIdx = (byte)enPin,
								DLatchHasQBar = hasTwo,
								DLatchInvertOut0 = inv == 1,
								InPinShifts = inShifts,
								InPinMasks = inMasks,
								OutPinIsDisconnected = outIsDisc,
								BinaryOutCount = hasTwo ? 2 : 1,
								TotalInBits = 2,
								AllInputsSingleBit = true,
								NandCount = nCount
							};
						}
					}
				}
				return null;
			}

			static bool MatchesTransparentDLatch(int nCount, int[] nandInA, int[] nandInB, int outNandIdx, int qBarNandIdx, int dataPin, int enPin)
			{
				// Must have a single unique stable state for (D=0,E=1)->Q=0, single unique stable state for (D=1,E=1)->Q=1,
				// and from BOTH of those states, verify ALL single-step & double-step input transitions:
				//   - (E=1, D=d) ALWAYS settles uniquely to state(d) with output d (proves transparent, NOT edge-triggered!)
				//   - (E=0, D=0) and (E=0, D=1) ALWAYS preserve output Q with zero oscillation (proves pure hold!)
				// When qBarNandIdx >= 0, also proves Q_bar == !Q across every reachable state.
				int totalStates = 1 << nCount;
				int stable0 = -1, stable1 = -1;

				for (int init = 0; init < totalStates; init++)
				{
					if (!SettleNands(nCount, nandInA, nandInB, dataPin, enPin, 0, 1, init, out int s0)) return false;
					if (((s0 >> outNandIdx) & 1) != 0) return false;
					if (qBarNandIdx >= 0 && ((s0 >> qBarNandIdx) & 1) != 1) return false;
					if (stable0 < 0) stable0 = s0;
					else if (stable0 != s0) return false;

					if (!SettleNands(nCount, nandInA, nandInB, dataPin, enPin, 1, 1, init, out int s1)) return false;
					if (((s1 >> outNandIdx) & 1) != 1) return false;
					if (qBarNandIdx >= 0 && ((s1 >> qBarNandIdx) & 1) != 0) return false;
					if (stable1 < 0) stable1 = s1;
					else if (stable1 != s1) return false;
				}

				// Verify hold from stable0 and stable1 for both D=0 and D=1, including D toggles while E=0,
				// and confirm re-enabling E=1 still yields exact transparency.
				int[] baseStates = { stable0, stable1 };
				for (int q = 0; q < 2; q++)
				{
					if (!SettleNands(nCount, nandInA, nandInB, dataPin, enPin, q, 0, baseStates[q], out int hSame)) return false;
					if (((hSame >> outNandIdx) & 1) != q) return false;
					if (qBarNandIdx >= 0 && ((hSame >> qBarNandIdx) & 1) != (1 - q)) return false;

					if (!SettleNands(nCount, nandInA, nandInB, dataPin, enPin, 1 - q, 0, hSame, out int hFlipD)) return false;
					if (((hFlipD >> outNandIdx) & 1) != q) return false;
					if (qBarNandIdx >= 0 && ((hFlipD >> qBarNandIdx) & 1) != (1 - q)) return false;

					if (!SettleNands(nCount, nandInA, nandInB, dataPin, enPin, q, 0, hFlipD, out int hBack)) return false;
					if (((hBack >> outNandIdx) & 1) != q) return false;
					if (qBarNandIdx >= 0 && ((hBack >> qBarNandIdx) & 1) != (1 - q)) return false;

					if (!SettleNands(nCount, nandInA, nandInB, dataPin, enPin, 1 - q, 0, baseStates[q], out int hDirectFlip)) return false;
					if (((hDirectFlip >> outNandIdx) & 1) != q) return false;
					if (qBarNandIdx >= 0 && ((hDirectFlip >> qBarNandIdx) & 1) != (1 - q)) return false;

					// Verify that changing E: 0->1 while D=q keeps q, and while D=1-q changes to 1-q
					if (!SettleNands(nCount, nandInA, nandInB, dataPin, enPin, q, 1, hSame, out int reSame) || reSame != baseStates[q]) return false;
					if (!SettleNands(nCount, nandInA, nandInB, dataPin, enPin, 1 - q, 1, hFlipD, out int reFlip) || reFlip != baseStates[1 - q]) return false;
				}

				return true;
			}

			static bool SettleNands(int nCount, int[] nandInA, int[] nandInB, int dataPin, int enPin, int dVal, int eVal, int state, out int settled)
			{
				int in0 = dataPin == 0 ? dVal : eVal;
				int in1 = dataPin == 1 ? dVal : eVal;
				int cur = state;

				for (int iter = 0; iter < 32; iter++)
				{
					int next = 0;
					for (int g = 0; g < nCount; g++)
					{
						int ia = nandInA[g];
						int ib = nandInB[g];
						int va = ia < 0 ? 0 : (ia == 0 ? in0 : (ia == 1 ? in1 : ((cur >> (ia - 2)) & 1)));
						int vb = ib < 0 ? 0 : (ib == 0 ? in0 : (ib == 1 ? in1 : ((cur >> (ib - 2)) & 1)));
						if ((va & vb) == 0) next |= 1 << g;
					}
					if (next == cur)
					{
						settled = cur;
						return true;
					}
					cur = next;
				}

				settled = cur;
				return false;
			}

			static bool CollectPureNandNetwork(SimChip chip, List<SimChip> nands, Dictionary<SimChip, int> nandIndexMap, Dictionary<SimPin, SimPin> localDriver)
			{
				if (chip.IsLazy) chip.EnsureMaterialized();
				for (int i = 0; i < chip.InputPins.Length; i++)
				{
					SimPin src = chip.InputPins[i];
					SimPin[] targets = src.ConnectedTargetPins;
					for (int t = 0; t < targets.Length; t++)
					{
						SimPin dst = targets[t];
						if (localDriver.ContainsKey(dst)) return false;
						localDriver[dst] = src;
					}
				}

				SimChip[] subs = chip.SubChips;
				for (int i = 0; i < subs.Length; i++)
				{
					SimChip sub = subs[i];

					for (int o = 0; o < sub.OutputPins.Length; o++)
					{
						SimPin src = sub.OutputPins[o];
						SimPin[] targets = src.ConnectedTargetPins;
						for (int t = 0; t < targets.Length; t++)
						{
							SimPin dst = targets[t];
							if (localDriver.ContainsKey(dst)) return false;
							localDriver[dst] = src;
						}
					}

					if (!sub.IsBuiltin)
					{
						if (!CollectPureNandNetwork(sub, nands, nandIndexMap, localDriver)) return false;
					}
					else
					{
						switch (sub.ChipType)
						{
							case ChipType.Nand:
								nandIndexMap[sub] = nands.Count;
								nands.Add(sub);
								break;
						case ChipType.Split_4To1Bit:
						case ChipType.Split_8To4Bit:
						case ChipType.Split_8To1Bit:
						case ChipType.Merge_1To4Bit:
						case ChipType.Merge_4To8Bit:
						case ChipType.Merge_1To8Bit:
						case ChipType.Split_Var:
						case ChipType.Merge_Var:
						case ChipType.Bus_1Bit:
						case ChipType.Bus_4Bit:
						case ChipType.Bus_8Bit:
						case ChipType.Bus_VarBit:
						case ChipType.BusTerminus_1Bit:
						case ChipType.BusTerminus_4Bit:
						case ChipType.BusTerminus_8Bit:
						case ChipType.BusTerminus_VarBit:
							break;
							default:
								return false;
						}
					}
				}

				return true;
			}

			static int IndexOfPin(SimPin[] pins, SimPin target)
			{
				for (int i = 0; i < pins.Length; i++) if (pins[i] == target) return i;
				return -1;
			}
		}
	}
}