using System.Collections.Generic;
using Seb.Helpers;
using Seb.Vis.Text.FontLoading;
using UnityEngine;

namespace Seb.Vis.Text.Rendering
{
	public class TextRenderData
	{
		// [Shader Data] for each glyph, stores: bezier points
		public readonly List<Vector2> bezierPoints = new();

		// [Shader Data] for each unique glyph, stores: bezier offset, num contours, contour length/s
		public readonly List<int> glyphMetadata = new();
		public readonly Dictionary<Glyph, int> glyphMetadataIndexLookup = new();

		// Shared GPU buffers uploaded only when new glyphs are discovered (dirty flag)
		ComputeBuffer sharedBezierBuffer;
		ComputeBuffer sharedMetadataBuffer;
		int uploadedBezierCount = -1;
		int uploadedMetadataCount = -1;

		// Buffers replaced by a larger one during the current frame. Text layers are laid out and recorded one at a
		// time, so a later layer that meets new glyphs can outgrow the shared buffers AFTER earlier layers have already
		// bound them into this frame's command buffer. Releasing immediately made those earlier layers draw from a
		// released buffer (flickering/missing text); instead keep them alive until the next frame.
		readonly List<ComputeBuffer> retiredBuffers = new();
		int retiredFrame = -1;

		public void EnsureGpuBuffers(out ComputeBuffer bezierBuffer, out ComputeBuffer metadataBuffer)
		{
			int frame = Time.frameCount;
			if (retiredBuffers.Count > 0 && frame != retiredFrame) ReleaseRetired();

			int bCount = bezierPoints.Count;
			int mCount = glyphMetadata.Count;

			bool bezierInvalid = sharedBezierBuffer == null || !sharedBezierBuffer.IsValid();
			if (bezierInvalid || uploadedBezierCount != bCount)
			{
				if (bCount > 0)
				{
					UploadGrowOnly(ref sharedBezierBuffer, bezierPoints, frame);
					uploadedBezierCount = bCount;
				}
			}

			bool metaInvalid = sharedMetadataBuffer == null || !sharedMetadataBuffer.IsValid();
			if (metaInvalid || uploadedMetadataCount != mCount)
			{
				if (mCount > 0)
				{
					UploadGrowOnly(ref sharedMetadataBuffer, glyphMetadata, frame);
					uploadedMetadataCount = mCount;
				}
			}

			bezierBuffer = sharedBezierBuffer;
			metadataBuffer = sharedMetadataBuffer;
		}

		// Data lists are append-only, so re-uploading into the same (large enough) buffer never changes entries that
		// earlier layers reference. When it is too small, grow geometrically (rare reallocations) and retire the old one.
		void UploadGrowOnly<T>(ref ComputeBuffer buffer, List<T> data, int frame) where T : struct
		{
			int stride = ComputeHelper.GetStride<T>();
			bool valid = buffer != null && buffer.IsValid();
			if (!valid || buffer.count < data.Count || buffer.stride != stride)
			{
				int capacity = data.Count;
				if (valid)
				{
					if (buffer.stride == stride) capacity = Mathf.Max(data.Count, buffer.count * 2);
					retiredBuffers.Add(buffer);
					retiredFrame = frame;
				}
				buffer = new ComputeBuffer(capacity, stride);
			}

			buffer.SetData(data);
		}

		void ReleaseRetired()
		{
			for (int i = 0; i < retiredBuffers.Count; i++) ComputeHelper.Release(retiredBuffers[i]);
			retiredBuffers.Clear();
		}

		public void ReleaseGpuBuffers()
		{
			ReleaseRetired();
			ComputeHelper.Release(sharedBezierBuffer, sharedMetadataBuffer);
			sharedBezierBuffer = null;
			sharedMetadataBuffer = null;
			uploadedBezierCount = -1;
			uploadedMetadataCount = -1;
		}
	}
}