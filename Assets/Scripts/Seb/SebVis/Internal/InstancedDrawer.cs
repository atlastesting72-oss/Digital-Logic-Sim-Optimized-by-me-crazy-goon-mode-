using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Seb.Types;
using UnityEngine;
using UnityEngine.Rendering;

namespace Seb.Vis.Internal
{
	// Base class for drawing instanced meshes (uses grow-only GPU buffers and cached mesh metadata)
	public class InstancedDrawer<T> : Drawer<T> where T : struct
	{
		static readonly int instanceDataID = Shader.PropertyToID("InstanceData");
		static readonly int instanceOffsetID = Shader.PropertyToID("InstanceOffset");
		static readonly int transformOffsetID = Shader.PropertyToID("LayerOffset");
		static readonly int transformScaleID = Shader.PropertyToID("LayerScale");
		static readonly int screenSpaceID = Shader.PropertyToID("useScreenSpace");
		static readonly int Stride = Marshal.SizeOf(typeof(T));

		readonly List<uint> allArgs = new();
		readonly uint meshIndexCount;
		readonly uint meshIndexStart;
		readonly uint meshBaseVertex;

		// Other stuff
		protected readonly Pool<DrawMaterial> materialPool;
		protected readonly Mesh mesh;
		protected readonly Shader shader;

		protected ComputeBuffer argsBuf;

		// State
		protected int groupIndex;
		bool hasSetDataThisFrame;

		// Buffers
		protected ComputeBuffer instanceBuf;

		public InstancedDrawer(Mesh mesh, Shader shader)
		{
			this.mesh = mesh;
			this.shader = shader;
			const int subMeshIndex = 0;
			meshIndexCount = mesh.GetIndexCount(subMeshIndex);
			meshIndexStart = mesh.GetIndexStart(subMeshIndex);
			meshBaseVertex = mesh.GetBaseVertex(subMeshIndex);
			materialPool = new Pool<DrawMaterial>(() => new DrawMaterial(shader));
		}

		protected override void InitFrame()
		{
			materialPool.ReturnAll();
			groupIndex = 0;
			hasSetDataThisFrame = false;
		}

		protected override void DrawLayer(CommandBuffer cmd, int startIndex, int count, Draw.LayerInfo layerInfo)
		{
			if (count == 0) return;

			if (!hasSetDataThisFrame)
			{
				if (allDrawData.Count == 0) return;
				UpdateStructuredBufferGrowOnly(ref instanceBuf, allDrawData);
				InitArgs(layerSizes);
				hasSetDataThisFrame = true;
			}

			int argsByteOffset = sizeof(uint) * 5 * groupIndex;

			Material mat = materialPool.GetNextAvailableOrCreate().material;
			mat.SetBuffer(instanceDataID, instanceBuf);
			mat.SetInt(instanceOffsetID, startIndex);

			mat.SetVector(transformOffsetID, layerInfo.offset);
			mat.SetFloat(transformScaleID, layerInfo.scale);
			mat.SetInt(screenSpaceID, layerInfo.useScreenSpace ? 1 : 0);

			cmd.DrawMeshInstancedIndirect(mesh, 0, mat, 0, argsBuf, argsByteOffset);

			groupIndex++;
		}

		public override void Release()
		{
			base.Release();
			ReleaseBuffer(instanceBuf);
			ReleaseBuffer(argsBuf);
			instanceBuf = null;
			argsBuf = null;

			materialPool.ReturnAll();
			while (materialPool.HasAvailable())
			{
				Material mat = materialPool.PurgeNextAvailable().material;
				if (Application.isPlaying) UnityEngine.Object.Destroy(mat);
				else UnityEngine.Object.DestroyImmediate(mat);
			}
		}

		protected void InitArgs(List<uint> counts)
		{
			allArgs.Clear();
			for (int i = 0; i < counts.Count; i++)
			{
				uint c = counts[i];
				if (c == 0) continue;
				allArgs.Add(meshIndexCount);
				allArgs.Add(c);
				allArgs.Add(meshIndexStart);
				allArgs.Add(meshBaseVertex);
				// instance offset supplied manually via SetInt for cross-platform consistency
				allArgs.Add(0);
			}

			if (allArgs.Count == 0) return;
			EnsureArgsBufferGrowOnly(ref argsBuf, allArgs.Count);
			argsBuf.SetData(allArgs, 0, 0, allArgs.Count);
		}

		static void EnsureArgsBufferGrowOnly(ref ComputeBuffer argsBuffer, int requiredUints)
		{
			const int stride = sizeof(uint);
			bool createNew = argsBuffer == null || !argsBuffer.IsValid() || argsBuffer.count < requiredUints || argsBuffer.stride != stride;
			if (createNew)
			{
				int newCap = Math.Max(requiredUints, argsBuffer != null && argsBuffer.IsValid() ? argsBuffer.count * 2 : 64);
				ReleaseBuffer(argsBuffer);
				argsBuffer = new ComputeBuffer(newCap, stride, ComputeBufferType.IndirectArguments);
			}
		}

		static void UpdateStructuredBufferGrowOnly(ref ComputeBuffer buffer, List<T> data)
		{
			int count = data.Count;
			bool createNew = buffer == null || !buffer.IsValid() || buffer.count < count || buffer.stride != Stride;
			if (createNew)
			{
				int newCap = Math.Max(count, buffer != null && buffer.IsValid() ? buffer.count * 2 : 256);
				ReleaseBuffer(buffer);
				buffer = new ComputeBuffer(newCap, Stride);
			}

			buffer.SetData(data, 0, 0, count);
		}

		static void ReleaseBuffer(ComputeBuffer buffer)
		{
			if (buffer != null) buffer.Release();
		}

		public class DrawMaterial
		{
			public Material material;

			public DrawMaterial()
			{
				material = null;
			}

			public DrawMaterial(Shader shader)
			{
				material = new Material(shader);
			}
		}
	}
}