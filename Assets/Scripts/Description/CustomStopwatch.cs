using System;
using System.Diagnostics;
using System.Runtime.Serialization;
using Newtonsoft.Json;

namespace DLS.Description
{
	// Community-Edit port: serializable stopwatch for "time spent since created" project stat.
	// Serializes only StartFrom; the live Stopwatch restarts on deserialization (so the
	// stopwatch does not accrue time while the project is closed).
	public class CustomStopwatch
	{
		[JsonIgnore]
		public Stopwatch Stopwatch;
		public TimeSpan StartFrom;
		[JsonIgnore]
		public TimeSpan Elapsed => StartFrom.Add(Stopwatch.Elapsed);

		[JsonConstructor]
		public CustomStopwatch(TimeSpan StartFrom)
		{
			Stopwatch = Stopwatch.StartNew();
			this.StartFrom = StartFrom;
		}

		[OnSerializing]
		public void Save(StreamingContext unused)
		{
			Save();
		}

		public void Save()
		{
			StartFrom = Elapsed;
			Stopwatch = Stopwatch.StartNew();
		}

		public CustomStopwatch()
		{
			Stopwatch = Stopwatch.StartNew();
			StartFrom = TimeSpan.Zero;
		}
	}
}
