using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Seb.Vis.Text.Rendering.Helpers;
using UnityEngine;

namespace Seb.Vis.Text.FontLoading
{
	// Contains the raw data loaded from a TrueType font file.
	public class FontData
	{
		const int AsciiCount = 128;
		readonly Glyph[] asciiLookup;
		readonly Dictionary<uint, Glyph> glyphLookup;
		public readonly bool IsMonospaced;
		public readonly float MonospacedAdvanceWidth;
		public readonly float CapHeightM;
		public Glyph MissingGlyph;

		public FontData(FontParser.GlyphRaw[] rawGlyphs, int unitsPerEm, bool isMono)
		{
			IsMonospaced = isMono;
			float emScale = 1f / unitsPerEm;

			Glyphs = new Glyph[rawGlyphs.Length];
			for (int i = 0; i < Glyphs.Length; i++)
			{
				Glyphs[i] = CreateFromRawGlyph(rawGlyphs[i], emScale);
			}

			MonospacedAdvanceWidth = Glyphs[0].AdvanceWidth;

			asciiLookup = new Glyph[AsciiCount];
			glyphLookup = new Dictionary<uint, Glyph>(Glyphs.Length);

			foreach (Glyph c in Glyphs)
			{
				if (c == null) continue;
				glyphLookup.Add(c.UnicodeValue, c);
				if (c.UnicodeValue < AsciiCount) asciiLookup[c.UnicodeValue] = c;
				if (c.GlyphIndex == 0) MissingGlyph = c;
			}

			if (MissingGlyph == null) throw new Exception("No missing character glyph provided!");

			// Cache 'M' glyph height in em units (matches CreateTextLayout("M").Size.y exactly)
			Glyph mGlyph = asciiLookup['M'] ?? MissingGlyph;
			CapHeightM = Mathf.Max(0f, mGlyph.TopRight.y) - Mathf.Min(0f, mGlyph.BottomLeft.y);
		}

		public Glyph[] Glyphs { get; }

		static Glyph CreateFromRawGlyph(FontParser.GlyphRaw raw, float emScale)
		{
			Vector2 bottomLeft = new Vector2(raw.MinX, raw.MinY) * emScale;
			Vector2 topRight = new Vector2(raw.MaxX, raw.MaxY) * emScale;

			Glyph glyph = new()
			{
				UnicodeValue = raw.UnicodeValue,
				GlyphIndex = raw.GlyphIndex,
				AdvanceWidth = raw.AdvanceWidth * emScale,
				LeftSideBearing = raw.LeftSideBearing * emScale,
				Contours = GlyphHelper.ProcessContours(raw.ContourEndIndices, raw.Points, emScale),
				BottomLeft = bottomLeft,
				TopRight = topRight,
				Centre = (bottomLeft + topRight) * 0.5f,
				Size = topRight - bottomLeft
			};
			return glyph;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool TryGetGlyph(uint unicode, out Glyph glyph)
		{
			if (unicode < AsciiCount)
			{
				glyph = asciiLookup[unicode];
				if (glyph != null) return true;
				glyph = MissingGlyph;
				return false;
			}

			bool found = glyphLookup.TryGetValue(unicode, out glyph);
			if (!found) glyph = MissingGlyph;
			return found;
		}
	}

	// Glyph data
	// All positions/sizes in Em units (arbitrary unit independent of font size).
	public class Glyph
	{
		public float AdvanceWidth;

		// Bounds and advance info (in Em units)
		public Vector2 BottomLeft;
		public Vector2 Centre;
		public Vector2[][] Contours;
		public uint GlyphIndex;
		public float LeftSideBearing;
		public Vector2 Size;
		public Vector2 TopRight;
		public uint UnicodeValue;

		public int NumContours => Contours.Length;
	}
}