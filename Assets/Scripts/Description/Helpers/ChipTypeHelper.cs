using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace DLS.Description
{
	public static class ChipTypeHelper
	{
		const string mulSymbol = "\u00d7";

		static readonly string[] NamesByType = CreateNamesArray();

		static string[] CreateNamesArray()
		{
			ChipType[] values = (ChipType[])Enum.GetValues(typeof(ChipType));
			int maxVal = 0;
			for (int i = 0; i < values.Length; i++)
			{
				int v = (int)values[i];
				if (v > maxVal) maxVal = v;
			}

			string[] arr = new string[maxVal + 1];
			// ---- Basic Chips ----
			arr[(int)ChipType.Nand] = "NAND";
			arr[(int)ChipType.Clock] = "CLOCK";
			arr[(int)ChipType.Pulse] = "PULSE";
			arr[(int)ChipType.TriStateBuffer] = "3-STATE BUFFER";
			arr[(int)ChipType.Rng_8Bit] = "RNG";
			arr[(int)ChipType.Keyboard] = "KEYBOARD";
			arr[(int)ChipType.Halt] = "HALT";
			arr[(int)ChipType.Const_Low] = "GND";
			arr[(int)ChipType.Const_High] = "VCC";
			// ---- Memory ----
			arr[(int)ChipType.dev_Ram_8Bit] = "dev.RAM-8";
			arr[(int)ChipType.Rom_256x16] = $"ROM 256{mulSymbol}16";
			arr[(int)ChipType.Rom_4Kx8] = $"ROM 4K{mulSymbol}8";
			arr[(int)ChipType.Rom_64Kx8] = $"ROM 64K{mulSymbol}8";
			arr[(int)ChipType.Ram_256x8] = $"RAM 256{mulSymbol}8";
			arr[(int)ChipType.Ram_4Kx8] = $"RAM 4K{mulSymbol}8";
			arr[(int)ChipType.Ram_128Kx8] = $"RAM 128K{mulSymbol}8";
			arr[(int)ChipType.Ram_1Mx8] = $"RAM 1M{mulSymbol}8";
			// ---- Split / Merge ----
			arr[(int)ChipType.Split_4To1Bit] = "4-1BIT";
			arr[(int)ChipType.Split_8To1Bit] = "8-1BIT";
			arr[(int)ChipType.Split_8To4Bit] = "8-4BIT";
			arr[(int)ChipType.Merge_4To8Bit] = "4-8BIT";
			arr[(int)ChipType.Merge_1To8Bit] = "1-8BIT";
			arr[(int)ChipType.Merge_1To4Bit] = "1-4BIT";
			// ---- Displays -----
			arr[(int)ChipType.DisplayRGB] = "RGB DISPLAY";
			arr[(int)ChipType.DisplayRGB_64x64] = $"RGB 64{mulSymbol}64";
			arr[(int)ChipType.DisplayDot] = "DOT DISPLAY";
			arr[(int)ChipType.DisplayDot_128x64] = $"DOT 128{mulSymbol}64";
			arr[(int)ChipType.SevenSegmentDisplay] = "7-SEGMENT";
			arr[(int)ChipType.DisplayLED] = "LED";
			arr[(int)ChipType.Buzzer] = "BUZZER";
			// ---- Inputs/Outputs ----
			arr[(int)ChipType.In_1Bit] = "IN-1";
			arr[(int)ChipType.In_4Bit] = "IN-4";
			arr[(int)ChipType.In_8Bit] = "IN-8";
			arr[(int)ChipType.Out_1Bit] = "OUT-1";
			arr[(int)ChipType.Out_4Bit] = "OUT-4";
			arr[(int)ChipType.Out_8Bit] = "OUT-8";
			arr[(int)ChipType.Key] = "KEY";
			// ---- Buses ----
			arr[(int)ChipType.Bus_1Bit] = "BUS-1";
			arr[(int)ChipType.Bus_4Bit] = "BUS-4";
			arr[(int)ChipType.Bus_8Bit] = "BUS-8";
			arr[(int)ChipType.BusTerminus_1Bit] = "BUS-TERMINUS-1";
			arr[(int)ChipType.BusTerminus_4Bit] = "BUS-TERMINUS-4";
			arr[(int)ChipType.BusTerminus_8Bit] = "BUS-TERMINUS-8";
			// ---- Variable-width pins / split / merge / bus (instance names come from the chip description) ----
			arr[(int)ChipType.In_VarBit] = "IN";
			arr[(int)ChipType.Out_VarBit] = "OUT";
			arr[(int)ChipType.Split_Var] = "SPLIT";
			arr[(int)ChipType.Merge_Var] = "MERGE";
			arr[(int)ChipType.Bus_VarBit] = "BUS";
			arr[(int)ChipType.BusTerminus_VarBit] = "BUS-TERMINUS";
			// ---- Community-Edit input / memory / instrumentation chips ----
			arr[(int)ChipType.Button] = "BUTTON";
			arr[(int)ChipType.Toggle] = "DIP SWITCH";
			arr[(int)ChipType.Const_8Bit] = "CONSTANT";
			arr[(int)ChipType.EEPROM_256x16] = $"EEPROM 256{mulSymbol}16";
			arr[(int)ChipType.Detector] = "DETECTOR";
			arr[(int)ChipType.SPS] = "SPS";
			arr[(int)ChipType.RTC] = "RTC";
			arr[(int)ChipType.DisplayRGBTouch] = "RGB TOUCH 64×64";
			return arr;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static string GetName(ChipType type)
		{
			uint idx = (uint)type;
			if (idx < (uint)NamesByType.Length)
			{
				string name = NamesByType[idx];
				if (name != null) return name;
			}

			throw new KeyNotFoundException("No name found for chip type: " + type);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsBusType(ChipType type) => IsBusOriginType(type) || IsBusTerminusType(type);
		// Community-Edit port: chip types drawn as clickable displays
		public static bool IsClickableDisplayType(ChipType type) => type is ChipType.Button or ChipType.Toggle or ChipType.DisplayRGBTouch;


		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsBusOriginType(ChipType type) => type is ChipType.Bus_1Bit or ChipType.Bus_4Bit or ChipType.Bus_8Bit or ChipType.Bus_VarBit;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsBusTerminusType(ChipType type) => type is ChipType.BusTerminus_1Bit or ChipType.BusTerminus_4Bit or ChipType.BusTerminus_8Bit or ChipType.BusTerminus_VarBit;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsRomType(ChipType type) => type is ChipType.Rom_256x16 or ChipType.Rom_4Kx8 or ChipType.Rom_64Kx8;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsByteRomType(ChipType type) => type is ChipType.Rom_4Kx8 or ChipType.Rom_64Kx8;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int GetByteRomSize(ChipType type)
		{
			return type switch
			{
				ChipType.Rom_4Kx8 => 4096,
				ChipType.Rom_64Kx8 => 65536,
				_ => 0
			};
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsRamType(ChipType type) => type is ChipType.Ram_256x8 or ChipType.Ram_4Kx8 or ChipType.Ram_128Kx8 or ChipType.Ram_1Mx8;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int GetRamByteCount(ChipType type)
		{
			return type switch
			{
				ChipType.Ram_256x8 => 256,
				ChipType.Ram_4Kx8 => 4096,
				ChipType.Ram_128Kx8 => 131072,
				ChipType.Ram_1Mx8 => 1048576,
				ChipType.dev_Ram_8Bit => 256,
				_ => 0
			};
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int GetByteMemorySize(ChipType type)
		{
			int ram = GetRamByteCount(type);
			return ram > 0 ? ram : GetByteRomSize(type);
		}

		public static ChipType GetCorrespondingBusTerminusType(ChipType type)
		{
			return type switch
			{
				ChipType.Bus_1Bit => ChipType.BusTerminus_1Bit,
				ChipType.Bus_4Bit => ChipType.BusTerminus_4Bit,
				ChipType.Bus_8Bit => ChipType.BusTerminus_8Bit,
				ChipType.Bus_VarBit => ChipType.BusTerminus_VarBit,
				_ => throw new Exception("No corresponding bus terminus found for type: " + type)
			};
		}

		public static ChipType GetPinType(bool isInput, PinBitCount numBits)
		{
			if (isInput)
			{
				return numBits switch
				{
					PinBitCount.Bit1 => ChipType.In_1Bit,
					PinBitCount.Bit4 => ChipType.In_4Bit,
					PinBitCount.Bit8 => ChipType.In_8Bit,
					_ => ChipType.In_VarBit
				};
			}

			return numBits switch
			{
				PinBitCount.Bit1 => ChipType.Out_1Bit,
				PinBitCount.Bit4 => ChipType.Out_4Bit,
				PinBitCount.Bit8 => ChipType.Out_8Bit,
				_ => ChipType.Out_VarBit
			};
		}

		public static (bool isInput, bool isOutput, PinBitCount numBits) IsInputOrOutputPin(ChipType type)
		{
			return type switch
			{
				ChipType.In_1Bit => (true, false, PinBitCount.Bit1),
				ChipType.Out_1Bit => (false, true, PinBitCount.Bit1),
				ChipType.In_4Bit => (true, false, PinBitCount.Bit4),
				ChipType.Out_4Bit => (false, true, PinBitCount.Bit4),
				ChipType.In_8Bit => (true, false, PinBitCount.Bit8),
				ChipType.Out_8Bit => (false, true, PinBitCount.Bit8),
				// Variable-width: exact width is carried by the chip's pin description
				ChipType.In_VarBit => (true, false, PinBitCount.Bit1),
				ChipType.Out_VarBit => (false, true, PinBitCount.Bit1),
				_ => (false, false, PinBitCount.Bit1)
			};
		}

		// ---- Variable-width instance names (stored in the chip description; distinct per width) ----

		public static string VarPinName(bool isInput, int width) => $"{(isInput ? "IN" : "OUT")}-{width}";

		public static string VarSplitName(int big, int small) => $"{big}-{small}BIT";

		public static string VarMergeName(int small, int big) => $"{small}-{big}BIT";

		public static string VarBusName(int width) => $"BUS-{width}";

		public static string VarBusTerminusName(int width) => $"BUS-TERMINUS-{width}";
	}
}