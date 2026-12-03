using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace SecurityDriven.Slug
{
	/// <summary>A high-performance, 16-character, 16-byte, zero-allocation, Guid-convertible Base57 ID generator for .NET.</summary>
	[DebuggerDisplay("{DebuggerDisplay,nq}")]
	[JsonConverter(typeof(SlugJsonConverter))]
	[TypeConverter(typeof(SlugTypeConverter))]
	[StructLayout(LayoutKind.Sequential)]
	public readonly struct Slug :
		IEquatable<Slug>,
		IComparable<Slug>,
		IComparable,
		ISpanParsable<Slug>,
		IUtf8SpanParsable<Slug>,
		ISpanFormattable,
		IUtf8SpanFormattable,
		IComparisonOperators<Slug, Slug, bool>,
		IMinMaxValue<Slug>
	{
		/// <summary>
		/// The fixed character and byte length of every <see cref="Slug"/> (16).
		/// </summary>
		public const int Length = 16;

		/// <summary>
		/// The Base57 radix (57).
		/// </summary>
		public const int Radix = 57;

		/// <summary>
		/// The 57-character persistent alphabet: ASCII alphanumerics (<c>0-9A-Za-z</c>)
		/// excluding the five visually ambiguous characters <c>I</c>, <c>l</c>, <c>0</c>, <c>O</c>, and <c>o</c>.
		/// </summary>
		public const string Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz";

		/// <summary>
		/// The UTF-8 / ASCII byte representation of <see cref="Alphabet"/>, backed by read-only static data.
		/// </summary>
		public static ReadOnlySpan<byte> Utf8Alphabet => "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz"u8;

		const int BufferPairs = 128; // 2 KB per thread = 128 IDs per CSPRNG call
		const ulong MinHalf = 0x31313131_31313131UL; // 8x '1' (endian-palindromic)
		const ulong MaxHalf = 0x7A7A7A7A_7A7A7A7AUL; // 8x 'z' (endian-palindromic)

		// Stores bytes [0..7] and [8..15] in native memory order so the 16-byte memory image
		// of Slug is always the exact 16 UTF-8 / ASCII bytes on all architectures, while allowing
		// RyuJIT full 2-register scalar promotion.
		readonly ulong _lo;
		readonly ulong _hi;

		/// <summary>The minimum valid <see cref="Slug"/> in ordinal sort order (<c>"1111111111111111"</c>).</summary>
		/// <remarks>
		/// <see cref="MinValue"/> is the smallest <b>valid</b> <see cref="Slug"/> (whereas uninitialized <c>default(Slug)</c>
		/// sorts before <see cref="MinValue"/>).
		/// </remarks>
		public static Slug MinValue => new(MinHalf, MinHalf);

		/// <summary>The maximum valid <see cref="Slug"/> in ordinal sort order (<c>"zzzzzzzzzzzzzzzz"</c>).</summary>
		public static Slug MaxValue => new(MaxHalf, MaxHalf);

		[StructLayout(LayoutKind.Sequential)]
		readonly struct EntropyPair(ulong w0, ulong w1)
		{
			public readonly ulong W0 = w0;
			public readonly ulong W1 = w1;

			public void Deconstruct(out ulong w0, out ulong w1)
			{
				w0 = W0;
				w1 = W1;
			}
		}

		[InlineArray(BufferPairs)]
		struct PairBuffer
		{
			EntropyPair _element0;
		}

		sealed class ThreadState
		{
			public int Index;
			public PairBuffer Buffer;
		}

		[ThreadStatic]
		static ThreadState? s_state;

		// High-nibble selector: bits 0..4 map high nibbles 3..7 ('0'..'z' block);
		// bit 5 (0x20) marks all other high nibbles (0..2, 8..15) as unconditionally invalid.
		static Vector128<byte> HiErrorTable => Vector128.Create(
			(byte)0x20, 0x20, 0x20, 0x01, 0x02, 0x04, 0x08, 0x10,
			0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20);

		// Low-nibble error mask for Base57: bit (hi - 3) is set iff ((hi << 4) | lo) is invalid;
		// bit 5 (0x20) is always set so any invalid high nibble produces a non-zero intersection.
		static Vector128<byte> LoErrorTable => Vector128.Create(
			(byte)0x2B, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20,
			0x20, 0x22, 0x21, 0x35, 0x3D, 0x35, 0x35, 0x3F);

		// Self-inverse byte permutation between big-endian RFC 9562 byte order and
		// System.Guid's little-endian in-memory field layout (_a: int32, _b: int16, _c: int16, _d.._k: 8 bytes).
		// Dead-code eliminated by the JIT on big-endian systems.
		static Vector128<byte> LittleEndianGuidShuffleMask => Vector128.Create(
			(byte)3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15);

		string DebuggerDisplay => IsEmpty ? "<uninitialized>" : ToString();

		/// <summary>
		/// Returns <see langword="true"/> if this instance is an uninitialized <c>default(Slug)</c>.
		/// An empty <see cref="Slug"/> is invalid and throws <see cref="InvalidOperationException"/> when formatted.
		/// </summary>
		public bool IsEmpty
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => (_lo | _hi) == 0;
		}

		/// <summary>
		/// Gets the 16-byte <see cref="System.Guid"/> carrier corresponding to <c>new Guid(slug.AsUtf8(), bigEndian: true)</c>
		/// across all CPU architectures (or <see cref="Guid.Empty"/> if <see cref="IsEmpty"/> is <see langword="true"/>).
		/// </summary>
		public Guid Guid
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get
			{
				Vector128<byte> v = AsAsciiVector();
				if (BitConverter.IsLittleEndian)
				{
					v = Vector128.ShuffleNative(v, LittleEndianGuidShuffleMask);
				}
				return Unsafe.BitCast<Vector128<byte>, Guid>(v);
			}
		}

		/// <summary>
		/// Wraps an existing Base57-backed <see cref="System.Guid"/>.
		/// Throws <see cref="ArgumentException"/> if any byte is outside <see cref="Alphabet"/>.
		/// </summary>
		public Slug(Guid guid)
		{
			Vector128<byte> ascii = GuidToAsciiVector(guid);
			if (!IsValidAscii(ascii))
			{
				ThrowInvalidGuid();
			}

			Vector128<ulong> u64 = ascii.AsUInt64();
			_lo = u64.GetElement(0);
			_hi = u64.GetElement(1);
		}

		/// <summary>
		/// Initializes a <see cref="Slug"/> from a 16-byte Base57 ASCII span.
		/// Throws <see cref="ArgumentException"/> if <paramref name="asciiBytes"/> is not 16 valid Base57 bytes.
		/// </summary>
		public Slug(ReadOnlySpan<byte> asciiBytes)
		{
			if (!TryParse(asciiBytes, out this))
			{
				ThrowInvalidBytes();
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		Slug(ulong lo, ulong hi)
		{
			_lo = lo;
			_hi = hi;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		Slug(Vector128<byte> validatedAscii)
		{
			Vector128<ulong> u64 = validatedAscii.AsUInt64();
			_lo = u64.GetElement(0);
			_hi = u64.GetElement(1);
		}

		// -------------------------------------------------------------------------
		// Generation
		// -------------------------------------------------------------------------

		/// <summary>
		/// Generates a new random <see cref="Slug"/> containing 16 Base57 ASCII bytes (~93.33 bits of entropy).
		/// Zero per-call heap allocations after per-thread initialization.
		/// </summary>
		public static Slug NewId()
		{
			(ulong w0, ulong w1) = NextPair();
			return Encode(w0, w1);
		}

		/// <summary>
		/// Deterministically encodes 16 bytes (128 bits) of caller-supplied entropy (e.g., from a seeded PRNG or cryptographic hash)
		/// into a <see cref="Slug"/>. The encoding is lossy: the resulting <see cref="Slug"/> contains at most ~93.33 bits of entropy.
		/// </summary>
		/// <exception cref="ArgumentException"><paramref name="entropy"/> is not exactly 16 bytes.</exception>
		public static Slug FromEntropy(ReadOnlySpan<byte> entropy)
		{
			if (entropy.Length != Length)
			{
				ThrowInvalidEntropy();
			}

			ulong w0 = BinaryPrimitives.ReadUInt64LittleEndian(entropy);
			ulong w1 = BinaryPrimitives.ReadUInt64LittleEndian(entropy.Slice(sizeof(ulong)));
			return Encode(w0, w1);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static Slug Encode(ulong w0, ulong w1)
		{
			ref byte alpha = ref MemoryMarshal.GetReference(Utf8Alphabet);

			ulong lo = 0;
			ulong hi = 0;

			// Rejection sampling is intentionally omitted for branchless execution.
			// Extracting 8 Base57 digits from a 64-bit word maps 2^64 uniformly onto
			// 57^8 = 111,429,157,112,001 outcomes, so each 8-char half occurs either
			// q = 165,546 or q + 1 = 165,547 times (2^64 = 165,546 * 57^8 + 92,830,446,234,070).
			// Across the full 16-char ID (~93.33 bits), the resulting bias is negligible:
			//   - Max relative probability difference: ~1.21e-5 (~0.0012%; 1/165,546 per half)
			//   - Total variation distance from uniform: 1.40e-6 (~2^-19.45)
			//   - Shannon entropy loss: 7.32e-12 bits
			//   - Collision probability increase: +1.01e-11 (1 part in 100 billion)
			for (int i = 0; i < 8; i++)
			{
				ulong idx0 = Math.BigMul(w0, (ulong)Radix, out w0);
				ulong idx1 = Math.BigMul(w1, (ulong)Radix, out w1);

				lo = (lo << 8) | Unsafe.Add(ref alpha, (nuint)idx0);
				hi = (hi << 8) | Unsafe.Add(ref alpha, (nuint)idx1);
			}

			if (!BitConverter.IsLittleEndian)
			{
				lo = BinaryPrimitives.ReverseEndianness(lo);
				hi = BinaryPrimitives.ReverseEndianness(hi);
			}

			return new Slug(lo, hi);
		}

		// -------------------------------------------------------------------------
		// Guid & UTF-8 Conversion / Validation
		// -------------------------------------------------------------------------

		/// <summary>
		/// Creates a <see cref="Slug"/> from a Base57-backed <see cref="System.Guid"/>.
		/// </summary>
		public static Slug FromGuid(Guid guid) => new(guid);

		/// <summary>
		/// Attempts to wrap a <see cref="System.Guid"/> as a <see cref="Slug"/> if all 16 bytes are valid Base57 ASCII.
		/// </summary>
		public static bool TryFromGuid(Guid guid, out Slug result)
		{
			Vector128<byte> ascii = GuidToAsciiVector(guid);
			if (!IsValidAscii(ascii))
			{
				result = default;
				return false;
			}

			result = new Slug(ascii);
			return true;
		}

		/// <summary>
		/// Returns a zero-copy 16-byte UTF-8 / ASCII view over this slug.
		/// Throws <see cref="InvalidOperationException"/> if this instance is an uninitialized <c>default(Slug)</c>.
		/// </summary>
		[UnscopedRef]
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public ReadOnlySpan<byte> AsUtf8()
		{
			if (IsEmpty)
			{
				ThrowUninitialized();
			}

			return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<Slug, byte>(ref Unsafe.AsRef(in this)), Length);
		}

		/// <summary>
		/// Returns <see langword="true"/> if all 16 bytes of <paramref name="guid"/> are valid Base57 ASCII characters.
		/// </summary>
		public static bool IsValid(Guid guid) =>
			// Per-byte Base57 membership is permutation-invariant across all 16 lanes,
			// so no endianness field shuffle is required for validation alone.
			IsValidAscii(Unsafe.BitCast<Guid, Vector128<byte>>(guid));

		/// <summary>
		/// Returns <see langword="true"/> if <paramref name="slug"/> is a valid 16-character Base57 slug.
		/// </summary>
		public static bool IsValid(ReadOnlySpan<char> slug) =>
			TryParse(slug, out _);

		/// <summary>
		/// Returns <see langword="true"/> if <paramref name="utf8Slug"/> is a valid 16-byte UTF-8 Base57 slug.
		/// </summary>
		public static bool IsValid(ReadOnlySpan<byte> utf8Slug) =>
			TryParse(utf8Slug, out _);

		/// <summary>
		/// Returns <see langword="true"/> if <paramref name="slug"/> is a non-null, valid 16-character Base57 slug.
		/// </summary>
		public static bool IsValid([NotNullWhen(true)] string? slug) =>
			slug is not null && TryParse(slug.AsSpan(), out _);

		/// <summary>Converts a <see cref="Slug"/> to a <see cref="Guid"/>.</summary>
		/// <param name="id">The <see cref="Slug"/> to convert.</param>
		public static explicit operator Guid(Slug id) => id.Guid;

		/// <summary>Creates a Slug from a Guid.</summary>
		/// <param name="guid">The Guid to convert.</param>
		public static explicit operator Slug(Guid guid) => new(guid);

		// -------------------------------------------------------------------------
		// Parsing (IParsable, ISpanParsable, IUtf8SpanParsable)
		// -------------------------------------------------------------------------

		/// <summary>
		/// Converts the specified string to a <see cref="Slug"/>.
		/// </summary>
		/// <param name="s">The string to parse.</param>
		/// <returns>A <see cref="Slug"/> parsed from <paramref name="s"/>.</returns>
		public static Slug Parse(string s)
		{
			ArgumentNullException.ThrowIfNull(s);
			return Parse(s.AsSpan());
		}

		/// <summary>
		/// Converts the specified span of characters to a <see cref="Slug"/>.
		/// </summary>
		/// <param name="s">The span of characters to parse.</param>
		/// <returns>A <see cref="Slug"/> parsed from <paramref name="s"/>.</returns>
		public static Slug Parse(ReadOnlySpan<char> s)
		{
			if (!TryParse(s, out Slug result))
			{
				ThrowInvalidSlug();
			}

			return result;
		}

		/// <summary>
		/// Converts UTF-8 text to a slug.
		/// </summary>
		/// <remarks>Throws an exception if the input is not valid UTF-8 text for a slug.</remarks>
		/// <param name="utf8Text">The UTF-8 encoded text to parse.</param>
		/// <returns>The parsed <see cref="T:SecurityDriven.Slug"/>.</returns>
		public static Slug Parse(ReadOnlySpan<byte> utf8Text)
		{
			if (!TryParse(utf8Text, out Slug result))
			{
				ThrowInvalidSlug();
			}

			return result;
		}

		/// <summary>
		/// Attempts to convert the string representation of a slug to a Slug value.
		/// </summary>
		/// <param name="s">The string representation of the slug.</param>
		/// <param name="result">When this method returns, contains the parsed Slug value if parsing succeeded; otherwise, the default value.</param>
		/// <returns>true if s was converted successfully; otherwise, false.</returns>
		public static bool TryParse([NotNullWhen(true)] string? s, out Slug result)
		{
			if (s is null)
			{
				result = default;
				return false;
			}

			return TryParse(s.AsSpan(), out result);
		}

		/// <summary>
		/// Attempts to parse a character span as a <see cref="Slug"/>.
		/// </summary>
		/// <param name="s">The character span to parse.</param>
		/// <param name="result">When this method returns, contains the parsed slug if the operation succeeded; otherwise, the default value.</param>
		/// <returns><see langword="true"/> if the span contains a valid slug; otherwise, <see langword="false"/>.</returns>
		public static bool TryParse(ReadOnlySpan<char> s, out Slug result)
		{
			if (s.Length != Length)
			{
				result = default;
				return false;
			}

			ref short src = ref Unsafe.As<char, short>(ref MemoryMarshal.GetReference(s));
			Vector128<short> lower = Vector128.LoadUnsafe(ref src);
			Vector128<short> upper = Vector128.LoadUnsafe(ref src, 8);

			// Signed saturating narrow maps invalid UTF-16 values into rejected ASCII/high bytes:
			//   0x0000..0x007F (ASCII)    -> unchanged
			//   0x0080..0x7FFF            -> 0x7F (rejected)
			//   0x8000..0xFFFF (negative) -> 0x80..0xFF (rejected)
			// CoreCLR lowers this to PACKSSWB on x86-64 and SQXTN/SQXTN2 on ARM64.
			Vector128<byte> ascii = Vector128.NarrowWithSaturation(lower, upper).AsByte();

			if (!IsValidAscii(ascii))
			{
				result = default;
				return false;
			}

			result = new Slug(ascii);
			return true;
		}

		/// <summary>
		/// Attempts to parse UTF-8 text into a <see cref="Slug"/>.
		/// </summary>
		/// <param name="utf8Text">The UTF-8 text to parse.</param>
		/// <param name="result">When this method returns, contains the parsed slug if parsing succeeded; otherwise, the default value.</param>
		/// <returns><see langword="true"/> if the text is valid and has the required length; otherwise, <see langword="false"/>.</returns>
		public static bool TryParse(ReadOnlySpan<byte> utf8Text, out Slug result)
		{
			if (utf8Text.Length != Length)
			{
				result = default;
				return false;
			}

			Vector128<byte> ascii = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(utf8Text));
			if (!IsValidAscii(ascii))
			{
				result = default;
				return false;
			}

			result = new Slug(ascii);
			return true;
		}

		static Slug IParsable<Slug>.Parse(string s, IFormatProvider? provider) => Parse(s);

		static bool IParsable<Slug>.TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out Slug result) =>
			TryParse(s, out result);

		static Slug ISpanParsable<Slug>.Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => Parse(s);

		static bool ISpanParsable<Slug>.TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out Slug result) =>
			TryParse(s, out result);

		static Slug IUtf8SpanParsable<Slug>.Parse(ReadOnlySpan<byte> utf8Text, IFormatProvider? provider) =>
			Parse(utf8Text);

		static bool IUtf8SpanParsable<Slug>.TryParse(ReadOnlySpan<byte> utf8Text, IFormatProvider? provider, out Slug result) =>
			TryParse(utf8Text, out result);

		// -------------------------------------------------------------------------
		// Formatting & Copying (ToString, CopyTo, ISpanFormattable, IUtf8SpanFormattable)
		// -------------------------------------------------------------------------

		/// <summary>
		/// Returns the 16-character Base57 string slug.
		/// Throws <see cref="InvalidOperationException"/> if this instance is an uninitialized <c>default(Slug)</c>.
		/// </summary>
		public override string ToString()
		{
			if (IsEmpty) ThrowUninitialized();

			return string.Create(Length, this, static (chars, state) =>
				WidenToChars(state.AsAsciiVector(), ref MemoryMarshal.GetReference(chars)));
		}

		/// <summary>
		/// Formats the current slug as a string.
		/// </summary>
		/// <param name="format">The format to use.</param>
		/// <param name="formatProvider">An object that supplies culture-specific formatting information.</param>
		/// <returns>The string representation of the current slug.</returns>
		public string ToString(string? format, IFormatProvider? formatProvider)
		{
			if (IsEmpty) ThrowUninitialized();

			ValidateFormat(format);
			return string.Create(Length, this, static (chars, state) =>
				WidenToChars(state.AsAsciiVector(), ref MemoryMarshal.GetReference(chars)));
		}

		/// <summary>
		/// Copies the 16 ASCII bytes of this slug directly to <paramref name="destination"/>.
		/// Throws <see cref="InvalidOperationException"/> if <see cref="IsEmpty"/> is <see langword="true"/>,
		/// or <see cref="ArgumentException"/> if <paramref name="destination"/> is shorter than 16 bytes.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void CopyTo(Span<byte> destination)
		{
			if (IsEmpty) ThrowUninitialized();
			if ((uint)destination.Length < Length) ThrowDestinationTooShort();

			AsAsciiVector().StoreUnsafe(ref MemoryMarshal.GetReference(destination));
		}

		/// <summary>
		/// Copies the 16 Base57 characters of this slug directly to <paramref name="destination"/>.
		/// Throws <see cref="InvalidOperationException"/> if <see cref="IsEmpty"/> is <see langword="true"/>,
		/// or <see cref="ArgumentException"/> if <paramref name="destination"/> is shorter than 16 characters.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void CopyTo(Span<char> destination)
		{
			if (IsEmpty) ThrowUninitialized();
			if ((uint)destination.Length < Length) ThrowDestinationTooShort();

			WidenToChars(AsAsciiVector(), ref MemoryMarshal.GetReference(destination));
		}

		/// <summary>
		/// Attempts to format the value into a character span.
		/// </summary>
		/// <param name="destination">The span that receives the formatted characters.</param>
		/// <param name="charsWritten">The number of characters written to the destination.</param>
		/// <returns><see langword="true"/> if the value was formatted successfully; otherwise, <see langword="false"/>.</returns>
		public bool TryFormat(Span<char> destination, out int charsWritten) =>
			TryFormat(destination, out charsWritten, default, null);

		/// <summary>
		/// Attempts to write this value as characters to the provided destination.
		/// </summary>
		/// <param name="destination">The span that receives the formatted characters.</param>
		/// <param name="charsWritten">When successful, the number of characters written to the destination.</param>
		/// <param name="format">The format specification.</param>
		/// <param name="provider">The format provider, or null.</param>
		/// <returns>true if the characters were written successfully; otherwise, false.</returns>
		public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
		{
			if (IsEmpty) ThrowUninitialized();

			ValidateFormat(format);

			if ((uint)destination.Length < Length)
			{
				charsWritten = 0;
				return false;
			}

			WidenToChars(AsAsciiVector(), ref MemoryMarshal.GetReference(destination));
			charsWritten = Length;
			return true;
		}

		/// <summary>
		/// Attempts to format the value as UTF-8 bytes.
		/// </summary>
		/// <param name="utf8Destination">The span that receives the UTF-8-formatted value.</param>
		/// <param name="bytesWritten">When successful, the number of bytes written to <paramref name="utf8Destination"/>.</param>
		/// <returns><see langword="true"/> if the value was formatted successfully; otherwise, <see langword="false"/>.</returns>
		public bool TryFormat(Span<byte> utf8Destination, out int bytesWritten) =>
			TryFormat(utf8Destination, out bytesWritten, default, null);

		/// <summary>
		/// Attempts to format the value as UTF-8.
		/// </summary>
		/// <param name="utf8Destination">The span that receives the UTF-8 encoded value.</param>
		/// <param name="bytesWritten">When this method returns, contains the number of bytes written to <paramref name="utf8Destination" />.</param>
		/// <param name="format">The format span to use.</param>
		/// <param name="provider">An object that supplies culture-specific formatting information.</param>
		/// <returns><see langword="true" /> if the value fit in <paramref name="utf8Destination" />; otherwise, <see langword="false"
		/// />.</returns>
		public bool TryFormat(Span<byte> utf8Destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
		{
			if (IsEmpty) ThrowUninitialized();

			ValidateFormat(format);

			if ((uint)utf8Destination.Length < Length)
			{
				bytesWritten = 0;
				return false;
			}

			AsAsciiVector().StoreUnsafe(ref MemoryMarshal.GetReference(utf8Destination));
			bytesWritten = Length;
			return true;
		}

		// -------------------------------------------------------------------------
		// Equality & Ordinal Slug Ordering
		// -------------------------------------------------------------------------

		/// <summary>
		/// Determines whether the specified <see cref="Slug"/> has the same value as this instance.
		/// </summary>
		/// <param name="other">The <see cref="Slug"/> to compare with this instance.</param>
		/// <returns><see langword="true"/> if <paramref name="other"/> has the same value as this instance; otherwise, <see
		/// langword="false"/>.</returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool Equals(Slug other) =>
			((_lo ^ other._lo) | (_hi ^ other._hi)) == 0;

		/// <summary>
		/// Determines whether the specified object is equal to this slug.
		/// </summary>
		/// <param name="obj">The object to compare with this slug.</param>
		/// <returns><see langword="true"/> if <paramref name="obj"/> is a <see cref="Slug"/> that is equal to this slug; otherwise,
		/// <see langword="false"/>.</returns>
		public override bool Equals([NotNullWhen(true)] object? obj) =>
			obj is Slug other && Equals(other);

		/// <summary>
		/// Returns a hash code for this slug.
		/// </summary>
		/// <returns>A hash code for the current slug.</returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public override int GetHashCode() =>
			(int)BitOperations.Crc32C(BitOperations.Crc32C(0u, _lo), _hi);

		/// <summary>
		/// Compares two <see cref="Slug"/> values in ordinal ASCII byte order,
		/// matching <see cref="string.CompareOrdinal(string?, string?)"/> on their slugs.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int CompareTo(Slug other)
		{
			if (_lo != other._lo)
			{
				return ToOrdinal(_lo) < ToOrdinal(other._lo) ? -1 : 1;
			}

			if (_hi != other._hi)
			{
				return ToOrdinal(_hi) < ToOrdinal(other._hi) ? -1 : 1;
			}

			return 0;
		}

		int IComparable.CompareTo(object? obj)
		{
			if (obj is null) return 1;
			if (obj is Slug other) return CompareTo(other);
			throw new ArgumentException($"Object must be of type {nameof(Slug)}.", nameof(obj));
		}

		/// <summary>
		/// Determines whether two Slug instances are equal.
		/// </summary>
		/// <param name="left">The first Slug to compare.</param>
		/// <param name="right">The second Slug to compare.</param>
		/// <returns><see langword="true"/> when the two Slug instances are equal; otherwise, <see langword="false"/>.</returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool operator ==(Slug left, Slug right) => left.Equals(right);

		/// <summary>
		/// Determines whether two Slug instances are unequal.
		/// </summary>
		/// <param name="left">The first Slug to compare.</param>
		/// <param name="right">The second Slug to compare.</param>
		/// <returns>true if the Slug instances are unequal; otherwise, false.</returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool operator !=(Slug left, Slug right) => !left.Equals(right);

		/// <summary>
		/// Determines whether one <see cref="Slug"/> value is less than another.
		/// </summary>
		/// <param name="left">The left operand.</param>
		/// <param name="right">The right operand.</param>
		/// <returns><see langword="true"/> if <paramref name="left"/> is less than <paramref name="right"/>; otherwise, <see
		/// langword="false"/>.</returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool operator <(Slug left, Slug right) => left._lo != right._lo
				? ToOrdinal(left._lo) < ToOrdinal(right._lo)
				: ToOrdinal(left._hi) < ToOrdinal(right._hi);

		/// <summary>
		/// Determines whether one Slug is less than or equal to another.
		/// </summary>
		/// <param name="left">The Slug to compare.</param>
		/// <param name="right">The Slug to compare against.</param>
		/// <returns><see langword="true"/> when left is less than or equal to right; otherwise, <see langword="false"/>.</returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool operator <=(Slug left, Slug right) => left._lo != right._lo
				? ToOrdinal(left._lo) < ToOrdinal(right._lo)
				: ToOrdinal(left._hi) <= ToOrdinal(right._hi);

		/// <summary>
		/// Determines whether one slug is greater than another.
		/// </summary>
		/// <param name="left">The slug to compare.</param>
		/// <param name="right">The slug to compare against.</param>
		/// <returns>true if <paramref name="left"/> is greater than <paramref name="right"/>; otherwise, false.</returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool operator >(Slug left, Slug right) => right < left;

		/// <summary>
		/// Determines whether the left operand is greater than or equal to the right operand.
		/// </summary>
		/// <param name="left">The value to compare.</param>
		/// <param name="right">The value to compare against.</param>
		/// <returns><see langword="true"/> if <paramref name="left"/> is greater than or equal to <paramref name="right"/>; otherwise,
		/// <see langword="false"/>.</returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool operator >=(Slug left, Slug right) => right <= left;

		// -------------------------------------------------------------------------
		// Internal SIMD, Endianness & CSPRNG Helpers
		// -------------------------------------------------------------------------

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		Vector128<byte> AsAsciiVector() => Vector128.Create(_lo, _hi).AsByte();

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static Vector128<byte> GuidToAsciiVector(Guid guid)
		{
			Vector128<byte> v = Unsafe.BitCast<Guid, Vector128<byte>>(guid);
			if (BitConverter.IsLittleEndian)
			{
				v = Vector128.ShuffleNative(v, LittleEndianGuidShuffleMask);
			}

			return v;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static void WidenToChars(Vector128<byte> ascii, ref char destination)
		{
			ref ushort dst = ref Unsafe.As<char, ushort>(ref destination);

			if (Vector256.IsHardwareAccelerated)
			{
				// Single-instruction widen + single 32-byte store on x86-64 (AVX2+):
				//   vpmovzxbw ymm0, xmm0
				//   vmovdqu   ymmword ptr [dst], ymm0
				Vector256.WidenLower(ascii.ToVector256Unsafe()).StoreUnsafe(ref dst);
			}
			else
			{
				// 128-bit fallback for ARM64 NEON (ushll + ushll2 + paired stp) and baseline SSE2:
				(Vector128<ushort> lower, Vector128<ushort> upper) = Vector128.Widen(ascii);
				lower.StoreUnsafe(ref dst);
				upper.StoreUnsafe(ref dst, 8);
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static ulong ToOrdinal(ulong half) =>
			BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(half) : half;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static bool IsValidAscii(Vector128<byte> ascii)
		{
			Vector128<byte> lo = ascii & Vector128.Create((byte)0x0F);
			Vector128<byte> hi = ascii >>> 4;

			Vector128<byte> loErr = Vector128.ShuffleNative(LoErrorTable, lo);
			Vector128<byte> hiErr = Vector128.ShuffleNative(HiErrorTable, hi);

			return (loErr & hiErr) == Vector128<byte>.Zero;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static void ValidateFormat(ReadOnlySpan<char> format)
		{
			if (format.Length > 0 && (format.Length != 1 || (format[0] | 0x20) != 'g'))
			{
				ThrowInvalidFormat();
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static EntropyPair NextPair()
		{
			ThreadState? state = s_state;
			if (state is null || (uint)state.Index >= BufferPairs)
			{
				return RefillAndTakePair(state);
			}

			uint idx = (uint)state.Index;
			state.Index = (int)(idx + 1);
			return Unsafe.Add(ref Unsafe.As<PairBuffer, EntropyPair>(ref state.Buffer), (nuint)idx);
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		static EntropyPair RefillAndTakePair(ThreadState? state)
		{
			bool isNew = state is null;
			state ??= new ThreadState();
			RandomNumberGenerator.Fill(MemoryMarshal.AsBytes((Span<EntropyPair>)state.Buffer));
			state.Index = 1;
			if (isNew)
			{
				s_state = state;
			}

			return state.Buffer[0];
		}

		[DoesNotReturn]
		[MethodImpl(MethodImplOptions.NoInlining)]
		static void ThrowInvalidGuid() =>
			throw new ArgumentException("Guid does not contain 16 valid Base57 ASCII bytes.", "guid");

		[DoesNotReturn]
		[MethodImpl(MethodImplOptions.NoInlining)]
		static void ThrowInvalidBytes() =>
			throw new ArgumentException($"Span must contain exactly {Length} valid Base57 ASCII bytes.", "asciiBytes");

		[DoesNotReturn]
		[MethodImpl(MethodImplOptions.NoInlining)]
		static void ThrowInvalidEntropy() =>
			throw new ArgumentException($"Entropy span must be exactly {Length} bytes.", "entropy");

		[DoesNotReturn]
		[MethodImpl(MethodImplOptions.NoInlining)]
		static void ThrowInvalidSlug() =>
			throw new FormatException($"Input is not a valid {Length}-character Base57 slug.");

		[DoesNotReturn]
		[MethodImpl(MethodImplOptions.NoInlining)]
		static void ThrowInvalidFormat() =>
			throw new FormatException("Format specifier was invalid.");

		[DoesNotReturn]
		[MethodImpl(MethodImplOptions.NoInlining)]
		static void ThrowUninitialized() =>
			throw new InvalidOperationException($"Cannot format an uninitialized {nameof(Slug)}. Use {nameof(Slug)}? for optional values.");

		[DoesNotReturn]
		[MethodImpl(MethodImplOptions.NoInlining)]
		static void ThrowDestinationTooShort() =>
			throw new ArgumentException($"Destination must be at least {Length} elements long.", "destination");
	}//Slug struct
}//ns
