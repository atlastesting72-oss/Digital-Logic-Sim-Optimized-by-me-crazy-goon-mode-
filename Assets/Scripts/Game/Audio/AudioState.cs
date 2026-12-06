using System;
using System.Runtime.CompilerServices;
using DLS.Simulation;

public class AudioState
{
	public enum WaveType
	{
		Sin,
		Square,
		Saw
	}

	const WaveType waveType = WaveType.Square;
	const int waveIterations = 20;
	const int TableSize = 4096;
	const int TableMask = TableSize - 1;
	const double TwoPi = 2.0 * Math.PI;
	const float AmplitudeThreshold = 0.001f;

	// Precomputed band-limited wavetable with +1 wraparound guard sample for branchless linear interpolation
	static readonly float[] wavetable = BuildWavetable(waveType, waveIterations);

	public readonly SimAudio simAudio = new();

	// Per-buffer scratch arrays (audio thread only, zero GC allocation)
	readonly float[] activeAmps = new float[256];
	readonly double[] activePhases = new double[256];
	readonly double[] activePhaseSteps = new double[256];

	static float[] BuildWavetable(WaveType type, int numIterations)
	{
		float[] table = new float[TableSize + 1];
		for (int i = 0; i < TableSize; i++)
		{
			double t = i * (TwoPi / TableSize);
			table[i] = type switch
			{
				WaveType.Sin => (float)Math.Sin(t),
				WaveType.Square => SquareWaveExact(t, numIterations),
				WaveType.Saw => SawtoothWaveExact(t, numIterations),
				_ => 0f
			};
		}
		table[TableSize] = table[0];
		return table;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	static float SampleTable(double normalizedCycle)
	{
		// normalizedCycle is in cycles [0, +inf); extract fractional part in [0, 1)
		double frac = normalizedCycle - Math.Floor(normalizedCycle);
		double scaled = frac * TableSize;
		int idx = (int)scaled;
		float t = (float)(scaled - idx);
		float s0 = wavetable[idx & TableMask];
		float s1 = wavetable[(idx & TableMask) + 1];
		return s0 + (s1 - s0) * t;
	}

	// Single-sample entry point (kept API-compatible, accelerated via wavetable lookup)
	public float Sample(double time)
	{
		double[] amps = simAudio.targetAmplitudesPerFreq;
		float[] freqs = simAudio.freqsAll;
		int len = freqs.Length;
		float sum = 0f;

		for (int i = 0; i < len; i++)
		{
			float amplitude = (float)amps[i];
			if (amplitude < AmplitudeThreshold) continue;
			sum += SampleTable(time * freqs[i]) * amplitude;
		}

		return sum;
	}

	// High-throughput buffer synthesizer: scans active notes once per DSP callback and uses phase accumulators.
	public void FillBuffer(float[] data, int numChannels, int sampleRate, float gain, float clipThreshold, ref double audioTime, out float maxRaw, out float maxProcessed)
	{
		maxRaw = 0f;
		maxProcessed = 0f;

		if (data == null || numChannels <= 0 || sampleRate <= 0) return;
		int sampleFrames = data.Length / numChannels;
		if (sampleFrames <= 0) return;

		double dt = 1.0 / sampleRate;
		double startTime = audioTime;
		audioTime = startTime + sampleFrames * dt;

		double[] amps = simAudio.targetAmplitudesPerFreq;
		float[] freqs = simAudio.freqsAll;
		int freqLen = freqs.Length;
		int activeCount = 0;

		for (int i = 0; i < freqLen; i++)
		{
			float amplitude = (float)amps[i];
			if (amplitude < AmplitudeThreshold) continue;

			double freq = freqs[i];
			double startCycles = startTime * freq;
			double frac = startCycles - Math.Floor(startCycles);
			activeAmps[activeCount] = amplitude * gain;
			activePhases[activeCount] = frac * TableSize;
			activePhaseSteps[activeCount] = freq * dt * TableSize;
			activeCount++;
		}

		// Silent fast path: clear DSP buffer without per-sample work
		if (activeCount == 0)
		{
			Array.Clear(data, 0, data.Length);
			return;
		}

		float[] table = wavetable;
		float[] aAmps = activeAmps;
		double[] aPhases = activePhases;
		double[] aSteps = activePhaseSteps;
		float negClip = -clipThreshold;
		float localMaxRaw = 0f;
		float localMaxProc = 0f;

		if (numChannels == 2)
		{
			int dataLen = data.Length;
			for (int i = 0; i < dataLen; i += 2)
			{
				float sampleRaw = 0f;
				for (int n = 0; n < activeCount; n++)
				{
					double p = aPhases[n];
					int idx = (int)p;
					float frac = (float)(p - idx);
					int ti = idx & TableMask;
					sampleRaw += (table[ti] + (table[ti + 1] - table[ti]) * frac) * aAmps[n];
					p += aSteps[n];
					if (p >= TableSize) p -= TableSize * Math.Floor(p * (1.0 / TableSize));
					aPhases[n] = p;
				}

				float sample = Math.Clamp(sampleRaw, negClip, clipThreshold);
				data[i] = sample;
				data[i + 1] = sample;

#if UNITY_EDITOR
				float absRaw = MathF.Abs(sampleRaw);
				if (absRaw > localMaxRaw) localMaxRaw = absRaw;
				float absProc = MathF.Abs(sample);
				if (absProc > localMaxProc) localMaxProc = absProc;
#endif
			}
		}
		else
		{
			int dataLen = data.Length;
			for (int i = 0; i < dataLen; i += numChannels)
			{
				float sampleRaw = 0f;
				for (int n = 0; n < activeCount; n++)
				{
					double p = aPhases[n];
					int idx = (int)p;
					float frac = (float)(p - idx);
					int ti = idx & TableMask;
					sampleRaw += (table[ti] + (table[ti + 1] - table[ti]) * frac) * aAmps[n];
					p += aSteps[n];
					if (p >= TableSize) p -= TableSize * Math.Floor(p * (1.0 / TableSize));
					aPhases[n] = p;
				}

				float sample = Math.Clamp(sampleRaw, negClip, clipThreshold);
				for (int c = 0; c < numChannels; c++)
				{
					data[i + c] = sample;
				}

#if UNITY_EDITOR
				float absRaw = MathF.Abs(sampleRaw);
				if (absRaw > localMaxRaw) localMaxRaw = absRaw;
				float absProc = MathF.Abs(sample);
				if (absProc > localMaxProc) localMaxProc = absProc;
#endif
			}
		}

		maxRaw = localMaxRaw;
		maxProcessed = localMaxProc;
	}

	static float SawtoothWaveExact(double t, int numIterations = 20)
	{
		double sum = 0;
		for (int i = 1; i <= numIterations; i++)
		{
			sum += Math.Sin(2 * i * t) / i;
		}
		return (float)(sum * 4.0 / Math.PI);
	}

	static float SquareWaveExact(double t, int numIterations = 20)
	{
		double sum = 0;
		for (int i = 1; i <= numIterations; i++)
		{
			int k = 2 * i - 1;
			sum += Math.Sin(k * t) / k;
		}
		return (float)(sum * 4.0 / Math.PI);
	}
}