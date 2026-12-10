using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DLS.Description
{
	public static class UnsavedChangeDetector
	{
		const float Epsilon = 0.0001f;

		// Direct allocation-free structural comparison matching the serialized JSON semantics
		// (Vector2 rounded to 5 decimals / epsilon tolerance, Color alpha serialized as 1).
		public static bool AreEquivalent(ChipDescription a, ChipDescription b)
		{
			if (ReferenceEquals(a, b)) return true;
			if (a == null || b == null) return false;

			if (!string.Equals(a.DLSVersion, b.DLSVersion, StringComparison.Ordinal)) return false;
			if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)) return false;
			if (a.NameLocation != b.NameLocation) return false;
			if (a.ChipType != b.ChipType) return false;
			if (!VecApprox(a.Size, b.Size)) return false;
			if (!ColorApprox(a.Colour, b.Colour)) return false;
			// face / LocalOffset only mean something for custom layouts (SubChipInstance ignores them otherwise).
			// Comparing them unconditionally flagged every chip from an upstream-format save (face missing -> 0,
			// rebuilt description -> 1/3) as having unsaved changes.
			bool compareLayout = a.HasCustomLayout || b.HasCustomLayout;
			if (!PinsEqual(a.InputPins, b.InputPins, compareLayout)) return false;
			if (!PinsEqual(a.OutputPins, b.OutputPins, compareLayout)) return false;
			if (!SubChipsEqual(a.SubChips, b.SubChips)) return false;
			if (!WiresEqual(a.Wires, b.Wires)) return false;
			if (!DisplaysEqual(a.Displays, b.Displays)) return false;
			if (a.HasCustomLayout != b.HasCustomLayout) return false; // Community-Edit port (moving pins)

			return true;
		}

		static bool FloatApprox(float x, float y) => Math.Abs(x - y) < Epsilon;
		static bool VecApprox(Vector2 a, Vector2 b) => Math.Abs(a.x - b.x) < Epsilon && Math.Abs(a.y - b.y) < Epsilon;

		// ColorConverter always writes alpha = 1
		static bool ColorApprox(Color a, Color b) =>
			FloatApprox(a.r, b.r) && FloatApprox(a.g, b.g) && FloatApprox(a.b, b.b);

		static bool PinsEqual(PinDescription[] a, PinDescription[] b, bool compareLayout)
		{
			if (ReferenceEquals(a, b)) return true;
			if (a == null || b == null || a.Length != b.Length) return false;

			for (int i = 0; i < a.Length; i++)
			{
				ref readonly PinDescription pa = ref a[i];
				ref readonly PinDescription pb = ref b[i];
				if (pa.ID != pb.ID || pa.BitCount != pb.BitCount || pa.Colour != pb.Colour || pa.ValueDisplayMode != pb.ValueDisplayMode) return false;
				if (!string.Equals(pa.Name, pb.Name, StringComparison.Ordinal)) return false;
				if (!VecApprox(pa.Position, pb.Position)) return false;
				if (compareLayout && (pa.face != pb.face || !FloatApprox(pa.LocalOffset, pb.LocalOffset))) return false; // Community-Edit port (moving pins)
			}
			return true;
		}

		static bool SubChipsEqual(SubChipDescription[] a, SubChipDescription[] b)
		{
			if (ReferenceEquals(a, b)) return true;
			if (a == null || b == null || a.Length != b.Length) return false;

			for (int i = 0; i < a.Length; i++)
			{
				ref readonly SubChipDescription sa = ref a[i];
				ref readonly SubChipDescription sb = ref b[i];
				if (sa.ID != sb.ID) return false;
				if (!string.Equals(sa.Name, sb.Name, StringComparison.Ordinal)) return false;
				if (!string.Equals(sa.Label, sb.Label, StringComparison.Ordinal)) return false;
				if (!VecApprox(sa.Position, sb.Position)) return false;
				if (!OutputPinColsEqual(sa.OutputPinColourInfo, sb.OutputPinColourInfo)) return false;
				if (!UIntArraysEqual(sa.InternalData, sb.InternalData)) return false;
			}
			return true;
		}

		static bool OutputPinColsEqual(OutputPinColourInfo[] a, OutputPinColourInfo[] b)
		{
			if (ReferenceEquals(a, b)) return true;
			if (a == null || b == null || a.Length != b.Length) return false;

			for (int i = 0; i < a.Length; i++)
			{
				if (a[i].PinID != b[i].PinID || a[i].PinColour != b[i].PinColour) return false;
			}
			return true;
		}

		static bool UIntArraysEqual(uint[] a, uint[] b)
		{
			if (ReferenceEquals(a, b)) return true;
			if (a == null || b == null || a.Length != b.Length) return false;

			for (int i = 0; i < a.Length; i++)
			{
				if (a[i] != b[i]) return false;
			}
			return true;
		}

		static bool WiresEqual(WireDescription[] a, WireDescription[] b)
		{
			if (ReferenceEquals(a, b)) return true;
			if (a == null || b == null || a.Length != b.Length) return false;

			for (int i = 0; i < a.Length; i++)
			{
				ref readonly WireDescription wa = ref a[i];
				ref readonly WireDescription wb = ref b[i];
				if (!PinAddress.Equals(wa.SourcePinAddress, wb.SourcePinAddress)) return false;
				if (!PinAddress.Equals(wa.TargetPinAddress, wb.TargetPinAddress)) return false;
				if (wa.ConnectionType != wb.ConnectionType) return false;
				if (wa.ConnectedWireIndex != wb.ConnectedWireIndex) return false;
				if (wa.ConnectedWireSegmentIndex != wb.ConnectedWireSegmentIndex) return false;

				Vector2[] pa = wa.Points;
				Vector2[] pb = wb.Points;
				if (ReferenceEquals(pa, pb)) continue;
				if (pa == null || pb == null || pa.Length != pb.Length) return false;
				for (int j = 0; j < pa.Length; j++)
				{
					if (!VecApprox(pa[j], pb[j])) return false;
				}
			}
			return true;
		}

		static bool DisplaysEqual(DisplayDescription[] a, DisplayDescription[] b)
		{
			if (ReferenceEquals(a, b)) return true;
			if (a == null || b == null || a.Length != b.Length) return false;

			for (int i = 0; i < a.Length; i++)
			{
				ref readonly DisplayDescription da = ref a[i];
				ref readonly DisplayDescription db = ref b[i];
				if (da.SubChipID != db.SubChipID) return false;
				if (!FloatApprox(da.Scale, db.Scale)) return false;
				if (!VecApprox(da.Position, db.Position)) return false;
			}
			return true;
		}

		// Test if two json strings are equivalent.
		// Unlike directly comparing the strings, this ignores things like formatting and comments.
		// It also uses an approximate comparison for float values.
		public static bool IsEquivalentJson(string jsonA, string jsonB)
		{
			if (string.Equals(jsonA, jsonB, StringComparison.Ordinal)) return true;
			try
			{
				JToken tokenA = JsonConvert.DeserializeObject<JToken>(jsonA);
				JToken tokenB = JsonConvert.DeserializeObject<JToken>(jsonB);
				return IsEquivalentToken(tokenA, tokenB);
			}
			catch (Exception)
			{
				return false;
			}
		}

		static bool IsEquivalentToken(JToken tokenA, JToken tokenB)
		{
			if (tokenA == null && tokenB == null) return true;
			if (tokenA == null || tokenB == null) return false;
			if (tokenA.Type != tokenB.Type) return false;

			return tokenA.Type switch
			{
				JTokenType.Object => IsEquivalentObject((JObject)tokenA, (JObject)tokenB),
				JTokenType.Array => IsEquivalentArray((JArray)tokenA, (JArray)tokenB),
				JTokenType.Float => Math.Abs((float)tokenA - (float)tokenB) < Epsilon,
				JTokenType.Comment => true,
				_ => JToken.DeepEquals(tokenA, tokenB)
			};
		}

		static bool IsEquivalentArray(JArray arrayA, JArray arrayB)
		{
			if (arrayA.Count != arrayB.Count) return false;

			for (int i = 0; i < arrayA.Count; i++)
			{
				if (!IsEquivalentToken(arrayA[i], arrayB[i])) return false;
			}

			return true;
		}

		static bool IsEquivalentObject(JObject objA, JObject objB)
		{
			if (objA.Count != objB.Count) return false;

			foreach (JProperty propertyA in objA.Properties())
			{
				if (!objB.TryGetValue(propertyA.Name, out JToken valueB)) return false;
				if (!IsEquivalentToken(propertyA.Value, valueB)) return false;
			}

			return true;
		}
	}
}