using System.Collections.Generic;
using Seb.Helpers.InputHandling;
using Seb.Types;
using System;
using UnityEngine;

namespace Seb.Helpers
{
	public enum MouseButton
	{
		Left = 0,
		Right = 1,
		Middle = 2
	}

	public static class InputHelper
	{
		public static IInputSource InputSource = new UnityInputSource();
		static Camera _worldCam;
		static Vector2 prevWorldMousePos;
		static int prevWorldMouseFrame = -1;
		static int leftMouseDownConsumeFrame = -1;
		static int rightMouseDownConsumeFrame = -1;
		static int middleMouseDownConsumeFrame = -1;
		public static Vector2 MousePos => InputSource.MousePosition; // Screen-space mouse position
		public static string InputStringThisFrame => InputSource.InputString;
		public static bool AnyKeyOrMouseDownThisFrame => InputSource.AnyKeyOrMouseDownThisFrame;
		public static bool AnyKeyOrMouseHeldThisFrame => InputSource.AnyKeyOrMouseHeldThisFrame;
		public static Vector2 MouseScrollDelta => InputSource.MouseScrollDelta;

		// ---- Community-Edit port: key-chip key system ----

		// Pseudo key codes for scroll-wheel input (outside Unity's KeyCode range)
		public const int KeyCodeScrollDown = 99997;
		public const int KeyCodeScrollUp = 99999;

		// List of keys that can be used as input to key chips
		public static readonly KeyCode[] ValidInputKeys =
		{
			// Letters
			KeyCode.A, KeyCode.B, KeyCode.C, KeyCode.D, KeyCode.E, KeyCode.F, KeyCode.G,
			KeyCode.H, KeyCode.I, KeyCode.J, KeyCode.K, KeyCode.L, KeyCode.M, KeyCode.N,
			KeyCode.O, KeyCode.P, KeyCode.Q, KeyCode.R, KeyCode.S, KeyCode.T, KeyCode.U,
			KeyCode.V, KeyCode.W, KeyCode.X, KeyCode.Y, KeyCode.Z,

			// Numbers
			KeyCode.Alpha0, KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4,
			KeyCode.Alpha5, KeyCode.Alpha6, KeyCode.Alpha7, KeyCode.Alpha8, KeyCode.Alpha9,

			// Symbols
			KeyCode.BackQuote, KeyCode.Minus, KeyCode.Equals, KeyCode.LeftBracket,
			KeyCode.RightBracket, KeyCode.Semicolon, KeyCode.Quote, KeyCode.Comma,
			KeyCode.Period, KeyCode.Slash, KeyCode.Backslash,

			// Keypad
			KeyCode.Keypad0, KeyCode.Keypad1, KeyCode.Keypad2, KeyCode.Keypad3,
			KeyCode.Keypad4, KeyCode.Keypad5, KeyCode.Keypad6, KeyCode.Keypad7,
			KeyCode.Keypad8, KeyCode.Keypad9, KeyCode.KeypadDivide, KeyCode.KeypadEnter,
			KeyCode.KeypadEquals, KeyCode.KeypadMinus, KeyCode.KeypadPlus, KeyCode.KeypadMultiply,
			KeyCode.KeypadPeriod,

			// Controls
			KeyCode.Tab, KeyCode.Return, KeyCode.Escape, KeyCode.Space, KeyCode.Delete,
			KeyCode.Backspace, KeyCode.Insert, KeyCode.Home, KeyCode.End, KeyCode.PageUp,
			KeyCode.PageDown, KeyCode.LeftArrow, KeyCode.RightArrow, KeyCode.UpArrow,
			KeyCode.DownArrow, KeyCode.CapsLock, KeyCode.Numlock, KeyCode.ScrollLock,
			KeyCode.Print, KeyCode.Pause, KeyCode.Clear, KeyCode.LeftControl, KeyCode.RightControl,
			KeyCode.LeftShift, KeyCode.RightShift, KeyCode.LeftAlt, KeyCode.RightAlt, KeyCode.LeftMeta,
			KeyCode.RightMeta,

			// Function Keys
			KeyCode.F1, KeyCode.F2, KeyCode.F3, KeyCode.F4, KeyCode.F5, KeyCode.F6,
			KeyCode.F7, KeyCode.F8, KeyCode.F9, KeyCode.F10, KeyCode.F11, KeyCode.F12,

			// Mouse keys
			KeyCode.Mouse0, KeyCode.Mouse1, KeyCode.Mouse2, KeyCode.Mouse3, KeyCode.Mouse4,
			KeyCode.Mouse5, KeyCode.Mouse6,

			// No key pressed key
			KeyCode.None,

			// Scrolling keys
			(KeyCode)KeyCodeScrollDown, (KeyCode)KeyCodeScrollUp // Scroll Down, Scroll Up
		};

		// Keys that only register while "special keys mode" is active (toggled with RightAlt + F12)
		public static readonly KeyCode[] ModifierKeys =
		{
			KeyCode.LeftControl, KeyCode.RightControl,
			KeyCode.LeftShift, KeyCode.RightShift,
			KeyCode.LeftAlt, KeyCode.RightAlt,
			(KeyCode)KeyCodeScrollDown, // Scroll Down
			(KeyCode)KeyCodeScrollUp    // Scroll Up
		};

		static readonly Dictionary<KeyCode, string> KeysRenameMap = new Dictionary<KeyCode, string>
		{
			{ KeyCode.None, "No Key" },
			{ KeyCode.Backspace, "Backspace" }, { KeyCode.Tab, "Tab" }, { KeyCode.Clear, "Clear" },
			{ KeyCode.Return, "Return" }, { KeyCode.Pause, "Pause" }, { KeyCode.Escape, "Esc" },
			{ KeyCode.Space, "Space" },
			{ KeyCode.KeypadPeriod, "Keypad ." }, { KeyCode.KeypadMultiply, "Keypad *" },
			{ KeyCode.KeypadPlus, "Keypad +" }, { KeyCode.KeypadMinus, "Keypad -" },
			{ KeyCode.KeypadDivide, "Keypad /" }, { KeyCode.KeypadEnter, "Keypad Enter" },
			{ KeyCode.KeypadEquals, "Keypad =" },
			{ KeyCode.UpArrow, "Up Arrow" }, { KeyCode.DownArrow, "Down Arrow" },
			{ KeyCode.RightArrow, "Right Arrow" }, { KeyCode.LeftArrow, "Left Arrow" },
			{ KeyCode.Insert, "Insert" }, { KeyCode.Home, "Home" },
			{ KeyCode.End, "End" }, { KeyCode.PageUp, "Page Up" }, { KeyCode.PageDown, "Page Down" },
			{ KeyCode.LeftShift, "Left Shift" }, { KeyCode.RightShift, "Right Shift" },
			{ KeyCode.LeftControl, "Left Ctrl" }, { KeyCode.RightControl, "Right Ctrl" },
			{ KeyCode.LeftAlt, "Left Alt" }, { KeyCode.RightAlt, "Right Alt" },
			{ KeyCode.LeftMeta, "Left Meta" }, { KeyCode.RightMeta, "Right Meta" },
			{ KeyCode.CapsLock, "Caps Lock" }, { KeyCode.Numlock, "Num Lock" },
			{ KeyCode.ScrollLock, "Scroll Lock" },
			{ KeyCode.Quote, "Quote" }, { KeyCode.Comma, "," }, { KeyCode.Minus, "-" },
			{ KeyCode.Period, "." }, { KeyCode.Slash, "/" }, { KeyCode.Semicolon, ";" },
			{ KeyCode.Equals, "=" }, { KeyCode.LeftBracket, "[" }, { KeyCode.Backslash, "\\" },
			{ KeyCode.RightBracket, "]" }, { KeyCode.BackQuote, "`" },
			{ KeyCode.F1, "F1" }, { KeyCode.F2, "F2" }, { KeyCode.F3, "F3" }, { KeyCode.F4, "F4" },
			{ KeyCode.F5, "F5" }, { KeyCode.F6, "F6" }, { KeyCode.F7, "F7" }, { KeyCode.F8, "F8" },
			{ KeyCode.F9, "F9" }, { KeyCode.F10, "F10" }, { KeyCode.F11, "F11" }, { KeyCode.F12, "F12" },
			{ KeyCode.Mouse0, "Mouse Left" }, { KeyCode.Mouse1, "Mouse Right" }, { KeyCode.Mouse2, "Mouse Middle" },
			{ KeyCode.Mouse3, "Mouse 4" }, { KeyCode.Mouse4, "Mouse 5" }, { KeyCode.Mouse5, "Mouse 6" }, { KeyCode.Mouse6, "Mouse 7" }
		};

		// Human-readable name for a KeyCode (or scroll pseudo-key) bound to a key chip
		public static void TickPreciseKeyLogging() // Only tick when necessary (for example, controls screen) (Community-Edit port)
		{
			for (int i = 0; i < keycodes.Length; i++)
			{
				keysPressed[i] = Input.GetKey((KeyCode)keycodes[i]);
			}
		}

		public static KeyCode GetFirstValidKeyCodePressed() // returns the first valid keycode pressed in the order provided in the enum (Community-Edit port)
		{
			KeyCode pressed = KeyCode.None;
			for (int i = 0; i < keysPressed.Length; ++i)
			{
				if (keysPressed[i]) { pressed = (KeyCode)keycodes[i]; break; }
			}
			return pressed;
		}

		public static void InitiatePreciseKeyLogging() // Community-Edit port
		{
			keycodes = GetKeyCodeValues();
			keysPressed = new bool[keycodes.Length];
		}

		static int[] keycodes = Array.Empty<int>();
		static bool[] keysPressed = Array.Empty<bool>();

		static int[] GetKeyCodeValues()
		{
			int[] keys = (int[])System.Enum.GetValues(typeof(KeyCode));
			int keyCount = 0;

			for (int i = 0; i < keys.Length; i++)
			{
				if (!(keys[i] >= 323 & keys[i] <= 509)) // removes unwanted mouse and joystick values (keeps only keyboard)
				{
					keyCount++;
				}
			}

			int[] validKeys = new int[keyCount];
			int j = 0;
			for (int i = 0; i < keys.Length; i++)
			{
				if (!(keys[i] >= 323 & keys[i] <= 509))
				{
					validKeys[j] = keys[i];
					j++;
				}
			}

			return validKeys;
		}

		public static string UintToKeyName(uint inputUint)
		{
			if (inputUint == KeyCodeScrollDown) return "Scroll Down";
			if (inputUint == KeyCodeScrollUp) return "Scroll Up";
			if ((KeyCode)inputUint == KeyCode.None) return "No Key";

			KeyCode keyCodeInput = (KeyCode)inputUint;
			if (KeysRenameMap.TryGetValue(keyCodeInput, out string correctName)) return correctName;
			return keyCodeInput.ToString();
		}

		// First key (in ValidInputKeys order) currently held, for capture UIs
		public static KeyCode GetKeyCodePressedThisFrame()
		{
			foreach (KeyCode k in ValidInputKeys)
			{
				if (k != KeyCode.None && IsKeyHeld(k)) return k;
			}
			return KeyCode.None;
		}

		public static Camera WorldCam
		{
			get
			{
				if (_worldCam == null) _worldCam = Camera.main;
				return _worldCam;
			}
		}

		public static Vector2 MousePosWorld
		{
			get
			{
				if (Time.frameCount != prevWorldMouseFrame)
				{
					prevWorldMousePos = WorldCam.ScreenToWorldPoint(MousePos);
					prevWorldMouseFrame = Time.frameCount;
				}

				return prevWorldMousePos;
			}
		}

		public static bool ShiftIsHeld => IsKeyHeld(KeyCode.LeftShift) || IsKeyHeld(KeyCode.RightShift);
		public static bool CtrlIsHeld => IsKeyHeld(KeyCode.LeftControl) || IsKeyHeld(KeyCode.RightControl);
		public static bool AltIsHeld => IsKeyHeld(KeyCode.LeftAlt) || IsKeyHeld(KeyCode.RightAlt);
		public static bool RightAltIsHeld => IsKeyHeld(KeyCode.RightAlt); // Community-Edit port (lock mode shortcut)

		// So we can lock the game in place for good wiring testing (users) (Community-Edit port)
		public static bool LockMode = false;

		public static bool IsKeyDownThisFrame(KeyCode key) => InputSource.IsKeyDownThisFrame(key);
		public static bool IsKeyUpThisFrame(KeyCode key) => InputSource.IsKeyUpThisFrame(key);
		public static bool IsKeyHeld(KeyCode key) => InputSource.IsKeyHeld(key);

		public static bool IsMouseInGameWindow()
		{
			Vector2 mousePos = MousePos;
			return mousePos.x >= 0 && mousePos.y >= 0 && mousePos.x < Screen.width && mousePos.y < Screen.height;
		}

		public static bool MouseInBounds_ScreenSpace(Vector2 centre, Vector2 size)
		{
			if (!Application.isPlaying) return false;
			Vector2 offset = MousePos - centre;
			return Mathf.Abs(offset.x) < size.x / 2 && Mathf.Abs(offset.y) < size.y / 2;
		}

		public static bool MouseInBounds_ScreenSpace(Bounds2D bounds)
		{
			if (!Application.isPlaying) return false;
			return bounds.PointInBounds(MousePos);
		}

		public static bool MouseInPoint_ScreenSpace(Vector2 centre, float radius)
		{
			if (!Application.isPlaying) return false;
			Vector2 offset = MousePos - centre;
			return offset.sqrMagnitude < radius * radius;
		}

		public static bool MouseInsidePoint_World(Vector2 centre, float radius)
		{
			if (!Application.isPlaying) return false;
			Vector2 offset = MousePosWorld - centre;
			return offset.sqrMagnitude < radius * radius;
		}

		public static bool MouseInsideBounds_World(Vector2 centre, Vector2 size)
		{
			if (!Application.isPlaying) return false;
			Vector2 offset = MousePosWorld - centre;
			return Mathf.Abs(offset.x) < size.x / 2 && Mathf.Abs(offset.y) < size.y / 2;
		}

		public static bool MouseInsideBounds_World(Bounds2D bounds)
		{
			if (!Application.isPlaying) return false;
			return bounds.PointInBounds(MousePosWorld);
		}

		public static bool IsMouseHeld(MouseButton button)
		{
			if (!Application.isPlaying) return false;
			return InputSource.IsMouseHeld(button);
		}

		// Check if mouse button was pressed this frame. Optionally consume the event, so it will return false for other callers this frame.
		public static bool IsMouseDownThisFrame(MouseButton button, bool consumeEvent = false)
		{
			if (!Application.isPlaying) return false;
			if (MouseDownEventIsConsumed(button)) return false;

			if (consumeEvent)
			{
				ConsumeMouseButtonDownEvent(button);
			}

			return InputSource.IsMouseDownThisFrame(button);
		}


		// Check if any mouse button was pressed this frame, even if the event was consumed.
		public static bool IsAnyMouseButtonDownThisFrame_IgnoreConsumed()
		{
			if (!Application.isPlaying) return false;
			return InputSource.IsMouseDownThisFrame(MouseButton.Left) || InputSource.IsMouseDownThisFrame(MouseButton.Right) || InputSource.IsMouseDownThisFrame(MouseButton.Middle);
		}

		// Consume mouse down event (the mouse event will report false on all subsequent calls this frame)
		public static void ConsumeMouseButtonDownEvent(MouseButton button)
		{
			if (button == MouseButton.Left)
			{
				leftMouseDownConsumeFrame = Time.frameCount;
			}
			else if (button == MouseButton.Right)
			{
				rightMouseDownConsumeFrame = Time.frameCount;
			}
			else if (button == MouseButton.Middle)
			{
				middleMouseDownConsumeFrame = Time.frameCount;
			}
		}

		static bool MouseDownEventIsConsumed(MouseButton button)
		{
			int lastConsumedFrame = button switch
			{
				MouseButton.Left => leftMouseDownConsumeFrame,
				MouseButton.Right => rightMouseDownConsumeFrame,
				MouseButton.Middle => middleMouseDownConsumeFrame,
				_ => -1
			};
			return Time.frameCount == lastConsumedFrame;
		}

		public static bool IsMouseUpThisFrame(MouseButton button)
		{
			if (!Application.isPlaying) return false;
			return InputSource.IsMouseUpThisFrame(button);
		}

		public static void CopyToClipboard(string s) => GUIUtility.systemCopyBuffer = s;
		public static string GetClipboardContents() => GUIUtility.systemCopyBuffer;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		static void Reset()
		{
			_worldCam = null;
			prevWorldMouseFrame = -1;
			leftMouseDownConsumeFrame = -1;
			rightMouseDownConsumeFrame = -1;
			middleMouseDownConsumeFrame = -1;
			InputSource = new UnityInputSource();
		}
	}
}