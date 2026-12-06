using System;
using System.Runtime.CompilerServices;
using Seb.Helpers;

namespace DLS.Simulation
{
	public class SimAudio
	{
		public const int freqCount = 256;

		public readonly float[] freqsAll = new float[freqCount];
		readonly double[] targetAmplitudesPerFreq_temp = new double[freqCount];
		public readonly double[] targetAmplitudesPerFreq = new double[freqCount];
		// Very crude correction factors to make different frequencies sound more equal in volume
		// (boosts amplitude of low frequencies)
		readonly float[] perceptualGainCorrection = new float[freqCount];

		// Sparse tracking of touched / active frequencies to avoid scanning all 256 slots every tick
		readonly int[] touchedIndices = new int[freqCount];
		readonly bool[] isTouched = new bool[freqCount];
		int touchedCount;

		readonly int[] smoothingIndices = new int[freqCount];
		readonly bool[] isInSmoothingList = new bool[freqCount];
		int smoothingCount;

		// ---- State ----
		bool hasInputSinceLastInit;
		bool isSmoothing;

		public bool HasActiveOrSmoothing
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => hasInputSinceLastInit || isSmoothing;
		}

		public SimAudio()
		{
			for (int i = 0; i < freqsAll.Length; i++)
			{
				freqsAll[i] = CalculateFrequency(i / 3.0);
				float freqT = i / 255f;
				perceptualGainCorrection[i] = Maths.Lerp(2, 0.35f, Maths.EaseQuadInOut(freqT));
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void InitFrame()
		{
			if (!hasInputSinceLastInit) return;
			hasInputSinceLastInit = false;

			for (int i = 0; i < touchedCount; i++)
			{
				int idx = touchedIndices[i];
				targetAmplitudesPerFreq_temp[idx] = 0;
				isTouched[idx] = false;
			}

			touchedCount = 0;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void RegisterNote(int index, uint volume)
		{
			if (volume == 0 || (uint)index >= freqCount) return;

			hasInputSinceLastInit = true;
			if (!isTouched[index])
			{
				isTouched[index] = true;
				touchedIndices[touchedCount++] = index;
				if (!isInSmoothingList[index])
				{
					isInSmoothingList[index] = true;
					smoothingIndices[smoothingCount++] = index;
				}
			}

			float amplitudeT = volume >= 15u ? 1f : volume / 15f;
			targetAmplitudesPerFreq_temp[index] += amplitudeT * perceptualGainCorrection[index];
		}

		public void NotifyAllNotesRegistered(double deltaTime)
		{
			if (!hasInputSinceLastInit && !isSmoothing) return;

			const double smoothSpeed = 30.0;
			double step = Math.Min(1.0, deltaTime * smoothSpeed);
			int writePos = 0;

			for (int i = 0; i < smoothingCount; i++)
			{
				int idx = smoothingIndices[i];
				// Crude smoothing to avoid jarring frequency jumps
				double curr = targetAmplitudesPerFreq[idx];
				double target = targetAmplitudesPerFreq_temp[idx];
				double valNew = curr + (target - curr) * step;

				if (Math.Abs(valNew - target) <= 0.0001) valNew = target;
				targetAmplitudesPerFreq[idx] = valNew;

				if (valNew > 0)
				{
					smoothingIndices[writePos++] = idx;
				}
				else
				{
					isInSmoothingList[idx] = false;
				}
			}

			smoothingCount = writePos;
			isSmoothing = writePos > 0;
		}

		public static float CalculateFrequency(double numAboveA0)
		{
			const double A0Frequency = 27.5;
			return (float)(A0Frequency * Math.Pow(1.059463094359, numAboveA0));
		}
	}
}