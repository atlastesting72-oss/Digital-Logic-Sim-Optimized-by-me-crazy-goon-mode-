using System.Collections.Generic;
using System.Linq;
using DLS.Description;

namespace DLS.Game
{
	public static class BuiltinCollectionCreator
	{
		public static StarredItem[] GetDefaultStarredList()
		{
			return new StarredItem[]
			{
				new("IN/OUT", true),
				new(ChipTypeHelper.GetName(ChipType.Nand), false)
			};
		}

		public static ChipCollection[] CreateDefaultChipCollections()
		{
			return new[]
			{
				CreateChipCollection("BASIC",
					ChipType.Nand,
					ChipType.Clock,
					ChipType.Pulse,
					ChipType.Key,
					ChipType.Keyboard,
					ChipType.TriStateBuffer,
					ChipType.Rng_8Bit,
					ChipType.Halt,
					ChipType.Const_Low,
					ChipType.Const_High,
					ChipType.Const_8Bit,
					ChipType.Detector,
					ChipType.SPS,
					ChipType.RTC
				),
				CreateChipCollection("IN/OUT",
					ChipType.In_1Bit,
					ChipType.In_4Bit,
					ChipType.In_8Bit,
					ChipType.In_VarBit,
					ChipType.Out_1Bit,
					ChipType.Out_4Bit,
					ChipType.Out_8Bit,
					ChipType.Out_VarBit,
					ChipType.Button
					// Community-Edit polish: ChipType.Toggle (latching DIP switch) removed from the player-facing
					// library as redundant with the button + IN pins; the description stays registered so
					// existing placements in saved projects keep loading and working
				),
				CreateChipCollection("MERGE/SPLIT",
					ChipType.Merge_1To4Bit,
					ChipType.Merge_1To8Bit,
					ChipType.Merge_4To8Bit,
					ChipType.Merge_Var,
					ChipType.Split_4To1Bit,
					ChipType.Split_8To4Bit,
					ChipType.Split_8To1Bit,
					ChipType.Split_Var
				),
				CreateChipCollection("BUS",
					ChipType.Bus_1Bit,
					ChipType.Bus_4Bit,
					ChipType.Bus_8Bit,
					ChipType.Bus_VarBit
				),
				CreateChipCollection("DISPLAY",
					ChipType.SevenSegmentDisplay,
					ChipType.DisplayDot,
					ChipType.DisplayDot_128x64,
					ChipType.DisplayRGB,
					ChipType.DisplayRGB_64x64,
					ChipType.DisplayRGBTouch,
					ChipType.DisplayLED
				),
				CreateChipCollection("AUDIO",
					ChipType.Buzzer
				),
				CreateChipCollection("MEMORY",
					ChipType.Rom_256x16,
					ChipType.Rom_4Kx8,
					ChipType.Rom_64Kx8,
					ChipType.Ram_256x8,
					ChipType.Ram_4Kx8,
					ChipType.Ram_128Kx8,
					ChipType.Ram_1Mx8
				)
			};
		}

		static ChipCollection CreateChipCollection(string name, params ChipType[] chipTypes)
		{
			List<string> chipNames = new();
			for (int i = 0; i < chipTypes.Length; i++)
			{
				// Variable-width types expand into their default per-width instances (width is carried by
				// the instance description, so the collection lists them by instance name)
				switch (chipTypes[i])
				{
					case ChipType.In_VarBit:
						chipNames.Add(ChipTypeHelper.VarPinName(true, 16));
						chipNames.Add(ChipTypeHelper.VarPinName(true, 32));
						break;
					case ChipType.Out_VarBit:
						chipNames.Add(ChipTypeHelper.VarPinName(false, 16));
						chipNames.Add(ChipTypeHelper.VarPinName(false, 32));
						break;
					case ChipType.Split_Var:
						chipNames.Add(ChipTypeHelper.VarSplitName(16, 8));
						chipNames.Add(ChipTypeHelper.VarSplitName(32, 16));
						break;
					case ChipType.Merge_Var:
						chipNames.Add(ChipTypeHelper.VarMergeName(8, 16));
						chipNames.Add(ChipTypeHelper.VarMergeName(16, 32));
						break;
					case ChipType.Bus_VarBit:
						chipNames.Add(ChipTypeHelper.VarBusName(16));
						chipNames.Add(ChipTypeHelper.VarBusName(32));
						break;
					default:
						chipNames.Add(ChipTypeHelper.GetName(chipTypes[i]));
						break;
				}
			}
			return new ChipCollection(name, chipNames.ToArray());
		}
	}
}