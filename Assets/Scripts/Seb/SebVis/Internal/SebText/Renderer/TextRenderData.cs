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

		public void EnsureGpuBuffers(out ComputeBuffer bezierBuffer, out ComputeBuffer metadataBuffer)
		{
			int bCount = bezierPoints.Count;
			int mCount = glyphMetadata.Count;

			bool bezierInvalid = sharedBezierBuffer == null || !sharedBezierBuffer.IsValid();
			if (bezierInvalid || uploadedBezierCount != bCount)
			{
				if (bCount > 0)
				{
					ComputeHelper.CreateStructuredBuffer_DontShrink(ref sharedBezierBuffer, bezierPoints);
					uploadedBezierCount = bCount;
				}
			}

			bool metaInvalid = sharedMetadataBuffer == null || !sharedMetadataBuffer.IsValid();
			if (metaInvalid || uploadedMetadataCount != mCount)
			{
				if (mCount > 0)
				{
					ComputeHelper.CreateStructuredBuffer_DontShrink(ref sharedMetadataBuffer, glyphMetadata);
					uploadedMetadataCount = mCount;
				}
			}

			bezierBuffer = sharedBezierBuffer;
			metadataBuffer = sharedMetadataBuffer;
		}

		public void ReleaseGpuBuffers()
		{
			ComputeHelper.Release(sharedBezierBuffer, sharedMetadataBuffer);
			sharedBezierBuffer = null;
			sharedMetadataBuffer = null;
			uploadedBezierCount = -1;
			uploadedMetadataCount = -1;
		}
	}
}