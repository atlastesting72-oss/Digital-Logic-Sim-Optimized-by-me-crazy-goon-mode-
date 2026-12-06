using System;
using UnityEngine;

public class AudioUnity : MonoBehaviour
{
	public float gain = 0.05f;
	public float clipThreshold = 0.1f;

	[Header("Info")]
	public int sampleRate;
	public int numChannels;
	public int bufferLength;
	public int numBuffers;
	public int batchesPerSecond;
	[Space()]
	public float maxRawSampleLastBatch;
	public float maxProcessedSampleLastBatch;
	public double audioTime;

	public AudioState audioState;

	void Awake()
	{
		sampleRate = AudioSettings.outputSampleRate;
		AudioSettings.GetDSPBufferSize(out bufferLength, out numBuffers);
		batchesPerSecond = bufferLength > 0 ? sampleRate / bufferLength : 0;
		numChannels = (AudioSettings.speakerMode == AudioSpeakerMode.Stereo) ? 2 : 1;
	}

	void OnAudioFilterRead(float[] data, int numChannels)
	{
		AudioState state = audioState;
		if (state == null || sampleRate <= 0 || numChannels <= 0)
		{
			Array.Clear(data, 0, data.Length);
			return;
		}

		state.FillBuffer(data, numChannels, sampleRate, gain, clipThreshold, ref audioTime, out float maxRaw, out float maxProc);
#if UNITY_EDITOR
		maxRawSampleLastBatch = maxRaw;
		maxProcessedSampleLastBatch = maxProc;
#endif
	}
}