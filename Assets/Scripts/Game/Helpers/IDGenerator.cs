using Random = System.Random;

namespace DLS.Game
{
	public static class IDGenerator
	{
		static readonly Random rng = new();

		// Generate a random ID (greater than zero) which is guaranteed to be unique (in context of current chip)
		public static int GenerateNewElementID(DevChipInstance devChip)
		{
			while (true)
			{
				int candidateID = rng.Next(1, int.MaxValue);
				if (!devChip.ContainsElementID(candidateID)) return candidateID;
			}
		}
	}
}