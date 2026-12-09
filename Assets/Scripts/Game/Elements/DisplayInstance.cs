using System.Collections.Generic;
using DLS.Description;
using Seb.Types;

namespace DLS.Game
{
	public class DisplayInstance : IClickable
	{
		public List<DisplayInstance> ChildDisplays;
		public DisplayDescription Desc;
		// Community-Edit polish: back-reference to the placed subchip this display belongs to,
		// so clickable displays (button/toggle) can be right-clicked for the subchip context menu
		// (select, label, colour, delete) instead of being undeletable
		public SubChipInstance RootSubChip;
		public ChipType DisplayType;
		public Bounds2D LastDrawBounds;
	}
}