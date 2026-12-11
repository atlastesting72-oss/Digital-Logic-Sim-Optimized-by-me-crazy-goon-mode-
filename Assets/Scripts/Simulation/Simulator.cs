using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using DLS.Description;
using DLS.Game;
using Random = System.Random;

namespace DLS.Simulation
{
	public static class Simulator
	{
		public static readonly Random rng = new();
		static readonly Stopwatch stopwatch = Stopwatch.StartNew();
		public static int stepsPerClockTransition;
		public static long simulationFrame;
		static uint pcg_rngState = InitPcgSeed();

		// When sim is first built, or whenever modified, it needs to rebuild the compiled flat netlist
		public static bool needsOrderPass;

		// Every n frames the simulation permits some random modifications to traversal order of sequential chips (to randomize outcome of race conditions)
		public static bool canDynamicReorderThisFrame;

		static SimChip prevRootSimChip;
		static SimCompiledNetlist compiledNetlist;
		static readonly object netlistSyncLock = new();

		// Cached dev-input pin -> signal mappings (rebuilt only when inputPins array reference or netlist changes)
		static DevPinInstance[] cachedInputPinsArray;
		static SimCompiledNetlist cachedInputPinsNetlist;
		static int[] cachedInputSignalIndices = Array.Empty<int>();
		static SimPin[] cachedInputSimPins = Array.Empty<SimPin>();

		static double elapsedSecondsOld;
		static double deltaTime;
		static SimAudio audioState;

		// Held by the sim thread while it steps the compiled netlist (NOT while compiling, so waits stay short: one batch
		// is bounded to ~2.5 ms). Other threads must take it around read-modify-write edits of live chip InternalState
		// (RAM / ROM / EEPROM editors): RAM words pack 4 bytes, so an unsynchronized edit and a circuit write to the same
		// word could silently undo each other.
		public static readonly object LiveStateLock = new();

		// Modifications to the sim are made from the main thread, but only applied on the sim thread to avoid conflicts
		static readonly ConcurrentQueue<SimModifyCommand> modificationQueue = new();
		internal static bool HasPendingModifications => !modificationQueue.IsEmpty;

		static uint InitPcgSeed()
		{
			uint r;
			lock (rng)
			{
				r = (uint)rng.Next() ^ ((uint)rng.Next() << 16);
			}
			long ts = Stopwatch.GetTimestamp();
			uint s = r ^ (uint)ts ^ (uint)(ts >> 32) ^ (uint)Guid.NewGuid().GetHashCode();
			// Avalanche mix for full 32-bit entropy
			s ^= s >> 16;
			s *= 0x85EBCA6Bu;
			s ^= s >> 13;
			s *= 0xC2B2AE35u;
			s ^= s >> 16;
			return s == 0 ? 0x85EBCA6Bu : s;
		}

		static bool netlistFlushed;

		static void EnsureNetlistCompiled(SimChip rootSimChip)
		{
			if (rootSimChip != prevRootSimChip || needsOrderPass || compiledNetlist == null || compiledNetlist.RootChip != rootSimChip)
			{
				int nodeHint = 0;
				int sigHint = 0;
				// Preserve live latch/register states if switching away from an active chip or externally flagged for reorder
				if (compiledNetlist != null)
				{
					if (!netlistFlushed)
					{
						compiledNetlist.FlushAllSignalsToSimChips();
					}
					if (compiledNetlist.RootChip == rootSimChip)
					{
						nodeHint = compiledNetlist.NodeCount;
						sigHint = compiledNetlist.SignalCount;
					}
					// Release old netlist before allocating the next one to avoid 2x peak RAM spikes on giant circuits
					lock (netlistSyncLock)
					{
						compiledNetlist = null;
						cachedInputPinsNetlist = null;
					}
				}

				SimCompiledNetlist next = SimCompiledNetlist.Compile(rootSimChip, nodeHint, sigHint);
				lock (netlistSyncLock)
				{
					compiledNetlist = next;
					prevRootSimChip = rootSimChip;
					needsOrderPass = false;
					netlistFlushed = false;
					cachedInputPinsNetlist = null;
				}
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static void SyncPlayerInputPins(SimCompiledNetlist netlist, SimChip rootSimChip, DevPinInstance[] inputPins)
		{
			if (inputPins == null || inputPins.Length == 0) return;

			if (!ReferenceEquals(cachedInputPinsArray, inputPins) || !ReferenceEquals(cachedInputPinsNetlist, netlist))
			{
				RebuildInputPinCache(netlist, rootSimChip, inputPins);
			}

			int[] sigIndices = cachedInputSignalIndices;
			SimPin[] simPins = cachedInputSimPins;
			int len = inputPins.Length;

			for (int i = 0; i < len; i++)
			{
				PinInstance p = inputPins[i].Pin;
				uint playerState = p.PlayerInputState;
				p.State = playerState;
				uint playerStateHi = p.PlayerInputStateHi;
				p.StateHi = playerStateHi;

				int sig = sigIndices[i];
				if (sig >= 0)
				{
					netlist.SetRootInputSignal(sig, playerState);
					netlist.SetRootInputSignalHi(sig, playerStateHi);
					SimPin sp = simPins[i];
					if (sp != null)
					{
						sp.State = playerState;
						sp.StateHi = playerStateHi;
					}
				}
			}
		}

		static void RebuildInputPinCache(SimCompiledNetlist netlist, SimChip rootSimChip, DevPinInstance[] inputPins)
		{
			int len = inputPins.Length;
			int[] sigIndices = new int[len];
			SimPin[] simPins = new SimPin[len];

			for (int i = 0; i < len; i++)
			{
				DevPinInstance input = inputPins[i];
				if (netlist.TryGetRootInputSignal(input.Pin.Address.PinOwnerID, out int sig))
				{
					sigIndices[i] = sig;
					rootSimChip.TryGetSimPinFromAddress(input.Pin.Address, out simPins[i]);
				}
				else
				{
					sigIndices[i] = -1;
				}
			}

			cachedInputSignalIndices = sigIndices;
			cachedInputSimPins = simPins;
			cachedInputPinsArray = inputPins;
			cachedInputPinsNetlist = netlist;
		}

		// ---- Community-Edit port: interactive chip state APIs (called from UI thread) ----

		// Press/release a BUTTON chip (evaluated by the netlist StateOut node each tick)
		public static void SetButtonPressed(SimChip buttonChip, bool pressed)
		{
			if (buttonChip == null || buttonChip.ChipType != ChipType.Button) return;
			uint[] st = buttonChip.InternalState;
			if (st.Length < 2) return;
			uint newVal = pressed ? 1u : 0u;
			if (st[1] == newVal) return; // [1] = pressed; [0] is the colour index
			st[1] = newVal;
			NotifyChipInternalStateChanged(buttonChip);
		}

		// Flip a TOGGLE / DIP-switch chip (persists through the chip's InternalData on save)
		public static void ToggleSimChipState(SimChip toggleChip)
		{
			if (toggleChip == null || toggleChip.ChipType != ChipType.Toggle) return;
			toggleChip.InternalState[0] = toggleChip.InternalState[0] == 0u ? 1u : 0u;
			NotifyChipInternalStateChanged(toggleChip);
		}

		// Set a CONSTANT-8 chip's output value (via its edit menu)
		public static void SetConstant8Value(SimChip constChip, uint value)
		{
			if (constChip == null || constChip.ChipType != ChipType.Const_8Bit) return;
			value &= 0xFFu;
			if (constChip.InternalState[0] == value) return;
			constChip.InternalState[0] = value;
			NotifyChipInternalStateChanged(constChip);
		}

		// ---- Speed statistics for the SPS chip (wall-clock rolling window) ----
		static readonly System.Diagnostics.Stopwatch spsStopwatch = System.Diagnostics.Stopwatch.StartNew();
		static long spsWindowStartMs;
		static long spsWindowTicks;
		static volatile uint cachedStepsPerSecond;
		static volatile uint cachedStepsPerClock;

		public static uint StepsPerSecond => cachedStepsPerSecond;
		public static uint StepsPerClockStat => cachedStepsPerClock;

		static void UpdateSpeedStats(long ticks = 1)
		{
			spsWindowTicks += ticks;
			cachedStepsPerClock = (uint)Math.Max(stepsPerClockTransition, 0);
			long nowMs = spsStopwatch.ElapsedMilliseconds;
			long window = nowMs - spsWindowStartMs;
			// Live rolling estimate (updates every tick), window resets every 500 ms
			cachedStepsPerSecond = (uint)(spsWindowTicks * 1000L / Math.Max(window, 1));
			if (window >= 500)
			{
				spsWindowStartMs = nowMs;
				spsWindowTicks = 0;
			}
		}

		// ---- Unix time cache for the RTC chip (refreshed at most once per second) ----
		static long cachedUnixTime;
		static long unixTimeRefreshMs;

		public static uint CachedUnixTimeSeconds
		{
			get
			{
				long nowMs = System.Diagnostics.Stopwatch.GetTimestamp() * 1000L / System.Diagnostics.Stopwatch.Frequency;
				if (nowMs - unixTimeRefreshMs >= 1000 || unixTimeRefreshMs == 0)
				{
					cachedUnixTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
					unixTimeRefreshMs = nowMs;
				}
				return unchecked((uint)cachedUnixTime);
			}
		}

		public static void RunSimulationStep(SimChip rootSimChip, DevPinInstance[] inputPins, SimAudio audioState)
		{
			UpdateSpeedStats();
			Simulator.audioState = audioState;
			EnsureNetlistCompiled(rootSimChip);
			SimCompiledNetlist netlist = compiledNetlist;

			bool trackAudio = audioState != null && (netlist.HasBuzzers || audioState.HasActiveOrSmoothing);
			if (trackAudio) audioState.InitFrame();

			canDynamicReorderThisFrame = simulationFrame % 100L == 0L;
			simulationFrame++;

			SyncPlayerInputPins(netlist, rootSimChip, inputPins);
			ulong keyMask = SimKeyboardHelper.CurrentMask;
			lock (LiveStateLock)
			{
				netlist.StepOneTick(simulationFrame, stepsPerClockTransition, keyMask, audioState, trackAudio);
			}

			if (trackAudio) UpdateAudioState();

			// Community-Edit port: lifetime simulation-step counter for the project stats menu
			if (Project.ActiveProject != null) Project.ActiveProject.description.StepsRanSinceCreated++;
		}

		// Compile (if needed) and settle the circuit at the CURRENT frame without advancing simulated time.
		// Used right after a live edit so the UI never shows a dead frame, without the edit itself costing a tick:
		// a full RunSimulationStep here advanced the clock on every placed wire/chip, so at low tick rates clocks
		// ran visibly faster than the configured rate while editing. Clock outputs are a pure function of the frame,
		// so re-evaluating at the same frame only propagates the edit.
		public static void SettleAfterEdit(SimChip rootSimChip, DevPinInstance[] inputPins, SimAudio audioState)
		{
			Simulator.audioState = audioState;
			EnsureNetlistCompiled(rootSimChip);
			SimCompiledNetlist netlist = compiledNetlist;
			SyncPlayerInputPins(netlist, rootSimChip, inputPins);
			ulong keyMask = SimKeyboardHelper.CurrentMask;
			lock (LiveStateLock)
			{
				netlist.StepOneTick(simulationFrame, stepsPerClockTransition, keyMask, audioState, false);
			}
		}

		// Execute multiple simulation steps in a tight batch (amortizes input sync, key snapshot, and audio timing).
		// Pass a non-zero Stopwatch deadlineTimestamp to cap wall-clock latency per call for responsive UI/edits.
		public static int RunSimulationBatch(SimChip rootSimChip, DevPinInstance[] inputPins, SimAudio audioState, int stepCount, long deadlineTimestamp = 0)
		{
			if (stepCount <= 1)
			{
				if (stepCount == 1) RunSimulationStep(rootSimChip, inputPins, audioState);
				return stepCount > 0 ? 1 : 0;
			}

			Simulator.audioState = audioState;
			EnsureNetlistCompiled(rootSimChip);
			SimCompiledNetlist netlist = compiledNetlist;

			bool trackAudio = audioState != null && (netlist.HasBuzzers || audioState.HasActiveOrSmoothing);
			if (trackAudio) audioState.InitFrame();

			SyncPlayerInputPins(netlist, rootSimChip, inputPins);
			ulong keyMask = SimKeyboardHelper.CurrentMask;

			long frame = simulationFrame;
			int executed;
			lock (LiveStateLock)
			{
				executed = netlist.StepBatch(ref frame, stepsPerClockTransition, keyMask, audioState, stepCount, deadlineTimestamp);
			}
			simulationFrame = frame;
			// One stopwatch read per batch (was one per executed tick: up to 65536 timer reads per batch,
			// which dominated the cost of quiescent fast-forwarded batches).
			if (executed > 0) UpdateSpeedStats(executed);
			canDynamicReorderThisFrame = (frame % 100L) == 0L;

			if (trackAudio) UpdateAudioState();

			// Community-Edit port: lifetime simulation-step counter for the project stats menu
			if (executed > 0 && Project.ActiveProject != null) Project.ActiveProject.description.StepsRanSinceCreated += (ulong)executed;
			return executed;
		}

		// Synchronize live flat signal values into the currently viewed SimChip (and any embedded displays).
		// Called once per render frame from DevChipInstance.UpdateStateFromSim (and debug inspector).
		public static void SyncViewedChip(SimChip viewedSimChip)
		{
			SimCompiledNetlist netlist = compiledNetlist;
			if (netlist != null && viewedSimChip != null)
			{
				netlist.SyncObservedChip(viewedSimChip);
			}
		}

		// Lock-free breakpoint request set by HALT chips on rising edge
		static int haltRequested;

		public static bool IsHaltRequested
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => System.Threading.Volatile.Read(ref haltRequested) != 0;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void TriggerHaltBreakpoint() => System.Threading.Volatile.Write(ref haltRequested, 1);

		public static bool ConsumeHaltRequest() => System.Threading.Interlocked.Exchange(ref haltRequested, 0) != 0;

		// Read the live address currently applied to a built-in RAM or byte ROM chip (for live inspector highlighting)
		public static bool TryGetRamCurrentAddress(SimChip chip, out int address)
		{
			address = 0;
			if (chip == null) return false;
			SimCompiledNetlist netlist = compiledNetlist;
			if (netlist != null && netlist.TryGetLiveRamAddress(chip, out address))
			{
				return true;
			}

			int byteCount = ChipTypeHelper.GetByteMemorySize(chip.ChipType);
			if (byteCount <= 0) return false;
			uint mask = (uint)(byteCount - 1);
			int inLen = chip.InputPins.Length;
			uint raw = inLen switch
			{
				2 => ((chip.InputPins[0].State & 0xFFu) << 8) | (chip.InputPins[1].State & 0xFFu),
				5 => chip.InputPins[0].State & 0xFFu,
				6 => ((chip.InputPins[0].State & 0xFu) << 8) | (chip.InputPins[1].State & 0xFFu),
				7 => ((chip.InputPins[0].State & 0xFu) << 16) | ((chip.InputPins[1].State & 0xFFu) << 8) | (chip.InputPins[2].State & 0xFFu),
				_ => 0u
			};
			address = (int)(raw & mask);
			return true;
		}

		// Notify flat simulator that a builtin chip's InternalState was modified externally (ROM/RAM edit, Key bind, Pulse width)
		public static void NotifyChipInternalStateChanged(SimChip chip)
		{
			SimCompiledNetlist netlist = compiledNetlist;
			if (netlist != null && chip != null)
			{
				netlist.MarkChipInternalStateDirty(chip);
			}
		}

		// Diagnostic counts for the currently compiled netlist
		public static (int nodes, int signals, int lutInstances) GetCompiledStats()
		{
			SimCompiledNetlist netlist = compiledNetlist;
			return netlist != null ? (netlist.NodeCount, netlist.SignalCount, netlist.LutInstanceCount) : (0, 0, 0);
		}

		public static void UpdateInPausedState()
		{
			if (audioState != null && audioState.HasActiveOrSmoothing)
			{
				audioState.InitFrame();
				UpdateAudioState();
			}
		}

		static void UpdateAudioState()
		{
			double elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
			deltaTime = simulationFrame <= 1 ? 0 : elapsedSeconds - elapsedSecondsOld;
			elapsedSecondsOld = elapsedSeconds;
			audioState.NotifyAllNotesRegistered(deltaTime);
		}

		public static void UpdateKeyboardInputFromMainThread(bool captureAsciiQueue = true)
		{
			SimKeyboardHelper.RefreshInputState(captureAsciiQueue);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static uint NextRandomUInt()
		{
			uint state = pcg_rngState;
			pcg_rngState = state * 747796405u + 2891336453u;
			uint word = ((state >> (int)((state >> 28) + 4)) ^ state) * 277803737u;
			return (word >> 22) ^ word;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool RandomBool()
		{
			return (NextRandomUInt() & 0x80000000u) == 0;
		}

		// Also used by on-demand View Mode combinational evaluation for LUT-collapsed subchips
		// State reads/writes in the legacy per-chip traversal must tolerate a description whose
		// InternalData was empty or truncated (older save, chip created without data, placeholder chip).
		// Missing words read as 0 and writes are dropped, instead of throwing IndexOutOfRangeException.
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static uint ReadState(SimChip chip, int index)
		{
			uint[] st = chip.InternalState;
			return st != null && (uint)index < (uint)st.Length ? st[index] : 0u;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static void WriteState(SimChip chip, int index, uint value)
		{
			uint[] st = chip.InternalState;
			if (st != null && (uint)index < (uint)st.Length) st[index] = value;
		}

		// Bit idx (0-31) of a wide packed pin value (lo word = bits 0-15, hi word = bits 16-31; each word is 16 value + 16 tri bits)
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static uint ReadWideBit(uint lo, uint hi, int idx, out uint tri)
		{
			uint word = idx < 16 ? lo : hi;
			int k = idx & 15;
			tri = (word >> (k + 16)) & 1u;
			return (word >> k) & 1u;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static void WriteWideBit(ref uint lo, ref uint hi, int idx, uint bit, uint tri)
		{
			int k = idx & 15;
			if (idx < 16) lo |= (bit << k) | (tri << (k + 16));
			else hi |= (bit << k) | (tri << (k + 16));
		}

		internal static void ProcessBuiltinChip(SimChip chip)
		{
			switch (chip.ChipType)
			{
				// ---- Process Built-in chips ----
				case ChipType.Nand:
				{
					uint nandOp = 1u ^ (chip.InputPins[0].State & chip.InputPins[1].State);
					chip.OutputPins[0].State = nandOp & 1u;
					break;
				}
				case ChipType.Clock:
				{
					bool high = stepsPerClockTransition > 0 && ((simulationFrame / stepsPerClockTransition) & 1L) == 0L;
					chip.OutputPins[0].State = high ? PinState.LogicHigh : PinState.LogicLow;
					break;
				}
				case ChipType.Pulse:
				{
					const int pulseDurationIndex = 0;
					const int pulseTicksRemainingIndex = 1;
					const int pulseInputOldIndex = 2;

					uint inputState = chip.InputPins[0].State;
					bool pulseInputHigh = PinState.FirstBitHigh(inputState);
					uint pulseTicksRemaining = ReadState(chip, pulseTicksRemainingIndex);

					if (pulseTicksRemaining == 0)
					{
						bool isRisingEdge = pulseInputHigh && ReadState(chip, pulseInputOldIndex) == 0;
						if (isRisingEdge)
						{
							pulseTicksRemaining = ReadState(chip, pulseDurationIndex);
							WriteState(chip, pulseTicksRemainingIndex, pulseTicksRemaining);
						}
					}

					uint outputState = PinState.LogicLow;
					if (pulseTicksRemaining > 0)
					{
						WriteState(chip, pulseTicksRemainingIndex, pulseTicksRemaining - 1u);
						outputState = PinState.LogicHigh;
					}
					else if (PinState.GetTristateFlags(inputState) != 0)
					{
						PinState.SetAllDisconnected(ref outputState);
					}

					chip.OutputPins[0].State = outputState;
					WriteState(chip, pulseInputOldIndex, pulseInputHigh ? 1u : 0u);

					break;
				}
				case ChipType.Split_4To1Bit:
				{
					uint inState4Bit = chip.InputPins[0].State;
					chip.OutputPins[0].State = (inState4Bit >> 3) & PinState.SingleBitMask;
					chip.OutputPins[1].State = (inState4Bit >> 2) & PinState.SingleBitMask;
					chip.OutputPins[2].State = (inState4Bit >> 1) & PinState.SingleBitMask;
					chip.OutputPins[3].State = inState4Bit & PinState.SingleBitMask;
					break;
				}
				case ChipType.Merge_1To4Bit:
				{
					uint stateA = chip.InputPins[3].State & PinState.SingleBitMask; // lsb
					uint stateB = chip.InputPins[2].State & PinState.SingleBitMask;
					uint stateC = chip.InputPins[1].State & PinState.SingleBitMask;
					uint stateD = chip.InputPins[0].State & PinState.SingleBitMask;
					chip.OutputPins[0].State = stateA | (stateB << 1) | (stateC << 2) | (stateD << 3);
					break;
				}
				case ChipType.Merge_1To8Bit:
				{
					uint stateA = chip.InputPins[7].State & PinState.SingleBitMask; // lsb
					uint stateB = chip.InputPins[6].State & PinState.SingleBitMask;
					uint stateC = chip.InputPins[5].State & PinState.SingleBitMask;
					uint stateD = chip.InputPins[4].State & PinState.SingleBitMask;
					uint stateE = chip.InputPins[3].State & PinState.SingleBitMask;
					uint stateF = chip.InputPins[2].State & PinState.SingleBitMask;
					uint stateG = chip.InputPins[1].State & PinState.SingleBitMask;
					uint stateH = chip.InputPins[0].State & PinState.SingleBitMask;
					chip.OutputPins[0].State = stateA | (stateB << 1) | (stateC << 2) | (stateD << 3) | (stateE << 4) | (stateF << 5) | (stateG << 6) | (stateH << 7);
					break;
				}
				case ChipType.Merge_4To8Bit:
				{
					PinState.Set8BitFrom4BitSources(ref chip.OutputPins[0].State, chip.InputPins[1].State, chip.InputPins[0].State);
					break;
				}
				case ChipType.Split_8To4Bit:
				{
					uint in8 = chip.InputPins[0].State;
					PinState.Set4BitFrom8BitSource(ref chip.OutputPins[0].State, in8, false);
					PinState.Set4BitFrom8BitSource(ref chip.OutputPins[1].State, in8, true);
					break;
				}
				case ChipType.Split_8To1Bit:
				{
					uint in8 = chip.InputPins[0].State;
					chip.OutputPins[0].State = (in8 >> 7) & PinState.SingleBitMask;
					chip.OutputPins[1].State = (in8 >> 6) & PinState.SingleBitMask;
					chip.OutputPins[2].State = (in8 >> 5) & PinState.SingleBitMask;
					chip.OutputPins[3].State = (in8 >> 4) & PinState.SingleBitMask;
					chip.OutputPins[4].State = (in8 >> 3) & PinState.SingleBitMask;
					chip.OutputPins[5].State = (in8 >> 2) & PinState.SingleBitMask;
					chip.OutputPins[6].State = (in8 >> 1) & PinState.SingleBitMask;
					chip.OutputPins[7].State = in8 & PinState.SingleBitMask;
					break;
				}
				case ChipType.TriStateBuffer:
				{
					if (PinState.FirstBitHigh(chip.InputPins[1].State)) chip.OutputPins[0].State = chip.InputPins[0].State;
					else PinState.SetAllDisconnected(ref chip.OutputPins[0].State);
					break;
				}
				case ChipType.Key:
				{
					bool isHeld = SimKeyboardHelper.KeyIsHeldFast(SimKeyboardHelper.CurrentMask, SimKeyboardHelper.CurrentMaskHi, ReadState(chip, 0));
					chip.OutputPins[0].State = isHeld ? PinState.LogicHigh : PinState.LogicLow;
					break;
				}
				case ChipType.DisplayRGB:
				{
					const int addressSpace = 256;
					uint address = chip.InputPins[0].State & 0xFFu;
					uint clockPin = chip.InputPins[7].State;

					bool clockHigh = PinState.FirstBitHigh(clockPin);
					bool isRisingEdge = clockHigh && chip.InternalState[addressSpace * 2] == 0;
					chip.InternalState[addressSpace * 2] = clockHigh ? 1u : 0;

					if (isRisingEdge)
					{
						if (PinState.FirstBitHigh(chip.InputPins[4].State))
						{
							Array.Clear(chip.InternalState, addressSpace, addressSpace);
						}
						else if (PinState.FirstBitHigh(chip.InputPins[5].State))
						{
							uint data = (uint)(PinState.GetBitStates(chip.InputPins[1].State)
								| (PinState.GetBitStates(chip.InputPins[2].State) << 4)
								| (PinState.GetBitStates(chip.InputPins[3].State) << 8));
							chip.InternalState[address + addressSpace] = data;
						}

						if (PinState.FirstBitHigh(chip.InputPins[6].State))
						{
							Array.Copy(chip.InternalState, addressSpace, chip.InternalState, 0, addressSpace);
						}
					}

					uint colData = chip.InternalState[address];
					chip.OutputPins[0].State = colData & 0b1111u;
					chip.OutputPins[1].State = (colData >> 4) & 0b1111u;
					chip.OutputPins[2].State = (colData >> 8) & 0b1111u;
					break;
				}
				case ChipType.DisplayDot:
				{
					const int addressSpace = 256;
					uint address = chip.InputPins[0].State & 0xFFu;
					uint clockPin = chip.InputPins[5].State;

					bool clockHigh = PinState.FirstBitHigh(clockPin);
					bool isRisingEdge = clockHigh && chip.InternalState[addressSpace * 2] == 0;
					chip.InternalState[addressSpace * 2] = clockHigh ? 1u : 0;

					if (isRisingEdge)
					{
						if (PinState.FirstBitHigh(chip.InputPins[2].State))
						{
							Array.Clear(chip.InternalState, addressSpace, addressSpace);
						}
						else if (PinState.FirstBitHigh(chip.InputPins[3].State))
						{
							chip.InternalState[address + addressSpace] = PinState.GetBitStates(chip.InputPins[1].State);
						}

						if (PinState.FirstBitHigh(chip.InputPins[4].State))
						{
							Array.Copy(chip.InternalState, addressSpace, chip.InternalState, 0, addressSpace);
						}
					}

					chip.OutputPins[0].State = (ushort)chip.InternalState[address];
					break;
				}
				case ChipType.dev_Ram_8Bit:
				{
					uint address = chip.InputPins[0].State & 0xFFu;
					uint clockPin = chip.InputPins[4].State;

					bool clockHigh = PinState.FirstBitHigh(clockPin);
					bool isRisingEdge = clockHigh && chip.InternalState[256] == 0;
					chip.InternalState[256] = clockHigh ? 1u : 0;

					if (isRisingEdge)
					{
						if (PinState.FirstBitHigh(chip.InputPins[3].State))
						{
							Array.Clear(chip.InternalState, 0, 256);
						}
						else if (PinState.FirstBitHigh(chip.InputPins[2].State))
						{
							chip.InternalState[address] = PinState.GetBitStates(chip.InputPins[1].State);
						}
					}

					chip.OutputPins[0].State = (ushort)chip.InternalState[address];
					break;
				}
				case ChipType.Ram_256x8:
				case ChipType.Ram_4Kx8:
				case ChipType.Ram_128Kx8:
				case ChipType.Ram_1Mx8:
				{
					uint[] state = chip.InternalState;
					int wordCount = state.Length - 1;
					uint addrMask = (uint)((wordCount << 2) - 1);
					SimPin[] ins = chip.InputPins;
					uint address;
					int dIdx;
					if (ins.Length == 5)
					{
						address = ins[0].State & 0xFFu;
						dIdx = 1;
					}
					else if (ins.Length == 6)
					{
						address = ((ins[0].State & 0xFu) << 8) | (ins[1].State & 0xFFu);
						dIdx = 2;
					}
					else
					{
						address = (((ins[0].State & 0xFu) << 16) | ((ins[1].State & 0xFFu) << 8) | (ins[2].State & 0xFFu)) & addrMask;
						dIdx = 3;
					}

					bool clockHigh = PinState.FirstBitHigh(ins[dIdx + 3].State);
					bool isRisingEdge = clockHigh && state[wordCount] == 0;
					state[wordCount] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if (PinState.FirstBitHigh(ins[dIdx + 2].State))
						{
							Array.Clear(state, 0, wordCount);
						}
						else if (PinState.FirstBitHigh(ins[dIdx + 1].State))
						{
							int wIdx = (int)(address >> 2);
							int sh = (int)((address & 3u) << 3);
							uint val = ins[dIdx].State & 0xFFu;
							state[wIdx] = (state[wIdx] & ~(0xFFu << sh)) | (val << sh);
						}
					}

					chip.OutputPins[0].State = (state[address >> 2] >> (int)((address & 3u) << 3)) & 0xFFu;
					break;
				}
				case ChipType.Rom_256x16:
				{
					uint address = chip.InputPins[0].State & 0xFFu;
					uint data = chip.InternalState[address];
					chip.OutputPins[0].State = (data >> 8) & 0xFFu;
					chip.OutputPins[1].State = data & 0xFFu;
					break;
				}
				case ChipType.Rom_4Kx8:
				case ChipType.Rom_64Kx8:
				{
					uint mask = (uint)(ChipTypeHelper.GetByteRomSize(chip.ChipType) - 1);
					uint address = (((chip.InputPins[0].State & 0xFFu) << 8) | (chip.InputPins[1].State & 0xFFu)) & mask;
					chip.OutputPins[0].State = (chip.InternalState[address >> 2] >> (int)((address & 3u) << 3)) & 0xFFu;
					break;
				}
				case ChipType.DisplayRGB_64x64:
				{
					const int pixelCount = 4096;
					uint[] st = chip.InternalState;
					SimPin[] ins = chip.InputPins;
					uint x = ins[0].State & 0x3Fu;
					uint y = ins[1].State & 0x3Fu;
					uint addr = (y << 6) | x;

					bool clockHigh = PinState.FirstBitHigh(ins[8].State);
					bool isRisingEdge = clockHigh && st[pixelCount * 2] == 0u;
					st[pixelCount * 2] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if (PinState.FirstBitHigh(ins[5].State))
						{
							Array.Clear(st, pixelCount, pixelCount);
						}
						else if (PinState.FirstBitHigh(ins[6].State))
						{
							uint r = ins[2].State & 0xFu;
							uint g = ins[3].State & 0xFu;
							uint b = ins[4].State & 0xFu;
							st[addr + pixelCount] = r | (g << 4) | (b << 8);
						}

						if (PinState.FirstBitHigh(ins[7].State))
						{
							Array.Copy(st, pixelCount, st, 0, pixelCount);
						}
					}

					uint colData = st[addr];
					chip.OutputPins[0].State = colData & 0xFu;
					chip.OutputPins[1].State = (colData >> 4) & 0xFu;
					chip.OutputPins[2].State = (colData >> 8) & 0xFu;
					break;
				}
				case ChipType.DisplayDot_128x64:
				{
					const int wordCount = 256; // 128 * 64 / 32
					uint[] st = chip.InternalState;
					SimPin[] ins = chip.InputPins;
					uint x = ins[0].State & 0x7Fu;
					uint y = ins[1].State & 0x3Fu;
					int wordIdx = (int)((y << 2) | (x >> 5));
					uint bitMask = 1u << (int)(x & 31u);

					bool clockHigh = PinState.FirstBitHigh(ins[6].State);
					bool isRisingEdge = clockHigh && st[wordCount * 2] == 0u;
					st[wordCount * 2] = clockHigh ? 1u : 0u;

					if (isRisingEdge)
					{
						if (PinState.FirstBitHigh(ins[3].State))
						{
							Array.Clear(st, wordCount, wordCount);
						}
						else if (PinState.FirstBitHigh(ins[4].State))
						{
							if (PinState.FirstBitHigh(ins[2].State)) st[wordCount + wordIdx] |= bitMask;
							else st[wordCount + wordIdx] &= ~bitMask;
						}

						if (PinState.FirstBitHigh(ins[5].State))
						{
							Array.Copy(st, wordCount, st, 0, wordCount);
						}
					}

					chip.OutputPins[0].State = (st[wordIdx] & bitMask) != 0u ? PinState.LogicHigh : PinState.LogicLow;
					break;
				}
				case ChipType.Keyboard:
				{
					SimPin[] ins = chip.InputPins;
					SimKeyboardHelper.StepKeyboardChip(
						chip.InternalState,
						PinState.FirstBitHigh(ins[0].State),
						PinState.FirstBitHigh(ins[1].State),
						PinState.FirstBitHigh(ins[2].State),
						out uint outKey,
						out uint outReady);
					chip.OutputPins[0].State = outKey;
					chip.OutputPins[1].State = outReady;
					break;
				}
				case ChipType.Rng_8Bit:
				{
					uint[] st = chip.InternalState;
					if (chip.InputPins[0].numInputConnections == 0)
					{
						chip.OutputPins[0].State = SimChip.NextChipRngByte(st);
					}
					else
					{
						bool clockHigh = PinState.FirstBitHigh(chip.InputPins[0].State);
						bool isRisingEdge = clockHigh && st[1] == 0u;
						st[1] = clockHigh ? 1u : 0u;
						if (isRisingEdge) SimChip.NextChipRngByte(st);
						chip.OutputPins[0].State = st[0] & 0xFFu;
					}
					break;
				}
				case ChipType.Halt:
				{
					uint[] st = chip.InternalState;
					bool haltHigh = PinState.FirstBitHigh(chip.InputPins[0].State);
					bool isRisingEdge = haltHigh && st[0] == 0u;
					st[0] = haltHigh ? 1u : 0u;
					if (isRisingEdge) TriggerHaltBreakpoint();
					break;
				}
				case ChipType.Const_Low:
				{
					chip.OutputPins[0].State = PinState.LogicLow;
					break;
				}
				case ChipType.Const_High:
				{
					chip.OutputPins[0].State = PinState.LogicHigh;
					break;
				}
				// Variable-width split/merge (MSB-first groups, same layout as the compiled SplitVar/MergeVar ops).
				// Needed for View Mode re-evaluation of LUT-collapsed chips that contain these splitters.
				case ChipType.Split_Var:
				{
					SimPin inPin = chip.InputPins[0];
					SimPin[] outs = chip.OutputPins;
					if (outs.Length == 0) break;
					int big = inPin.BitCount;
					int small = outs[0].BitCount;
					for (int i = 0; i < outs.Length; i++)
					{
						int loBit = big - (i + 1) * small;
						uint oLo = 0u, oHi = small > 16 ? 0u : PinState.AllDisconnectedHi;
						for (int b = 0; b < small; b++)
						{
							uint bit = ReadWideBit(inPin.State, inPin.StateHi, loBit + b, out uint tri);
							WriteWideBit(ref oLo, ref oHi, b, bit, tri);
						}
						outs[i].State = oLo;
						outs[i].StateHi = oHi;
					}
					break;
				}
				case ChipType.Merge_Var:
				{
					SimPin[] ins = chip.InputPins;
					SimPin outPin = chip.OutputPins[0];
					if (ins.Length == 0) break;
					int big = outPin.BitCount;
					int small = ins[0].BitCount;
					uint oLo = 0u, oHi = big > 16 ? 0u : PinState.AllDisconnectedHi;
					for (int i = 0; i < ins.Length; i++)
					{
						int loBit = big - (i + 1) * small;
						for (int b = 0; b < small; b++)
						{
							uint bit = ReadWideBit(ins[i].State, ins[i].StateHi, b, out uint tri);
							WriteWideBit(ref oLo, ref oHi, loBit + b, bit, tri);
						}
					}
					outPin.State = oLo;
					outPin.StateHi = oHi;
					break;
				}
				case ChipType.Buzzer:
				{
					int freqIndex = PinState.GetBitStates(chip.InputPins[0].State);
					uint volumeIndex = PinState.GetBitStates(chip.InputPins[1].State);
					audioState?.RegisterNote(freqIndex, volumeIndex);
					break;
				}
				// ---- Bus types ----
				default:
				{
					if (ChipTypeHelper.IsBusOriginType(chip.ChipType))
					{
						chip.OutputPins[0].State = chip.InputPins[0].State;
						chip.OutputPins[0].StateHi = chip.InputPins[0].StateHi; // bits 16-31 of wide buses
					}

					break;
				}
			}
		}

		public static SimChip BuildSimChip(ChipDescription chipDesc, ChipLibrary library)
		{
			return BuildSimChip(chipDesc, library, -1, null);
		}

		public static SimChip BuildSimChip(ChipDescription chipDesc, ChipLibrary library, int subChipID, uint[] internalState)
		{
			Dictionary<string, bool> collapseCache = new Dictionary<string, bool>(ChipDescription.NameComparer);
			bool isRoot = subChipID == -1;
			// Guards against a chip whose description (directly or through a chain of subchips) contains
			// itself: without this the builder recurses until the stack overflows, which kills the
			// process with no warning and no way to recover. Hand-edited/corrupted saves can do this.
			HashSet<string> buildPath = new HashSet<string>(ChipDescription.NameComparer);
			return BuildSimChipRecursive(chipDesc, library, subChipID, internalState, isRoot, collapseCache, buildPath);
		}


		// Inert stand-in for a subchip whose description is missing from the library, so a broken or
		// out-of-date save degrades to "this chip does nothing" instead of throwing on load.
		static SimChip CreateMissingChipPlaceholder(SubChipDescription subchipDesc)
		{
			ChipDescription placeholder = new()
			{
				Name = string.IsNullOrEmpty(subchipDesc.Name) ? "MISSING" : subchipDesc.Name,
				ChipType = ChipType.Custom,
				InputPins = Array.Empty<PinDescription>(),
				OutputPins = Array.Empty<PinDescription>(),
				SubChips = Array.Empty<SubChipDescription>(),
				Wires = Array.Empty<WireDescription>()
			};
			return new SimChip(placeholder, subchipDesc.ID, subchipDesc.InternalData, Array.Empty<SimChip>());
		}

		// Recursively build simulation chip hierarchy.
		// Non-root custom leaf chips verified as collapsible (pure LUT or transparent DLatch) have their first
		// instance built normally to verify the template, and all subsequent instances created lazily as shell
		// SimChips (external pins only). This saves 4x-10x memory and GC overhead inside large RAM/CPU designs;
		// internal subchips are materialized transparently if ever inspected in View Mode.
		static SimChip BuildSimChipRecursive(ChipDescription chipDesc, ChipLibrary library, int subChipID, uint[] internalState, bool isRoot, Dictionary<string, bool> collapseCache, HashSet<string> buildPath = null)
		{
			// Recursion guard. A custom chip already on the current build path means the project
			// contains a reference cycle (SELF contains SELF, or A -> B -> A). Report it once and
			// substitute an inert placeholder instead of overflowing the stack.
			bool named = chipDesc.ChipType == ChipType.Custom && !string.IsNullOrEmpty(chipDesc.Name);
			if (named && buildPath != null && !buildPath.Add(chipDesc.Name))
			{
				ReportCycleOnce(chipDesc.Name);
				return CreateMissingChipPlaceholder(new SubChipDescription
				{
					ID = subChipID,
					Name = chipDesc.Name,
					InternalData = internalState ?? Array.Empty<uint>()
				});
			}
			try
			{
			bool canCheckLazy = !isRoot
				&& collapseCache != null
				&& chipDesc.ChipType == ChipType.Custom
				&& chipDesc.SubChips.Length > 0
				&& !string.IsNullOrEmpty(chipDesc.Name);

			if (canCheckLazy && collapseCache.TryGetValue(chipDesc.Name, out bool isCollapsible) && isCollapsible)
			{
				SimChip shell = new(chipDesc, subChipID, internalState, Array.Empty<SimChip>());
				shell.SetLazy(chipDesc, library);
				return shell;
			}

			SubChipDescription[] subDescs = chipDesc.SubChips;
			SimChip[] subchips = subDescs.Length == 0 ? Array.Empty<SimChip>() : new SimChip[subDescs.Length];

			for (int i = 0; i < subDescs.Length; i++)
			{
				SubChipDescription subchipDesc = subDescs[i];
				if (!library.TryGetChipDescription(subchipDesc.Name, out ChipDescription subchipFullDesc) || subchipFullDesc == null)
				{
					// A subchip whose type is missing from the library (save made with a newer version, a chip
					// deleted after being placed, a typo'd name in a hand-edited file) used to NRE here and
					// took the whole project down at load time. Substitute an inert placeholder instead:
					// the chip keeps its position but drives all-disconnected outputs. Load paths report the
					// missing chip separately (DevChipInstance.LoadFromDescriptionTest already does).
					subchips[i] = CreateMissingChipPlaceholder(subchipDesc);
					continue;
				}
				subchips[i] = BuildSimChipRecursive(subchipFullDesc, library, subchipDesc.ID, subchipDesc.InternalData, false, collapseCache, buildPath);
			}

			SimChip simChip = new(chipDesc, subChipID, internalState, subchips);

			if (chipDesc.Wires.Length > 0)
			{
				simChip.AddConnectionsBatch(chipDesc.Wires);
			}

			if (canCheckLazy && !collapseCache.ContainsKey(chipDesc.Name))
			{
				collapseCache[chipDesc.Name] = SimCompiledNetlist.IsCollapsibleTemplate(simChip);
			}

			return simChip;
			}
			finally
			{
				if (named && buildPath != null) buildPath.Remove(chipDesc.Name);
			}
		}

		static bool cycleReportedOnce;

		// One console line per session: a cycle otherwise produces thousands of placeholders and
		// each one would log, drowning the log and adding load time to an already broken project.
		static void ReportCycleOnce(string chipName)
		{
			if (cycleReportedOnce) return;
			cycleReportedOnce = true;
			Console.Error.WriteLine($"[sim] Chip reference cycle detected at '{chipName}' -- the recursive " +
				$"reference was replaced with an inert placeholder. This project's chip descriptions reference " +
				$"themselves (directly or indirectly) and may be corrupt.");
		}

		// Populate internal subchips and wires of a single lazily deferred SimChip (e.g. on View Mode entry)
		internal static void MaterializeLazySubChips(SimChip target, ChipDescription chipDesc, ChipLibrary library)
		{
			// Same cycle guard as the builder: View Mode materialisation recurses through the same
			// hierarchy, so a cyclic project would overflow the stack here too.
			HashSet<string> buildPath = new HashSet<string>(ChipDescription.NameComparer);
			SubChipDescription[] subDescs = chipDesc.SubChips;
			SimChip[] subchips = subDescs.Length == 0 ? Array.Empty<SimChip>() : new SimChip[subDescs.Length];

			for (int i = 0; i < subDescs.Length; i++)
			{
				SubChipDescription subchipDesc = subDescs[i];
				if (!library.TryGetChipDescription(subchipDesc.Name, out ChipDescription subchipFullDesc) || subchipFullDesc == null)
				{
					subchips[i] = CreateMissingChipPlaceholder(subchipDesc);
					continue;
				}
				subchips[i] = BuildSimChipRecursive(subchipFullDesc, library, subchipDesc.ID, subchipDesc.InternalData, false, null, buildPath);
			}

			target.SubChips = subchips;
			WireDescription[] wires = chipDesc.Wires;
			for (int i = 0; i < wires.Length; i++)
			{
				target.AddConnection(wires[i].SourcePinAddress, wires[i].TargetPinAddress);
			}
		}

		public static void AddPin(SimChip simChip, int pinID, bool isInputPin, byte bitCount = 1)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddPin,
				modifyTarget = simChip,
				simPinToAdd = new SimPin(pinID, isInputPin, simChip, bitCount),
				pinIsInputPin = isInputPin
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemovePin(SimChip simChip, int pinID)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemovePin,
				modifyTarget = simChip,
				removePinID = pinID
			};
			modificationQueue.Enqueue(command);
		}

		public static void AddSubChip(SimChip simChip, ChipDescription desc, ChipLibrary chipLibrary, int subChipID, uint[] subChipInternalData)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddSubchip,
				modifyTarget = simChip,
				chipDesc = desc,
				lib = chipLibrary,
				subChipID = subChipID,
				subChipInternalData = subChipInternalData
			};
			modificationQueue.Enqueue(command);
		}

		public static void AddConnection(SimChip simChip, PinAddress source, PinAddress target)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddConnection,
				modifyTarget = simChip,
				sourcePinAddress = source,
				targetPinAddress = target
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemoveConnection(SimChip simChip, PinAddress source, PinAddress target)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemoveConnection,
				modifyTarget = simChip,
				sourcePinAddress = source,
				targetPinAddress = target
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemoveSubChip(SimChip simChip, int id)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemoveSubChip,
				modifyTarget = simChip,
				removeSubChipID = id
			};
			modificationQueue.Enqueue(command);
		}

		// Note: this should only be called from the sim thread
		public static bool ApplyModifications()
		{
			bool anyApplied = false;

			while (modificationQueue.TryDequeue(out SimModifyCommand cmd))
			{
				if (!anyApplied)
				{
					anyApplied = true;
					// Flush live flat signal states back to SimPin.State so latches/registers keep state across live edits
					compiledNetlist?.FlushAllSignalsToSimChips();
					netlistFlushed = true;
					needsOrderPass = true;
				}

				if (cmd.type == SimModifyCommand.ModificationType.AddSubchip)
				{
					SimChip newSubChip = BuildSimChip(cmd.chipDesc, cmd.lib, cmd.subChipID, cmd.subChipInternalData);
					cmd.modifyTarget.AddSubChip(newSubChip);
				}
				else if (cmd.type == SimModifyCommand.ModificationType.RemoveSubChip)
				{
					cmd.modifyTarget.RemoveSubChip(cmd.removeSubChipID);
				}
				else if (cmd.type == SimModifyCommand.ModificationType.AddConnection)
				{
					cmd.modifyTarget.AddConnection(cmd.sourcePinAddress, cmd.targetPinAddress);
				}
				else if (cmd.type == SimModifyCommand.ModificationType.RemoveConnection)
				{
					cmd.modifyTarget.RemoveConnection(cmd.sourcePinAddress, cmd.targetPinAddress);
				}
				else if (cmd.type == SimModifyCommand.ModificationType.AddPin)
				{
					cmd.modifyTarget.AddPin(cmd.simPinToAdd, cmd.pinIsInputPin);
				}
				else if (cmd.type == SimModifyCommand.ModificationType.RemovePin)
				{
					cmd.modifyTarget.RemovePin(cmd.removePinID);
				}
			}

			if (anyApplied)
			{
				cachedInputPinsNetlist = null;
			}

			return anyApplied;
		}

		public static void Reset()
		{
			simulationFrame = 0;
			pcg_rngState = InitPcgSeed();
			prevRootSimChip = null;
			compiledNetlist = null;
			cachedInputPinsArray = null;
			cachedInputPinsNetlist = null;
			cachedInputSignalIndices = Array.Empty<int>();
			cachedInputSimPins = Array.Empty<SimPin>();
			needsOrderPass = true;
			netlistFlushed = false;
			System.Threading.Volatile.Write(ref haltRequested, 0);
			SimKeyboardHelper.ClearAsciiQueue();
			modificationQueue?.Clear();
			stopwatch.Restart();
			elapsedSecondsOld = 0;
		}

		struct SimModifyCommand
		{
			public enum ModificationType
			{
				AddSubchip,
				RemoveSubChip,
				AddConnection,
				RemoveConnection,
				AddPin,
				RemovePin
			}

			public ModificationType type;
			public SimChip modifyTarget;
			public ChipDescription chipDesc;
			public ChipLibrary lib;
			public int subChipID;
			public uint[] subChipInternalData;
			public PinAddress sourcePinAddress;
			public PinAddress targetPinAddress;
			public SimPin simPinToAdd;
			public bool pinIsInputPin;
			public int removePinID;
			public int removeSubChipID;
		}
	}
}