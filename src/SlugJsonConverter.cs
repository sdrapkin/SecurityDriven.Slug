using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SecurityDriven.Slug
{
	/// <summary>
	/// Converts <see cref="Slug"/> values to and from JSON strings and property names.
	/// </summary>
	public sealed class SlugJsonConverter : JsonConverter<Slug>
	{
		/// <summary>
		/// Reads a <see cref="Slug"/> value from JSON.
		/// </summary>
		/// <param name="reader">The UTF-8 JSON reader.</param>
		/// <param name="typeToConvert">The type of object to convert.</param>
		/// <param name="options">The JSON serialization options.</param>
		/// <returns>The deserialized <see cref="Slug"/> value.</returns>
		/// <exception cref="JsonException">The JSON token is not a string.</exception>
		public override Slug Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
		{
			if (reader.TokenType != JsonTokenType.String)
			{
				throw new JsonException($"Expected a JSON string for {nameof(Slug)}.");
			}

			return ReadCore(ref reader);
		}

		/// <summary>
		/// Writes a <see cref="Slug"/> as a JSON string.
		/// </summary>
		/// <param name="writer">The JSON writer to use.</param>
		/// <param name="value">The slug to write.</param>
		/// <param name="options">The options used to serialize the slug.</param>
		public override void Write(Utf8JsonWriter writer, Slug value, JsonSerializerOptions options) =>
			writer.WriteStringValue(value.AsUtf8());

		/// <summary>
		/// Reads a JSON property name and converts it to a <see cref="Slug"/>.
		/// </summary>
		/// <param name="reader">The reader positioned at the JSON property name.</param>
		/// <param name="typeToConvert">The type to convert.</param>
		/// <param name="options">The options to use during deserialization.</param>
		/// <returns>The converted <see cref="Slug"/>.</returns>
		/// <exception cref="JsonException">Thrown when the reader is not positioned at a JSON property name.</exception>
		public override Slug ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
		{
			if (reader.TokenType != JsonTokenType.PropertyName)
			{
				throw new JsonException($"Expected a JSON property name for {nameof(Slug)}.");
			}

			return ReadCore(ref reader);
		}

		/// <summary>
		///Writes a <see cref="Slug"/> as a JSON property name.
		/// </summary>
		/// <param name="writer">The writer to which the property name is written.</param>
		/// <param name="value">The slug to write as the property name.</param>
		/// <param name="options">The options to use for serialization.</param>
		public override void WriteAsPropertyName(Utf8JsonWriter writer, Slug value, JsonSerializerOptions options) =>
			writer.WritePropertyName(value.AsUtf8());

		static Slug ReadCore(ref Utf8JsonReader reader)
		{
			if (!reader.ValueIsEscaped)
			{
				if (!reader.HasValueSequence)
				{
					if (Slug.TryParse(reader.ValueSpan, out Slug id))
					{
						return id;
					}
				}
				else if (reader.ValueSequence.Length == Slug.Length)
				{
					Span<byte> utf8 = stackalloc byte[Slug.Length];
					reader.ValueSequence.CopyTo(utf8);
					if (Slug.TryParse(utf8, out Slug id))
					{
						return id;
					}
				}
			}
			else
			{
				// Longest valid escaped 16-byte ASCII JSON string is 16 * 6 = 96 bytes ("\u00XX" per char).
				long rawLen = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
				if (rawLen is >= Slug.Length and <= Slug.Length * 6)
				{
					Span<byte> utf8 = stackalloc byte[Slug.Length * 6];
					int written;
					try
					{
						written = reader.CopyString(utf8);
					}
					catch (InvalidOperationException ex)
					{
						throw new JsonException($"Invalid {nameof(Slug)} value.", ex);
					}

					if (Slug.TryParse(utf8[..written], out Slug id))
					{
						return id;
					}
				}
			}

			throw new JsonException($"Invalid {nameof(Slug)} value.");
		}//ReadCore
	}//SlugJsonConverter class
}//ns
