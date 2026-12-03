using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace SecurityDriven.Slug
{
	/// <summary>
	/// Converts between <see cref="Slug" />, <see cref="string" />, and <see cref="Guid" /> values.
	/// </summary>
	/// <remarks>Supports conversion from strings and GUIDs and conversion to strings and GUIDs.</remarks>
	public sealed class SlugTypeConverter : TypeConverter
	{
		/// <summary>
		/// Determines whether this converter can convert an object of the specified source type.
		/// </summary>
		/// <param name="context">The format context.</param>
		/// <param name="sourceType">The type to convert from.</param>
		/// <returns><see langword="true"/> if the source type is <see cref="string"/> or <see cref="Guid"/>, or the base converter
		/// supports it; otherwise, <see langword="false"/>.</returns>
		public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType) =>
			sourceType == typeof(string) ||
			sourceType == typeof(Guid) ||
			base.CanConvertFrom(context, sourceType);

		/// <summary>
		/// Converts a supported value to a slug.
		/// </summary>
		/// <remarks>String values are parsed as slugs, Guid values are converted to slugs, and unsupported values are
		/// passed to the base converter.</remarks>
		/// <param name="context">An object that provides a format context.</param>
		/// <param name="culture">The culture to use for the conversion.</param>
		/// <param name="value">The value to convert.</param>
		/// <returns>A slug parsed from a string or created from a GUID.</returns>
		public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value) =>
			value switch
			{
				string s => Slug.Parse(s),
				Guid g => Slug.FromGuid(g),
				_ => base.ConvertFrom(context, culture, value)
			};

		/// <summary>
		/// Determines whether this converter can convert an object to the specified destination type.
		/// </summary>
		/// <remarks>Supports conversion to <see cref="T:System.String"/> and <see cref="T:System.Guid"/>, in addition
		/// to types supported by the base converter.</remarks>
		/// <param name="context">An optional context that provides information about the conversion environment.</param>
		/// <param name="destinationType">The type to which conversion is supported.</param>
		/// <returns><see langword="true"/> if conversion to the destination type is supported; otherwise, <see langword="false"/>.</returns>
		public override bool CanConvertTo(ITypeDescriptorContext? context, [NotNullWhen(true)] Type? destinationType) =>
			destinationType == typeof(string) ||
			destinationType == typeof(Guid) ||
			base.CanConvertTo(context, destinationType);

		/// <summary>
		/// Converts a Slug to a string or Guid, or uses the base converter for other conversions.
		/// </summary>
		/// <remarks>Returns a string representation or Guid when destinationType is System.String or System.Guid,
		/// respectively.</remarks>
		/// <param name="context">An optional context that provides information about the design-time environment.</param>
		/// <param name="culture">An optional culture to use in the conversion.</param>
		/// <param name="value">The object to convert.</param>
		/// <param name="destinationType">The type to convert the value to.</param>
		/// <returns>The converted value.</returns>
		public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
		{
			if (value is Slug id)
			{
				if (destinationType == typeof(string)) return id.ToString();
				if (destinationType == typeof(Guid)) return id.Guid;
			}

			return base.ConvertTo(context, culture, value, destinationType);
		}
	}//SlugTypeConverter class
}//ns
