namespace DLS.Description
{
	public enum ChipType
	{
		Custom,

		// ---- Basic Chips ----
		Nand,
		TriStateBuffer,
		Clock,
		Pulse,

		// ---- Memory ----
		dev_Ram_8Bit,
		Rom_256x16,

		// ---- Displays ----
		SevenSegmentDisplay,
		DisplayRGB,
		DisplayDot,
		DisplayLED,

		// ---- Merge / Split ----
		Merge_1To4Bit,
		Merge_1To8Bit,
		Merge_4To8Bit,
		Split_4To1Bit,
		Split_8To4Bit,
		Split_8To1Bit,

		// ---- In / Out Pins ----
		In_1Bit,
		In_4Bit,
		In_8Bit,
		Out_1Bit,
		Out_4Bit,
		Out_8Bit,

		Key,

		// ---- Buses ----
		Bus_1Bit,
		BusTerminus_1Bit,
		Bus_4Bit,
		BusTerminus_4Bit,
		Bus_8Bit,
		BusTerminus_8Bit,
		
		// ---- Audio ----
		Buzzer,

		// ---- Built-in Byte RAM (appended to preserve serialized enum IDs) ----
		Ram_256x8,
		Ram_4Kx8,
		Ram_128Kx8,
		Ram_1Mx8,

		// ---- Extended Built-in ROM, Displays, I/O & Utility (appended to preserve serialized enum IDs) ----
		Rom_4Kx8,
		Rom_64Kx8,
		DisplayRGB_64x64,
		DisplayDot_128x64,
		Keyboard,
		Rng_8Bit,
		Halt,
		Const_Low,
		Const_High,

		// ---- Variable-width pins / split / merge / bus (Community-Edit port; appended to preserve serialized enum IDs) ----
		In_VarBit,        // Input pin, any width (16/32/custom; width carried by the pin description)
		Out_VarBit,       // Output pin, any width
		Split_Var,        // Splitter, any (big, small) pair
		Merge_Var,        // Merger, any (small, big) pair
		Bus_VarBit,       // Bus origin, any width
		BusTerminus_VarBit, // Bus terminus, any width

		// ---- Community-Edit input / memory / instrumentation chips (appended to preserve serialized enum IDs) ----
		Button,           // Momentary push-button input
		Toggle,           // Latching DIP switch input (saves default state)
		Const_8Bit,       // Configurable 8-bit constant
		EEPROM_256x16,    // Writable, persistent, rising-edge 256x16 memory
		Detector,         // Wire-state detector (OUT 0 / 1 / Z)
		SPS,              // Steps-per-second + steps-per-clock-tick counters
		RTC,              // Real-time clock (TIME[32])
		DisplayRGBTouch   // Clickable RGB display (writes pixel under cursor)
	}
}