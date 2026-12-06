using System;
using System.Collections.Generic;
using Seb.Types;
using Seb.Vis.Internal;
using Seb.Vis.Text.FontLoading;
using UnityEngine;
using UnityEngine.Rendering;

namespace Seb.Vis
{
	// (Partial) Draw class: contains the management code
	public static partial class Draw
	{
		const CameraEvent drawCameraEvent = CameraEvent.BeforeImageEffects;

		const string cmdBufferName = "Vis Draw Commands";

		// Drawing helpers
		static Drawer<ShapeData> shapeDrawer;
		static Drawer<TextDrawData> textDrawer;

		static readonly int id_WorldToClipSpace = Shader.PropertyToID("WorldToClipSpace");
		static readonly int id_ScreenSize = Shader.PropertyToID("ScreenSize");
		static FontData[] defaultFontsData;
		static string[] fontPathsByType;

		// Command buffer stuff
		static CommandBuffer cmd;
		static readonly HashSet<int> attachedCameraIds = new();
		static int lastDispatchFrame;
		static int camInitFrame = -1;

		static bool isInitSinceCleanup;
		static Mesh quadMesh;
		static Mesh sphereMesh;

		static readonly Scope<MaskScope> maskScopes = new();
		static Vector2 activeMaskMin;
		static Vector2 activeMaskMax;

		static (int lastInitFrame, bool lastInitPlayMode, bool initialized) initState;
		static readonly Stack<LayerInfo> layers = new();
		public static event Action<CommandBuffer> OnDraw;


		static void DispatchAll()
		{
			if (!isInitSinceCleanup) return;
			if (quadMesh == null)
			{
				// Stuff becomes null a few frames after editor starts up first time.
				// Not sure why, so just a hack for now...
				Init();
				return;
			}

			// Ensure command buffer is initialized
			if (cmd == null)
			{
				cmd = new CommandBuffer();
				cmd.name = cmdBufferName;
			}

			cmd.Clear();

			for (int i = 0; i < layers.Count; i++)
			{
				//Debug.Log($"Frame {Time.frameCount} Layer {i} Draw shapes then text");
				shapeDrawer.DrawNextLayer(cmd);
				textDrawer.DrawNextLayer(cmd);
			}

			layers.Clear();
		}

		// Called for each active camera
		static void OnPreRender(Camera cam)
		{
			// Add draw commands to cmdbuffer once per frame
			if (lastDispatchFrame != Time.frameCount)
			{
				lastDispatchFrame = Time.frameCount;
				DispatchAll();
				OnDraw?.Invoke(cmd);
			}

			// Set camera-projection matrix and screenspace matrix via cached PropertyToIDs
			Matrix4x4 vp = GL.GetGPUProjectionMatrix(cam.projectionMatrix, true) * cam.worldToCameraMatrix;
			Shader.SetGlobalMatrix(id_WorldToClipSpace, vp);
			Shader.SetGlobalVector(id_ScreenSize, new Vector2(cam.pixelWidth, cam.pixelHeight));

			// -- Keep cmdbuffer persistently attached once per camera (avoid per-frame Remove/Add churn) --
			int camId = cam.GetInstanceID();

			if (camInitFrame < initState.lastInitFrame)
			{
				camInitFrame = Time.frameCount;
				attachedCameraIds.Clear();
			}

			if (cmd != null && !attachedCameraIds.Contains(camId))
			{
				CommandBuffer[] allBuffers = cam.GetCommandBuffers(drawCameraEvent);
				for (int i = 0; i < allBuffers.Length; i++)
				{
					if (string.Equals(allBuffers[i].name, cmdBufferName, StringComparison.Ordinal))
					{
						cam.RemoveCommandBuffer(drawCameraEvent, allBuffers[i]);
					}
				}

				cam.AddCommandBuffer(drawCameraEvent, cmd);
				attachedCameraIds.Add(camId);
			}
		}

		static void CleanupBeforeAssemblyReload()
		{
			Cleanup();
		}

		static void Cleanup()
		{
			isInitSinceCleanup = false;
			ReleaseDrawer(shapeDrawer);
			ReleaseDrawer(textDrawer);
			shapeDrawer = null;
			textDrawer = null;
			layers.Clear();
			attachedCameraIds.Clear();
			OnDraw = null;

			static void ReleaseDrawer<T>(Drawer<T> drawer) where T : struct
			{
				if (drawer != null)
				{
					drawer.Release();
				}
			}
		}

#if UNITY_EDITOR
		static void OnPlayModeStateChanged(UnityEditor.PlayModeStateChange state)
		{
			if (state is UnityEditor.PlayModeStateChange.ExitingPlayMode)
			{
				Cleanup();
			}

			if (state is UnityEditor.PlayModeStateChange.EnteredEditMode)
			{
				RegisterCallbacks();
				Init();
			}
		}
#endif

		static void Init()
		{
			bool failed = false;
			Cleanup();

			try
			{
				LoadDefaultFonts();
			}
			catch (Exception)
			{
				defaultFontsData = null;
				failed = true;
			}

			if (!failed)
			{
				quadMesh = QuadGenerator.GenerateQuadMesh();
				sphereMesh = SphereGenerator.GenerateSphereMesh(3);
				CreateShapeDrawers();
				// Set active mask to 'infinite' bounds. Note: dividing by 2 so that translating layer doesn't cause immediate over/underflow
				activeMaskMin = Vector2.one * float.MinValue / 2;
				activeMaskMax = Vector2.one * float.MaxValue / 2;

				isInitSinceCleanup = true;
				lastDispatchFrame = -1;
				initState = (Time.frameCount, Application.isPlaying, true);
			}

			static void CreateShapeDrawers()
			{
				shapeDrawer = new InstancedDrawer<ShapeData>(quadMesh, Shader.Find("Vis/Draw"));
				textDrawer = new TextDrawManager();
			}

			static void LoadDefaultFonts()
			{
				// Prepare lazy font table (only parse TTF bytes when a FontType is actually requested)
				int count = FontMap.map.Length;
				if (defaultFontsData == null || defaultFontsData.Length != count)
				{
					defaultFontsData = new FontData[count];
					fontPathsByType = new string[count];

					for (int i = 0; i < count; i++)
					{
						(FontType font, string path) = FontMap.map[i];
						fontPathsByType[(int)font] = path;
					}
				}
			}
		}

		// Lazily loads & parses a font on first use, then unloads the raw TextAsset bytes to save RAM.
		static FontData GetFontData(FontType font)
		{
			int idx = (int)font;
			FontData fd = defaultFontsData[idx];
			if (fd != null) return fd;

			string path = fontPathsByType[idx];
			TextAsset asset = Resources.Load<TextAsset>(FontMap.FontFolderPath + "/" + path);
			fd = FontParser.Parse(asset.bytes);
			Resources.UnloadAsset(asset);
			defaultFontsData[idx] = fd;
			return fd;
		}


		static void RegisterCallbacks()
		{
			Camera.onPreRender -= OnPreRender;
			Camera.onPreRender += OnPreRender;

#if UNITY_EDITOR
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= CleanupBeforeAssemblyReload;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += CleanupBeforeAssemblyReload;
			UnityEditor.EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
			UnityEditor.EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
#endif
		}

#if UNITY_EDITOR
		[UnityEditor.Callbacks.DidReloadScripts]
#endif
		// Callback invoked when starting up the runtime. Called before the first scene is loaded.
		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		static void InitializeOnLoad()
		{
			RegisterCallbacks();
			Init();
		}

		public readonly struct LayerInfo
		{
			public readonly Vector2 offset;
			public readonly float scale;
			public readonly bool useScreenSpace;

			public LayerInfo(Vector2 offset, float scale, bool useScreenSpace)
			{
				this.offset = offset;
				this.scale = scale;
				this.useScreenSpace = useScreenSpace;
			}
		}


		public class MaskScope : IDisposable
		{
			public Vector2 boundsMax;
			public Vector2 boundsMin;

			public void Dispose()
			{
				maskScopes.ExitScope();
				if (maskScopes.TryGetCurrentScope(out MaskScope parent))
				{
					activeMaskMin = parent.boundsMin;
					activeMaskMax = parent.boundsMax;
				}
				else
				{
					activeMaskMin = Vector2.one * float.MinValue;
					activeMaskMax = Vector2.one * float.MaxValue;
				}
			}

			public void Init(Vector2 min, Vector2 max)
			{
				boundsMin = activeMaskMin = min;
				boundsMax = activeMaskMax = max;
			}
		}
	}
}