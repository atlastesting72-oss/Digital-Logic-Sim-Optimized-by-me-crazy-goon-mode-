using DLS.Game;
using Seb.Helpers;
using UnityEngine;

namespace DLS.Graphics
{
	public static class WireLayoutHelper
	{
		public static void CreateMultiBitWireLayout(WireInstance.BitWire[] bitWires, WireInstance wire, float thickness, int strandStride = 1)
		{
			// At 1, wires are spaced apart by their thickness. This can cause slight slivers due to antialiasing, so smoosh slightly.
			const float thicknessOffsetT = 0.925f;
			int pointCount = wire.WirePointCount;
			int numBits = bitWires.Length;

			if (wire.TryReuseCachedLayout(thickness, out Vector2 startPos, out Vector2 endPos))
			{
				if (bitWires[0].Points != null && bitWires[0].Points.Length == pointCount)
				{
					return;
				}
			}

			// Slimmed rendering (Community-Edit): for wide wires only every strandStride-th bit is drawn.
			// The spacing is scaled so the visible bundle occupies the same total spread as an 8-bit wire.
			int numVisible = (numBits + strandStride - 1) / strandStride;

			// Ensure initialized
			for (int v = 0; v < numVisible; v++)
			{
				if (bitWires[v * strandStride].Points == null || bitWires[v * strandStride].Points.Length != pointCount)
				{
					bitWires[v * strandStride].Points = new Vector2[pointCount];
				}
			}

			Vector2 dirPrev = Vector2.zero;
			float offsetSign = 1f;
			float halfNumBitsMinusOne = (numVisible - 1) * 0.5f;
			float bitSpacing = thickness * 2f * thicknessOffsetT;
			if (strandStride > 1 && numVisible > 1) bitSpacing = (7f * bitSpacing) / (numVisible - 1);

			float minX = float.MaxValue, minY = float.MaxValue;
			float maxX = float.MinValue, maxY = float.MinValue;

			Vector2 wireCentreA = startPos;
			for (int i = 0; i < pointCount - 1; i++)
			{
				Vector2 wireCentreB = (i + 1 == pointCount - 1) ? endPos : wire.GetWirePoint(i + 1);
				Vector2 wireDir = (wireCentreB - wireCentreA).normalized;
				Vector2 wirePerpDir = new(-wireDir.y, wireDir.x);

				if (i > 0) offsetSign *= Flip(wireDir, dirPrev);

				// Hoist next-segment miter direction outside the per-bit loop (avoids 4x/8x redundant normalizations)
				bool hasMiterNext = false;
				Vector2 centreNext = default;
				Vector2 dirNext = default;
				Vector2 wirePerpNext = default;
				float nextSign = offsetSign;
				if (i + 1 < pointCount - 1)
				{
					centreNext = (i + 2 == pointCount - 1) ? endPos : wire.GetWirePoint(i + 2);
					Vector2 deltaNext = centreNext - wireCentreB;
					if (deltaNext.sqrMagnitude > 0.001f)
					{
						dirNext = deltaNext.normalized;
						if (Mathf.Abs(Vector2.Dot(wireDir, dirNext)) < 0.995f)
						{
							hasMiterNext = true;
							wirePerpNext = new(-dirNext.y, dirNext.x);
							nextSign = offsetSign * Flip(wireDir, dirNext);
						}
					}
				}

				for (int v = 0; v < numVisible; v++)
				{
					int bitIndex = v * strandStride;
					Vector2[] pts = bitWires[bitIndex].Points;
					float bitOffsetDst = (v - halfNumBitsMinusOne) * bitSpacing;

					Vector2 bitWireOffset = wirePerpDir * bitOffsetDst;
					Vector2 posA = i == 0 ? wireCentreA + bitWireOffset : pts[i];
					Vector2 posB = wireCentreB + bitWireOffset * offsetSign;

					if (hasMiterNext)
					{
						Vector2 posNext = centreNext + wirePerpNext * (bitOffsetDst * nextSign);
						(bool intersects, Vector2 point) intersectResult = Maths.LineIntersectsLine(posA, posB, posNext, posNext + dirNext);
						if (intersectResult.intersects)
						{
							posB = intersectResult.point;
						}
					}

					pts[i] = posA;
					pts[i + 1] = posB;

					if (i == 0)
					{
						if (posA.x < minX) minX = posA.x;
						if (posA.y < minY) minY = posA.y;
						if (posA.x > maxX) maxX = posA.x;
						if (posA.y > maxY) maxY = posA.y;
					}
					if (posB.x < minX) minX = posB.x;
					if (posB.y < minY) minY = posB.y;
					if (posB.x > maxX) maxX = posB.x;
					if (posB.y > maxY) maxY = posB.y;
				}

				dirPrev = wireDir;
				wireCentreA = wireCentreB;
			}

			float pad = thickness * 2f;
			wire.CommitCachedLayout(thickness, startPos, endPos, new Vector2(minX - pad, minY - pad), new Vector2(maxX + pad, maxY + pad));
		}

		public static (Vector2 point, int segmentIndex) GetClosestPointOnWire(WireInstance wire, Vector2 desiredPos)
		{
			int bestSegmentIndex = 0;
			float bestSqrDst = float.MaxValue;
			Vector2 bestPoint = Vector2.zero;

			for (int i = 0; i < wire.WirePointCount - 1; i++)
			{
				Vector2 segStartPoint = wire.GetWirePoint(i);
				Vector2 segEndPoint = wire.GetWirePoint(i + 1);
				Vector2 pointOnSegment = Maths.ClosestPointOnLineSegment(desiredPos, segStartPoint, segEndPoint);

				float sqrDst = (pointOnSegment - desiredPos).sqrMagnitude;
				if (sqrDst < bestSqrDst)
				{
					bestPoint = pointOnSegment;
					bestSqrDst = sqrDst;
					bestSegmentIndex = i;
				}
			}

			return (bestPoint, bestSegmentIndex);
		}

		static float Flip(Vector2 dirA, Vector2 dirB)
		{
			const float threshold = -0.75f;
			return Vector2.Dot(dirA, dirB) < threshold ? -1f : 1f;
		}
	}
}