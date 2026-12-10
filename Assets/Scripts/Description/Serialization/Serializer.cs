using System;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

namespace DLS.Description
{
	public static class Serializer
	{
		static readonly JsonSerializerSettings CachedSettings = CreateSerializationSettings();
		[ThreadStatic] static JsonSerializer threadSerializer;
		static JsonSerializer CachedSerializer => threadSerializer ??= JsonSerializer.Create(CachedSettings);

		public static string SerializeAppSettings(AppSettings settings) => Serialize(settings);
		public static string SerializeShortcutSettings(ShortcutSettings shortcutSettings) => Serialize(shortcutSettings); // Community-Edit port
		public static string SerializeChipDescription(ChipDescription description) => Serialize(description);
		public static string SerializeProjectDescription(ProjectDescription description) => Serialize(description);

		public static AppSettings DeserializeAppSettings(string settingsString) => Deserialize<AppSettings>(settingsString);
		public static ShortcutSettings DeserializeShortcutSettings(string settingString) => Deserialize<ShortcutSettings>(settingString); // Community-Edit port
		public static ChipDescription DeserializeChipDescription(string serializedDescription) => Deserialize<ChipDescription>(serializedDescription);
		public static ProjectDescription DeserializeProjectDescription(string serializedDescription) => Deserialize<ProjectDescription>(serializedDescription);

		public static AppSettings DeserializeAppSettingsFromFile(string path) => DeserializeFromFile<AppSettings>(path);
		public static ChipDescription DeserializeChipDescriptionFromFile(string path) => DeserializeFromFile<ChipDescription>(path);
		public static ProjectDescription DeserializeProjectDescriptionFromFile(string path) => DeserializeFromFile<ProjectDescription>(path);

		public static void SerializeToFile(object obj, string path)
		{
			string dir = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

			// Serialize into a temp file first, then swap it in. Streaming straight into the target truncated it before
			// writing began, so an exception mid-serialization (or a crash) left a half-written, unloadable save.
			string tmpPath = path + ".tmp";
			try
			{
				// No BOM (Encoding.UTF8 writes EF BB BF): matches upstream output and keeps files readable by external JSON tools
				using (StreamWriter streamWriter = new(tmpPath, false, new UTF8Encoding(false), 16384))
				{
					SerializeToTextWriter(obj, streamWriter);
				}
			}
			catch
			{
				TryDelete(tmpPath);
				throw;
			}

			ReplaceFile(tmpPath, path);
		}

		static void ReplaceFile(string tmpPath, string path)
		{
			if (!File.Exists(path))
			{
				File.Move(tmpPath, path);
				return;
			}

			try
			{
				File.Replace(tmpPath, path, null); // atomic where the filesystem supports it
			}
			catch (Exception e) when (e is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
			{
				// Filesystems without replace support: the complete new file already exists, so a copy is still safe
				File.Copy(tmpPath, path, true);
				TryDelete(tmpPath);
			}
		}

		static void TryDelete(string path)
		{
			try
			{
				if (File.Exists(path)) File.Delete(path);
			}
			catch
			{
				// best effort: a stray .tmp file is harmless (chips are loaded by name, never by directory scan)
			}
		}

		static JsonSerializerSettings CreateSerializationSettings()
		{
			JsonSerializerSettings settings = new();
			settings.Converters.Add(new Vector2Converter());
			settings.Converters.Add(new ColorConverter());
			settings.Converters.Add(new DateTimeConverter());
			return settings;
		}

		static void SerializeToTextWriter(object obj, TextWriter textWriter)
		{
			using CustomJsonTextWriter writer = new(textWriter);
			writer.CloseOutput = false;
			writer.Formatting = Formatting.Indented;
			writer.Indentation = 2;
			writer.IndentChar = ' ';
			CachedSerializer.Serialize(writer, obj);
		}

		static string Serialize(object obj)
		{
			using StringWriter stringWriter = new(new StringBuilder(4096), CultureInfo.InvariantCulture);
			SerializeToTextWriter(obj, stringWriter);
			return stringWriter.ToString();
		}

		static T Deserialize<T>(string s)
		{
			try
			{
				using StringReader stringReader = new(s);
				using JsonTextReader reader = new(stringReader);
				return CachedSerializer.Deserialize<T>(reader);
			}
			catch (JsonException e)
			{
				Debug.LogError(e);
				return default;
			}
		}

		static T DeserializeFromFile<T>(string path)
		{
			try
			{
				using StreamReader streamReader = new(path, Encoding.UTF8, true, 16384);
				using JsonTextReader reader = new(streamReader);
				return CachedSerializer.Deserialize<T>(reader);
			}
			catch (JsonException e)
			{
				Debug.LogError(e);
				return default;
			}
		}

		sealed class Vector2Converter : JsonConverter<Vector2>
		{
			public override void WriteJson(JsonWriter writer, Vector2 value, JsonSerializer serializer)
			{
				const int digitCount = 5;
				writer.WriteStartObject();

				writer.WritePropertyName("x");
				writer.WriteValue(Math.Round(value.x, digitCount));

				writer.WritePropertyName("y");
				writer.WriteValue(Math.Round(value.y, digitCount));

				writer.WriteEndObject();
			}

			public override Vector2 ReadJson(JsonReader reader, Type objectType, Vector2 existingValue, bool hasExistingValue, JsonSerializer serializer)
			{
				if (reader.TokenType != JsonToken.StartObject)
				{
					throw new JsonSerializationException($"Expected StartObject for Vector2, got {reader.TokenType}");
				}

				float x = 0f;
				float y = 0f;

				while (reader.Read())
				{
					if (reader.TokenType == JsonToken.EndObject)
					{
						return new Vector2(x, y);
					}

					if (reader.TokenType == JsonToken.PropertyName)
					{
						string prop = (string)reader.Value;
						if (!reader.Read()) break;

						if (prop == "x") x = ReadFloatToken(reader);
						else if (prop == "y") y = ReadFloatToken(reader);
						else reader.Skip();
					}
				}

				return new Vector2(x, y);
			}
		}

		sealed class ColorConverter : JsonConverter<Color>
		{
			public override void WriteJson(JsonWriter writer, Color value, JsonSerializer serializer)
			{
				writer.WriteStartObject();

				writer.WritePropertyName("r");
				writer.WriteValue(value.r);

				writer.WritePropertyName("g");
				writer.WriteValue(value.g);

				writer.WritePropertyName("b");
				writer.WriteValue(value.b);

				writer.WritePropertyName("a");
				writer.WriteValue(1);

				writer.WriteEndObject();
			}

			public override Color ReadJson(JsonReader reader, Type objectType, Color existingValue, bool hasExistingValue, JsonSerializer serializer)
			{
				if (reader.TokenType != JsonToken.StartObject)
				{
					throw new JsonSerializationException($"Expected StartObject for Color, got {reader.TokenType}");
				}

				float r = 0f, g = 0f, b = 0f, a = 1f;

				while (reader.Read())
				{
					if (reader.TokenType == JsonToken.EndObject)
					{
						return new Color(r, g, b, a);
					}

					if (reader.TokenType == JsonToken.PropertyName)
					{
						string prop = (string)reader.Value;
						if (!reader.Read()) break;

						if (prop == "r") r = ReadFloatToken(reader);
						else if (prop == "g") g = ReadFloatToken(reader);
						else if (prop == "b") b = ReadFloatToken(reader);
						else if (prop == "a") a = ReadFloatToken(reader);
						else reader.Skip();
					}
				}

				return new Color(r, g, b, a);
			}
		}

		static float ReadFloatToken(JsonReader reader)
		{
			object val = reader.Value;
			if (val is double d) return (float)d;
			if (val is long l) return l;
			if (val is float f) return f;
			if (val is int i) return i;
			if (val is decimal m) return (float)m;
			return val != null ? Convert.ToSingle(val, CultureInfo.InvariantCulture) : 0f;
		}

		public class DateTimeConverter : JsonConverter<DateTime>
		{
			const string DateFormat = "yyyy-MM-ddTHH:mm:ss.fffK"; // ISO 8601

			public override void WriteJson(JsonWriter writer, DateTime value, JsonSerializer serializer)
			{
				string formattedDate = value.ToString(DateFormat, CultureInfo.InvariantCulture);
				writer.WriteValue(formattedDate);
			}

			public override DateTime ReadJson(JsonReader reader, Type objectType, DateTime existingValue, bool hasExistingValue, JsonSerializer serializer)
			{
				if (reader.Value is DateTime dt) return dt;
				if (reader.Value is string s) return DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
				return Convert.ToDateTime(reader.Value, CultureInfo.InvariantCulture);
			}
		}

		sealed class CustomJsonTextWriter : JsonTextWriter
		{
			int arrayDepth;

			public CustomJsonTextWriter(TextWriter textWriter) : base(textWriter)
			{
			}

			public override void WriteStartArray()
			{
				arrayDepth++;
				base.WriteStartArray();
			}

			public override void WriteEndArray()
			{
				base.WriteEndArray();
				arrayDepth--;
			}

			protected override void WriteIndent()
			{
				// Skip indenting within nested arrays
				if (arrayDepth > 1) return;

				base.WriteIndent();
			}

			protected override void WriteIndentSpace()
			{
				// Don't add extra spaces in arrays
				if (arrayDepth > 0) return;

				base.WriteIndentSpace();
			}
		}
	}
}