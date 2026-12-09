	using System;
	using System.Collections.Generic;
	using DLS.Description;
	using UnityEngine;
	using static DLS.Graphics.DrawSettings;

	namespace DLS.Game
	{
		public static class BuiltinChipCreator
		{
			static readonly Color ChipCol_SplitMerge = new(0.1f, 0.1f, 0.1f); //new(0.8f, 0.8f, 0.8f);

			// Community-Edit port (AllBlack): projects whose name contains "ahic" render all builtins black
			static bool AllBlack;
			static Color AllBlackColor = Color.black;

			// Variable-width pins: widths above the fixed 1/4/8 set (Community-Edit port). Hard cap of 32 bits
			// (the compiled-netlist stores wires as two packed 16+16 uint words).
			public const int MinVarBitWidth = 9;
			public const int MaxVarBitWidth = 32;

			public static bool IsValidVarBitWidth(int width) => width >= MinVarBitWidth && width <= MaxVarBitWidth;

			public static ChipDescription[] CreateAllBuiltinChipDescriptions(ProjectDescription description)
			{
				AllBlack = description.ProjectName.Contains("ahic"); // Community-Edit port (AllBlack)
				List<ChipDescription> all = new()
				{
					// ---- I/O Pins ----
					CreateInputOrOutputPin(ChipType.In_1Bit),
					CreateInputOrOutputPin(ChipType.Out_1Bit),
					CreateInputOrOutputPin(ChipType.In_4Bit),
					CreateInputOrOutputPin(ChipType.Out_4Bit),
					CreateInputOrOutputPin(ChipType.In_8Bit),
					CreateInputOrOutputPin(ChipType.Out_8Bit),
					CreateInputKeyChip(),
					CreateKeyboard(),
					// ---- Basic Chips ----
					CreateNand(),
					CreateTristateBuffer(),
					CreateClock(),
					CreatePulse(),
					CreateInputButtonChip(),
					CreateInputToggleChip(),
					CreateConstant_8(),
					CreateDetector(),
					CreateSPSChip(),
					CreateRTC(),
					CreateRng_8Bit(),
					CreateHalt(),
					CreateConst_Low(),
					CreateConst_High(),
					// ---- Memory ----
					dev_CreateRAM_8(),
					CreateROM_8(),
					CreateROM_4Kx8(),
					CreateROM_64Kx8(),
					CreateEEPROM_8(),
					CreateRAM_256x8(),
					CreateRAM_4Kx8(),
					CreateRAM_128Kx8(),
					CreateRAM_1Mx8(),
				// ---- Merge / Split ----
				CreateBitConversionChip(ChipType.Split_4To1Bit, PinBitCount.Bit4, PinBitCount.Bit1, 1, 4),
				CreateBitConversionChip(ChipType.Split_8To4Bit, PinBitCount.Bit8, PinBitCount.Bit4, 1, 2),
				CreateBitConversionChip(ChipType.Split_8To1Bit, PinBitCount.Bit8, PinBitCount.Bit1, 1, 8),

				CreateBitConversionChip(ChipType.Merge_1To8Bit, PinBitCount.Bit1, PinBitCount.Bit8, 8, 1),
				CreateBitConversionChip(ChipType.Merge_1To4Bit, PinBitCount.Bit1, PinBitCount.Bit4, 4, 1),
				CreateBitConversionChip(ChipType.Merge_4To8Bit, PinBitCount.Bit4, PinBitCount.Bit8, 2, 1),
				// ---- Displays ----
				CreateDisplay7Seg(),
				CreateDisplayRGB(),
				CreateDisplayRGBTouch(),
				CreateDisplayRGB_64x64(),
				CreateDisplayDot(),
				CreateDisplayDot_128x64(),
				CreateDisplayLED(),
				// ---- Bus ----
				CreateBus(PinBitCount.Bit1),
				CreateBusTerminus(PinBitCount.Bit1),
				CreateBus(PinBitCount.Bit4),
				CreateBusTerminus(PinBitCount.Bit4),
				CreateBus(PinBitCount.Bit8),
				CreateBusTerminus(PinBitCount.Bit8),
				// ---- Audio ----
				CreateBuzzer()
			};

			// ---- Variable-width pins / split / merge / bus (16/32 default + any player-created widths) ----
			all.AddRange(CreateVarBuiltins(description));

			return all.ToArray();
		}

		// ---- Variable-width builtins (Community-Edit port) ----
		// Instance names live in the chip description (e.g. "IN-16", "BUS-32", "16-8BIT") since one ChipType
		// covers every width. All survive round-trips through the save system because they are built fresh
		// from the project description on every load (custom widths are persisted in CustomPinBitCounts /
		// SplitMergePairs).

		public static ChipDescription[] CreateVarBuiltins(ProjectDescription description)
		{
			List<int> widths = new() { 16, 32 };
			if (description.CustomPinBitCounts != null)
			{
				for (int i = 0; i < description.CustomPinBitCounts.Count; i++)
				{
					int w = description.CustomPinBitCounts[i];
					if (IsValidVarBitWidth(w) && !widths.Contains(w)) widths.Add(w);
				}
			}

			List<(int big, int small)> pairs = new() { (16, 8), (32, 16) };
			if (description.SplitMergePairs != null)
			{
				for (int i = 0; i < description.SplitMergePairs.Count; i++)
				{
					(int big, int small) p = (description.SplitMergePairs[i].Big, description.SplitMergePairs[i].Small);
					if (IsValidVarBitWidth(p.big) && p.small >= 1 && p.big > p.small && p.big % p.small == 0 && !pairs.Contains(p))
						pairs.Add(p);
				}
			}

			List<ChipDescription> list = new();
			for (int i = 0; i < widths.Count; i++)
			{
				list.Add(CreateVarInOutPin(ChipType.In_VarBit, widths[i]));
				list.Add(CreateVarInOutPin(ChipType.Out_VarBit, widths[i]));
			}
			for (int i = 0; i < pairs.Count; i++)
			{
				list.Add(CreateVarSplit(pairs[i].big, pairs[i].small));
				list.Add(CreateVarMerge(pairs[i].small, pairs[i].big));
			}
			for (int i = 0; i < widths.Count; i++)
			{
				list.Add(CreateVarBus(widths[i]));
				list.Add(CreateVarBusTerminus(widths[i]));
			}
			return list.ToArray();
		}

		// Width of a variable-width pin/bus chip (from its wide pin description); 0 for fixed-width types
		public static int GetVarBitWidth(ChipDescription desc)
		{
			if (desc.ChipType == ChipType.In_VarBit) return (int)desc.InputPins[0].BitCount;
			if (desc.ChipType == ChipType.Out_VarBit) return (int)desc.OutputPins[0].BitCount;
			if (desc.ChipType == ChipType.Bus_VarBit) return (int)desc.OutputPins[0].BitCount;
			if (desc.ChipType == ChipType.BusTerminus_VarBit) return (int)desc.InputPins[0].BitCount;
			return 0;
		}

		public static ChipDescription CreateVarInOutPin(ChipType type, int width)
		{
			bool isInput = type == ChipType.In_VarBit;
			PinDescription[] pin = { CreateVarPinDescription(ChipTypeHelper.VarPinName(isInput, width), 0, width) };

			PinDescription[] inputs = isInput ? pin : null;
			PinDescription[] outputs = isInput ? null : pin;

			return CreateBuiltinChipDescription(type, Vector2.zero, Color.clear, inputs, outputs, null, NameDisplayLocation.Centre, ChipTypeHelper.VarPinName(isInput, width));
		}

		public static ChipDescription CreateVarSplit(int big, int small)
		{
			int numOut = big / small;
			PinDescription[] inputPins = { CreateVarPinDescription("IN", 0, big) };
			PinDescription[] outputPins = new PinDescription[numOut];
			for (int i = 0; i < numOut; i++)
			{
				outputPins[i] = CreateVarPinDescription(GetPinName(i, numOut, false), 1 + i, small);
			}

			float height = SubChipInstance.MinChipHeightForPins(inputPins, outputPins);
			Vector2 size = new(GridSize * 9, height);
			return CreateBuiltinChipDescription(ChipType.Split_Var, size, GetColor(ChipCol_SplitMerge), inputPins, outputPins, null, NameDisplayLocation.Centre, ChipTypeHelper.VarSplitName(big, small));
		}

		public static ChipDescription CreateVarMerge(int small, int big)
		{
			int numIn = big / small;
			PinDescription[] inputPins = new PinDescription[numIn];
			for (int i = 0; i < numIn; i++)
			{
				inputPins[i] = CreateVarPinDescription(GetPinName(i, numIn, true), i, small);
			}
			PinDescription[] outputPins = { CreateVarPinDescription("OUT", numIn, big) };

			float height = SubChipInstance.MinChipHeightForPins(inputPins, outputPins);
			Vector2 size = new(GridSize * 9, height);
			return CreateBuiltinChipDescription(ChipType.Merge_Var, size, GetColor(ChipCol_SplitMerge), inputPins, outputPins, null, NameDisplayLocation.Centre, ChipTypeHelper.VarMergeName(small, big));
		}

		public static ChipDescription CreateVarBus(int width)
		{
			string name = ChipTypeHelper.VarBusName(width);
			PinDescription[] inputs = { CreateVarPinDescription(name + " (Hidden)", 0, width) };
			PinDescription[] outputs = { CreateVarPinDescription(name, 1, width) };
			Color col = GetColor(new(0.1f, 0.1f, 0.1f));

			return CreateBuiltinChipDescription(ChipType.Bus_VarBit, BusChipSize(width), col, inputs, outputs, null, NameDisplayLocation.Hidden, name);
		}

		public static ChipDescription CreateVarBusTerminus(int width)
		{
			PinDescription[] inputs = { CreateVarPinDescription(ChipTypeHelper.VarBusName(width), 0, width) };
			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			return CreateBuiltinChipDescription(ChipType.BusTerminus_VarBit, BusChipSize(width), col, inputs, null, null, NameDisplayLocation.Hidden, ChipTypeHelper.VarBusTerminusName(width));
		}

		static ChipDescription CreateNand()
		{
			Color col = GetColor(new(0.73f, 0.26f, 0.26f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 8), GridSize * 4);

			PinDescription[] inputPins = { CreatePinDescription("IN B", 0), CreatePinDescription("IN A", 1) };
			PinDescription[] outputPins = { CreatePinDescription("OUT", 2) };

			return CreateBuiltinChipDescription(ChipType.Nand, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateBuzzer()
		{
			Color col = GetColor(new(0, 0, 0));

			PinDescription[] inputPins =
			{
				CreatePinDescription("PITCH", 1, PinBitCount.Bit8),
				CreatePinDescription("VOLUME", 0, PinBitCount.Bit4),
			};

			float height = SubChipInstance.MinChipHeightForPins(inputPins, null);
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 9), height);

			return CreateBuiltinChipDescription(ChipType.Buzzer, size, col, inputPins, null, null);
		}

		static ChipDescription dev_CreateRAM_8()
		{
			Color col = GetColor(new(0.85f, 0.45f, 0.3f));

			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDRESS", 0, PinBitCount.Bit8),
				CreatePinDescription("DATA", 1, PinBitCount.Bit8),
				CreatePinDescription("WRITE", 2),
				CreatePinDescription("RESET", 3),
				CreatePinDescription("CLOCK", 4)
			};
			PinDescription[] outputPins = { CreatePinDescription("OUT", 5, PinBitCount.Bit8) };
			Vector2 size = new(GridSize * 10, SubChipInstance.MinChipHeightForPins(inputPins, outputPins));

			return CreateBuiltinChipDescription(ChipType.dev_Ram_8Bit, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateROM_8()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDRESS", 0, PinBitCount.Bit8)
			};
			PinDescription[] outputPins =
			{
				CreatePinDescription("OUT B", 1, PinBitCount.Bit8),
				CreatePinDescription("OUT A", 2, PinBitCount.Bit8)
			};

			Color col = GetColor(new(0.25f, 0.35f, 0.5f));
			Vector2 size = new(GridSize * 12, SubChipInstance.MinChipHeightForPins(inputPins, outputPins));

			return CreateBuiltinChipDescription(ChipType.Rom_256x16, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateROM_4Kx8()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDR HI", 0, PinBitCount.Bit4),
				CreatePinDescription("ADDR LO", 1, PinBitCount.Bit8)
			};
			PinDescription[] outputPins =
			{
				CreatePinDescription("OUT", 2, PinBitCount.Bit8)
			};

			Color col = GetColor(new(0.21f, 0.30f, 0.45f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 12), SubChipInstance.MinChipHeightForPins(inputPins, outputPins));
			return CreateBuiltinChipDescription(ChipType.Rom_4Kx8, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateROM_64Kx8()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDR HI", 0, PinBitCount.Bit8),
				CreatePinDescription("ADDR LO", 1, PinBitCount.Bit8)
			};
			PinDescription[] outputPins =
			{
				CreatePinDescription("OUT", 2, PinBitCount.Bit8)
			};

			Color col = GetColor(new(0.17f, 0.25f, 0.40f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 12), SubChipInstance.MinChipHeightForPins(inputPins, outputPins));
			return CreateBuiltinChipDescription(ChipType.Rom_64Kx8, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateRAM_256x8()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDRESS", 0, PinBitCount.Bit8),
				CreatePinDescription("DATA", 1, PinBitCount.Bit8),
				CreatePinDescription("WRITE", 2),
				CreatePinDescription("RESET", 3),
				CreatePinDescription("CLOCK", 4)
			};
			PinDescription[] outputPins = { CreatePinDescription("OUT", 5, PinBitCount.Bit8) };

			Color col = GetColor(new(0.22f, 0.45f, 0.39f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 12), SubChipInstance.MinChipHeightForPins(inputPins, outputPins));
			return CreateBuiltinChipDescription(ChipType.Ram_256x8, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateRAM_4Kx8()
		{
			// 12-bit address: ADDR HI [11:8] (4-bit) + ADDR LO [7:0] (8-bit) = 4,096 bytes
			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDR HI", 0, PinBitCount.Bit4),
				CreatePinDescription("ADDR LO", 1, PinBitCount.Bit8),
				CreatePinDescription("DATA", 2, PinBitCount.Bit8),
				CreatePinDescription("WRITE", 3),
				CreatePinDescription("RESET", 4),
				CreatePinDescription("CLOCK", 5)
			};
			PinDescription[] outputPins = { CreatePinDescription("OUT", 6, PinBitCount.Bit8) };

			Color col = GetColor(new(0.20f, 0.41f, 0.36f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 12), SubChipInstance.MinChipHeightForPins(inputPins, outputPins));
			return CreateBuiltinChipDescription(ChipType.Ram_4Kx8, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateRAM_128Kx8()
		{
			// 17-bit address: ADDR HI [16] (1-bit) + ADDR MID [15:8] (8-bit) + ADDR LO [7:0] (8-bit) = 131,072 bytes
			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDR HI", 0, PinBitCount.Bit1),
				CreatePinDescription("ADDR MID", 1, PinBitCount.Bit8),
				CreatePinDescription("ADDR LO", 2, PinBitCount.Bit8),
				CreatePinDescription("DATA", 3, PinBitCount.Bit8),
				CreatePinDescription("WRITE", 4),
				CreatePinDescription("RESET", 5),
				CreatePinDescription("CLOCK", 6)
			};
			PinDescription[] outputPins = { CreatePinDescription("OUT", 7, PinBitCount.Bit8) };

			Color col = GetColor(new(0.18f, 0.37f, 0.33f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 13), SubChipInstance.MinChipHeightForPins(inputPins, outputPins));
			return CreateBuiltinChipDescription(ChipType.Ram_128Kx8, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateRAM_1Mx8()
		{
			// 20-bit address: ADDR HI [19:16] (4-bit) + ADDR MID [15:8] (8-bit) + ADDR LO [7:0] (8-bit) = 1,048,576 bytes
			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDR HI", 0, PinBitCount.Bit4),
				CreatePinDescription("ADDR MID", 1, PinBitCount.Bit8),
				CreatePinDescription("ADDR LO", 2, PinBitCount.Bit8),
				CreatePinDescription("DATA", 3, PinBitCount.Bit8),
				CreatePinDescription("WRITE", 4),
				CreatePinDescription("RESET", 5),
				CreatePinDescription("CLOCK", 6)
			};
			PinDescription[] outputPins = { CreatePinDescription("OUT", 7, PinBitCount.Bit8) };

			Color col = GetColor(new(0.16f, 0.33f, 0.30f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 13), SubChipInstance.MinChipHeightForPins(inputPins, outputPins));
			return CreateBuiltinChipDescription(ChipType.Ram_1Mx8, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateInputKeyChip()
		{
			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			Vector2 size = new Vector2(GridSize, GridSize) * 3;

			PinDescription[] outputPins = { CreatePinDescription("OUT", 0) };

			return CreateBuiltinChipDescription(ChipType.Key, size, col, null, outputPins, null, NameDisplayLocation.Hidden);
		}

		static ChipDescription CreateKeyboard()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("NEXT", 0),
				CreatePinDescription("CLEAR", 1),
				CreatePinDescription("CLOCK", 2)
			};
			PinDescription[] outputPins =
			{
				CreatePinDescription("KEY", 3, PinBitCount.Bit8),
				CreatePinDescription("READY", 4)
			};

			Color col = GetColor(new(0.18f, 0.20f, 0.26f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 11), SubChipInstance.MinChipHeightForPins(inputPins, outputPins));
			return CreateBuiltinChipDescription(ChipType.Keyboard, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateRng_8Bit()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("CLOCK", 0)
			};
			PinDescription[] outputPins =
			{
				CreatePinDescription("OUT", 1, PinBitCount.Bit8)
			};

			Color col = GetColor(new(0.32f, 0.22f, 0.40f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 7), GridSize * 4);
			return CreateBuiltinChipDescription(ChipType.Rng_8Bit, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateHalt()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("HALT", 0)
			};

			Color col = GetColor(new(0.56f, 0.29f, 0.12f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 7), GridSize * 3);
			return CreateBuiltinChipDescription(ChipType.Halt, size, col, inputPins, null);
		}

		static ChipDescription CreateConst_Low()
		{
			PinDescription[] outputPins =
			{
				CreatePinDescription("0", 0)
			};

			Color col = GetColor(new(0.16f, 0.18f, 0.21f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 6), GridSize * 3);
			return CreateBuiltinChipDescription(ChipType.Const_Low, size, col, null, outputPins);
		}

		static ChipDescription CreateConst_High()
		{
			PinDescription[] outputPins =
			{
				CreatePinDescription("1", 0)
			};

			Color col = GetColor(new(0.56f, 0.20f, 0.20f));
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 6), GridSize * 3);
			return CreateBuiltinChipDescription(ChipType.Const_High, size, col, null, outputPins);
		}



		// ---- Community-Edit port: interactive / measurement chips ----

		static ChipDescription CreateInputButtonChip()
		{
			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			Vector2 size = new Vector2(GridSize, GridSize) * 3;
			float displayWidth = size.x - GridSize * 0.5f;

			PinDescription[] outputPins = { CreatePinDescription("OUT", 0) };
			DisplayDescription[] displays =
			{
				new()
				{
					Position = Vector2.zero,
					Scale = displayWidth,
					SubChipID = -1
				}
			};

			return CreateBuiltinChipDescription(ChipType.Button, size, col, null, outputPins, displays, NameDisplayLocation.Hidden);
		}

		static ChipDescription CreateInputToggleChip()
		{
			Color col = GetColor(new(70f / 255f, 130f / 255f, 180f / 255f));
			Vector2 size = new Vector2(1.5f, 3f) * GridSize;
			float displayWidth = size.x - GridSize * 0.5f;

			PinDescription[] outputPins = { CreatePinDescription("OUT", 0) };
			DisplayDescription[] displays =
			{
				new()
				{
					Position = Vector2.zero,
					Scale = displayWidth,
					SubChipID = -1
				}
			};

			return CreateBuiltinChipDescription(ChipType.Toggle, size, col, null, outputPins, displays, NameDisplayLocation.Hidden);
		}

		static ChipDescription CreateConstant_8()
		{
			PinDescription[] outputPins =
			{
				CreatePinDescription("VALUE OUT", 0, PinBitCount.Bit8)
			};

			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			// Community-Edit polish: widen the chip so the "CONSTANT" name label fits inside its bounds
			Vector2 size = new(GridSize * 10, GridSize * 6);

			return CreateBuiltinChipDescription(ChipType.Const_8Bit, size, col, null, outputPins);
		}

		static ChipDescription CreateEEPROM_8()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDRESS", 0, PinBitCount.Bit8),
				CreatePinDescription("DATA B", 1, PinBitCount.Bit8),
				CreatePinDescription("DATA A", 2, PinBitCount.Bit8),
				CreatePinDescription("WRITE", 3, PinBitCount.Bit1),
				CreatePinDescription("CLOCK", 4, PinBitCount.Bit1)
			};
			PinDescription[] outputPins =
			{
				CreatePinDescription("OUT B", 5, PinBitCount.Bit8),
				CreatePinDescription("OUT A", 6, PinBitCount.Bit8)
			};

			Color col = GetColor(new(0.25f, 0.35f, 0.5f));
			Vector2 size = new(GridSize * 12, SubChipInstance.MinChipHeightForPins(inputPins, outputPins));

			return CreateBuiltinChipDescription(ChipType.EEPROM_256x16, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateDetector()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("IN", 0, PinBitCount.Bit1)
			};

			PinDescription[] outputPins =
			{
				CreatePinDescription("0", 1, PinBitCount.Bit1),
				CreatePinDescription("1", 2, PinBitCount.Bit1),
				CreatePinDescription("Z", 3, PinBitCount.Bit1)
			};

			Color col = GetColor(new(0.1f, 0.1f, 0.3f));
			Vector2 size = new(GridSize * 12, SubChipInstance.MinChipHeightForPins(inputPins, outputPins));

			return CreateBuiltinChipDescription(ChipType.Detector, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateSPSChip()
		{
			Color col = GetColor(new(0.4f, 0.3f, 0.3f));

			PinDescription[] outputPins =
			{
				CreatePinDescription("SPCT", 3, PinBitCount.Bit16),
				CreatePinDescription("SPS", 2, PinBitCount.Bit16),
				CreatePinDescription("SPCT OVERFLOW", 1, PinBitCount.Bit1),
				CreatePinDescription("SPS OVERFLOW", 0, PinBitCount.Bit1)
			};

			float height = SubChipInstance.MinChipHeightForPins(outputPins, null);
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 9), height);

			return CreateBuiltinChipDescription(ChipType.SPS, size, col, null, outputPins);
		}

		static ChipDescription CreateRTC()
		{
			Color col = GetColor(new(0.4f, 0.4f, 0.4f));

			PinDescription[] outputPins =
			{
				CreatePinDescription("TIME", 0, PinBitCount.Bit32)
			};

			float height = SubChipInstance.MinChipHeightForPins(outputPins, null);
			Vector2 size = new(CalculateGridSnappedWidth(GridSize * 9), height);

			return CreateBuiltinChipDescription(ChipType.RTC, size, col, null, outputPins);
		}

		static ChipDescription CreateTristateBuffer()
		{
			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			Vector2 size = new(CalculateGridSnappedWidth(1.5f), GridSize * 5);

			PinDescription[] inputPins = { CreatePinDescription("IN", 0), CreatePinDescription("ENABLE", 1) };
			PinDescription[] outputPins = { CreatePinDescription("OUT", 2) };

			return CreateBuiltinChipDescription(ChipType.TriStateBuffer, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateClock()
		{
			Vector2 size = new(GridHelper.SnapToGrid(1), GridSize * 3);
			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			PinDescription[] outputPins = { CreatePinDescription("CLK", 0) };

			return CreateBuiltinChipDescription(ChipType.Clock, size, col, null, outputPins);
		}

		static ChipDescription CreatePulse()
		{
			Vector2 size = new(GridHelper.SnapToGrid(1), GridSize * 3);
			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			PinDescription[] inputPins = { CreatePinDescription("IN", 0) };
			PinDescription[] outputPins = { CreatePinDescription("PULSE", 1) };

			return CreateBuiltinChipDescription(ChipType.Pulse, size, col, inputPins, outputPins);
		}

		static ChipDescription CreateBitConversionChip(ChipType chipType, PinBitCount bitCountIn, PinBitCount bitCountOut, int numIn, int numOut)
		{
			PinDescription[] inputPins = new PinDescription[numIn];
			PinDescription[] outputPins = new PinDescription[numOut];

			for (int i = 0; i < numIn; i++)
			{
				string pinName = GetPinName(i, numIn, true);
				inputPins[i] = CreatePinDescription(pinName, i, bitCountIn);
			}

			for (int i = 0; i < numOut; i++)
			{
				string pinName = GetPinName(i, numOut, false);
				outputPins[i] = CreatePinDescription(pinName, numIn + i, bitCountOut);
			}

			float height = SubChipInstance.MinChipHeightForPins(inputPins, outputPins);
			Vector2 size = new(GridSize * 9, height);

			return CreateBuiltinChipDescription(chipType, size, GetColor(ChipCol_SplitMerge), inputPins, outputPins);
		}

		static string GetPinName(int pinIndex, int pinCount, bool isInput)
		{
			string letter = " " + (char)('A' + pinCount - pinIndex - 1);
			if (pinCount == 1) letter = "";
			return (isInput ? "IN" : "OUT") + letter;
		}

		static ChipDescription CreateDisplay7Seg()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("A", 0),
				CreatePinDescription("B", 1),
				CreatePinDescription("C", 2),
				CreatePinDescription("D", 3),
				CreatePinDescription("E", 4),
				CreatePinDescription("F", 5),
				CreatePinDescription("G", 6),
				CreatePinDescription("COL", 7)
			};

			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			float height = SubChipInstance.MinChipHeightForPins(inputPins, null);
			Vector2 size = new(GridSize * 10, height);
			float displayWidth = size.x - GridSize * 2;

			DisplayDescription[] displays =
			{
				new()
				{
					Position = Vector2.zero,
					Scale = displayWidth,
					SubChipID = -1
				}
			};
			return CreateBuiltinChipDescription(ChipType.SevenSegmentDisplay, size, col, inputPins, null, displays, NameDisplayLocation.Hidden);
		}

		static ChipDescription CreateDisplayRGB()
		{
			float height = GridSize * 21;
			float width = height;
			float displayWidth = height - GridSize * 2;

			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			Vector2 size = new(width, height);

			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDRESS", 0, PinBitCount.Bit8),
				CreatePinDescription("RED", 1, PinBitCount.Bit4),
				CreatePinDescription("GREEN", 2, PinBitCount.Bit4),
				CreatePinDescription("BLUE", 3, PinBitCount.Bit4),
				CreatePinDescription("RESET", 4),
				CreatePinDescription("WRITE", 5),
				CreatePinDescription("REFRESH", 6),
				CreatePinDescription("CLOCK", 7)
			};

			PinDescription[] outputPins =
			{
				CreatePinDescription("R OUT", 8, PinBitCount.Bit4),
				CreatePinDescription("G OUT", 9, PinBitCount.Bit4),
				CreatePinDescription("B OUT", 10, PinBitCount.Bit4)
			};

			DisplayDescription[] displays =
			{
				new()
				{
					Position = Vector2.zero,
					Scale = displayWidth,
					SubChipID = -1
				}
			};

			return CreateBuiltinChipDescription(ChipType.DisplayRGB, size, col, inputPins, outputPins, displays, NameDisplayLocation.Hidden);
		}

		static ChipDescription CreateDisplayRGBTouch()
		{
			float height = GridSize * 21;
			float width = height;
			float displayWidth = height - GridSize * 2;

			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			Vector2 size = new(width, height);

			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDRESS", 0, PinBitCount.Bit8),
				CreatePinDescription("RED", 1, PinBitCount.Bit4),
				CreatePinDescription("GREEN", 2, PinBitCount.Bit4),
				CreatePinDescription("BLUE", 3, PinBitCount.Bit4),
				CreatePinDescription("RESET", 4),
				CreatePinDescription("WRITE", 5),
				CreatePinDescription("REFRESH", 6),
				CreatePinDescription("CLOCK", 7)
			};

			PinDescription[] outputPins =
			{
				CreatePinDescription("R OUT", 8, PinBitCount.Bit4),
				CreatePinDescription("G OUT", 9, PinBitCount.Bit4),
				CreatePinDescription("B OUT", 10, PinBitCount.Bit4),
				CreatePinDescription("TOUCH POS", 11, PinBitCount.Bit8),
				CreatePinDescription("TOUCHED", 12)
			};

			DisplayDescription[] displays =
			{
				new()
				{
					Position = Vector2.zero,
					Scale = displayWidth,
					SubChipID = -1
				}
			};

			return CreateBuiltinChipDescription(ChipType.DisplayRGBTouch, size, col, inputPins, outputPins, displays, NameDisplayLocation.Hidden);
		}

		static ChipDescription CreateDisplayDot()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("ADDRESS", 0, PinBitCount.Bit8),
				CreatePinDescription("PIXEL IN", 1),
				CreatePinDescription("RESET", 2),
				CreatePinDescription("WRITE", 3),
				CreatePinDescription("REFRESH", 4),
				CreatePinDescription("CLOCK", 5)
			};

			PinDescription[] outputPins =
			{
				CreatePinDescription("PIXEL OUT", 6)
			};

			float height = SubChipInstance.MinChipHeightForPins(inputPins, null);
			float width = height;
			float displayWidth = height - GridSize * 2;

			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			Vector2 size = new(width, height);


			DisplayDescription[] displays =
			{
				new()
				{
					Position = Vector2.zero,
					Scale = displayWidth,
					SubChipID = -1
				}
			};

			return CreateBuiltinChipDescription(ChipType.DisplayDot, size, col, inputPins, outputPins, displays, NameDisplayLocation.Hidden);
		}

		static ChipDescription CreateDisplayRGB_64x64()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("X", 0, PinBitCount.Bit8),
				CreatePinDescription("Y", 1, PinBitCount.Bit8),
				CreatePinDescription("RED", 2, PinBitCount.Bit4),
				CreatePinDescription("GREEN", 3, PinBitCount.Bit4),
				CreatePinDescription("BLUE", 4, PinBitCount.Bit4),
				CreatePinDescription("RESET", 5),
				CreatePinDescription("WRITE", 6),
				CreatePinDescription("REFRESH", 7),
				CreatePinDescription("CLOCK", 8)
			};

			PinDescription[] outputPins =
			{
				CreatePinDescription("R OUT", 9, PinBitCount.Bit4),
				CreatePinDescription("G OUT", 10, PinBitCount.Bit4),
				CreatePinDescription("B OUT", 11, PinBitCount.Bit4)
			};

			float minH = SubChipInstance.MinChipHeightForPins(inputPins, outputPins);
			float height = Mathf.Max(minH, GridSize * 30);
			float width = height;
			float displayWidth = height - GridSize * 2;

			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			Vector2 size = new(width, height);

			DisplayDescription[] displays =
			{
				new()
				{
					Position = Vector2.zero,
					Scale = displayWidth,
					SubChipID = -1
				}
			};

			return CreateBuiltinChipDescription(ChipType.DisplayRGB_64x64, size, col, inputPins, outputPins, displays, NameDisplayLocation.Hidden);
		}

		static ChipDescription CreateDisplayDot_128x64()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("X", 0, PinBitCount.Bit8),
				CreatePinDescription("Y", 1, PinBitCount.Bit8),
				CreatePinDescription("PIXEL IN", 2),
				CreatePinDescription("RESET", 3),
				CreatePinDescription("WRITE", 4),
				CreatePinDescription("REFRESH", 5),
				CreatePinDescription("CLOCK", 6)
			};

			PinDescription[] outputPins =
			{
				CreatePinDescription("PIXEL OUT", 7)
			};

			float minH = SubChipInstance.MinChipHeightForPins(inputPins, outputPins);
			float height = Mathf.Max(minH, GridSize * 22);
			float displayHeight = height - GridSize * 2;
			float displayWidth = displayHeight * 2f; // 128 x 64 (2:1 aspect ratio)
			float width = displayWidth + GridSize * 2;

			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			Vector2 size = new(width, height);

			DisplayDescription[] displays =
			{
				new()
				{
					Position = Vector2.zero,
					Scale = displayWidth,
					SubChipID = -1
				}
			};

			return CreateBuiltinChipDescription(ChipType.DisplayDot_128x64, size, col, inputPins, outputPins, displays, NameDisplayLocation.Hidden);
		}

		// (Not a chip, but convenient to treat it as one)
		public static ChipDescription CreateInputOrOutputPin(ChipType type)
		{
			(bool isInput, bool isOutput, PinBitCount numBits) = ChipTypeHelper.IsInputOrOutputPin(type);
			string name = isInput ? "IN" : "OUT";
			PinDescription[] pin = { CreatePinDescription(name, 0, numBits) };

			PinDescription[] inputs = isInput ? pin : null;
			PinDescription[] outputs = isOutput ? pin : null;

			return CreateBuiltinChipDescription(type, Vector2.zero, Color.clear, inputs, outputs);
		}

		static Vector2 BusChipSize(int width)
		{
			return width switch
			{
				1 => new Vector2(GridSize * 2, GridSize * 2),
				4 => new Vector2(GridSize * 2, GridSize * 3),
				8 => new Vector2(GridSize * 2, GridSize * 4),
				_ => new Vector2(GridSize * 2, GridSize * 5) // variable-width buses
			};
		}

		static ChipDescription CreateBus(PinBitCount bitCount)
		{
			ChipType type = bitCount switch
			{
				PinBitCount.Bit1 => ChipType.Bus_1Bit,
				PinBitCount.Bit4 => ChipType.Bus_4Bit,
				PinBitCount.Bit8 => ChipType.Bus_8Bit,
				_ => throw new Exception("Bus bit count not implemented")
			};

			string name = ChipTypeHelper.GetName(type);

			PinDescription[] inputs = { CreatePinDescription(name + " (Hidden)", 0, bitCount) };
			PinDescription[] outputs = { CreatePinDescription(name, 1, bitCount) };

			Color col = GetColor(new(0.1f, 0.1f, 0.1f));

			return CreateBuiltinChipDescription(type, BusChipSize((int)bitCount), col, inputs, outputs, null, NameDisplayLocation.Hidden);
		}

		static ChipDescription CreateDisplayLED()
		{
			PinDescription[] inputPins =
			{
				CreatePinDescription("IN", 0)
			};

			float height = SubChipInstance.MinChipHeightForPins(inputPins, null);
			float width = height;
			float displayWidth = height - GridSize * 0.5f;

			Color col = GetColor(new(0.1f, 0.1f, 0.1f));
			Vector2 size = new(width, height);


			DisplayDescription[] displays =
			{
				new()
				{
					Position = Vector2.zero,
					Scale = displayWidth,
					SubChipID = -1
				}
			};

			return CreateBuiltinChipDescription(ChipType.DisplayLED, size, col, inputPins, null, displays, NameDisplayLocation.Hidden);
		}


		static ChipDescription CreateBusTerminus(PinBitCount bitCount)
		{
			ChipType type = bitCount switch
			{
				PinBitCount.Bit1 => ChipType.BusTerminus_1Bit,
				PinBitCount.Bit4 => ChipType.BusTerminus_4Bit,
				PinBitCount.Bit8 => ChipType.BusTerminus_8Bit,
				_ => throw new Exception("Bus bit count not implemented")
			};

			ChipDescription busOrigin = CreateBus(bitCount);
			PinDescription[] inputs = { CreatePinDescription(busOrigin.Name, 0, bitCount) };

			return CreateBuiltinChipDescription(type, BusChipSize((int)bitCount), busOrigin.Colour, inputs, null, null, NameDisplayLocation.Hidden);
		}


		static ChipDescription CreateBuiltinChipDescription(ChipType type, Vector2 size, Color col, PinDescription[] inputs, PinDescription[] outputs, DisplayDescription[] displays = null, NameDisplayLocation nameLoc = NameDisplayLocation.Centre, string nameOverride = null)
		{
			string name = nameOverride ?? ChipTypeHelper.GetName(type);
			ValidatePinIDs(inputs, outputs, name);

			return new ChipDescription
			{
				Name = name,
				NameLocation = nameLoc,
				Colour = col,
				Size = new Vector2(size.x, size.y),
				InputPins = inputs ?? Array.Empty<PinDescription>(),
				OutputPins = outputs ?? Array.Empty<PinDescription>(),
				SubChips = Array.Empty<SubChipDescription>(),
				Wires = Array.Empty<WireDescription>(),
				Displays = displays,
				ChipType = type
			};
		}

		static PinDescription CreatePinDescription(string name, int id, PinBitCount bitCount = PinBitCount.Bit1) =>
			new(
				name,
				id,
				Vector2.zero,
				bitCount,
				PinColour.Red,
				PinValueDisplayMode.Off
			);

		static PinDescription CreateVarPinDescription(string name, int id, int width) =>
			new(
				name,
				id,
				Vector2.zero,
				(PinBitCount)width,
				PinColour.Red,
				PinValueDisplayMode.Off
			);

		static float CalculateGridSnappedWidth(float desiredWidth) =>
			// Calculate width such that spacing between an input and output pin on chip will align with grid
			GridHelper.SnapToGridForceEven(desiredWidth) - (ChipOutlineWidth - 2 * SubChipPinInset);

		static void ValidatePinIDs(PinDescription[] inputs, PinDescription[] outputs, string chipName)
		{
			HashSet<int> pinIDs = new();

			AddPins(inputs);
			AddPins(outputs);
			return;

			void AddPins(PinDescription[] pins)
			{
				if (pins == null) return;
				foreach (PinDescription pin in pins)
				{
					if (!pinIDs.Add(pin.ID))
					{
						throw new Exception($"Pin has duplicate ID ({pin.ID}) in builtin chip: {chipName}");
					}
				}
			}
		}
		// Community-Edit port (AllBlack): overrides builtin chip colours when the project-name easter egg is active
		static Color GetColor(Color color)
		{
			return AllBlack ? AllBlackColor : color;
		}

	}
}
