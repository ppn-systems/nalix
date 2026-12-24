// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Unicode;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.Extensions;
using Nalix.Codec.Serialization.Internal;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Serialization.Formatters.Primitives;

/// <summary>
/// Serializes <see cref="string"/> values as a length-prefixed UTF-8 payload.
/// Null, empty, and non-empty strings are encoded with distinct sentinel rules
/// so the reader can round-trip them without extra metadata.
/// </summary>
[System.Diagnostics.StackTraceHidden]
[System.Diagnostics.DebuggerStepThrough]
[System.Diagnostics.DebuggerNonUserCode]
[System.Runtime.CompilerServices.SkipLocalsInit]
[System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed class StringFormatter : IFormatter<string>
{
    private static readonly System.Text.Encoding s_utf8 = System.Text.Encoding.UTF8;
    private static string DebuggerDisplay => "StringFormatter<System.String>";

    /// <summary>
    /// Serializes a string value into the provided writer.
    /// </summary>
    /// <remarks>
    /// The encoded form starts with a 32-bit length prefix. A special sentinel is
    /// used for <see langword="null"/> so null and empty strings remain distinct.
    /// </remarks>
    /// <param name="writer">The serialization writer used to store the serialized data.</param>
    /// <param name="value">The string value to serialize.</param>
    /// <exception cref="SerializationFailureException">Thrown when the encoded UTF-8 payload exceeds the supported maximum length or encoding writes an unexpected byte count.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the target writer cannot expand and no formatter is available for the length prefix.</exception>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void Serialize(ref DataWriter writer, in string value)
    {
        // Null is encoded with a sentinel length so the reader can distinguish it from an empty string.
        if (value == null)
        {
            writer.Write(SerializerBounds.Null);
            return;
        }

        // Empty strings are encoded as a zero length with no UTF-8 payload.
        if (value.Length == 0)
        {
            writer.Write(0);
            return;
        }

        // Encode straight into the free space, so that a string that fits is walked only once. A char is at least one
        // byte, so a string with more chars than there are free bytes cannot fit and is not tried. Utf8.FromUtf16 rather
        // than Encoding.TryGetBytes: the latter allocates when the destination is too small.
        Span<byte> freeBuffer = writer.FreeBuffer;
        if (freeBuffer.Length - sizeof(int) >= value.Length)
        {
            Span<byte> payload = freeBuffer[sizeof(int)..];
            bool fits = Utf8.FromUtf16(value, payload, out int charsRead, out int encoded) == OperationStatus.Done;

            // Only what did not fit is left to count.
            int total = fits ? encoded : encoded + s_utf8.GetByteCount(value.AsSpan(charsRead));
            if (total > SerializationStaticOptions.Instance.MaxStringLength)
            {
                // Not counted as written yet, so the writer would not scrub it before its array goes back to the pool.
                payload[..encoded].Clear();
                THROW_TOO_LONG(total);
            }

            // Counted as written from here on: growing the writer keeps these bytes, and it scrubs them.
            MemoryMarshal.Write(freeBuffer, in total);
            writer.Advance(sizeof(int) + encoded);

            if (!fits)
            {
                writer.Expand(total - encoded);
                writer.Advance(s_utf8.GetBytes(value.AsSpan(charsRead), writer.FreeBuffer));
            }

            return;
        }

        // Calculate exact UTF-8 byte count to avoid over-reserving on fixed-size buffers
        int byteCount = s_utf8.GetByteCount(value);
        if (byteCount > SerializationStaticOptions.Instance.MaxStringLength)
        {
            THROW_TOO_LONG(byteCount);
        }

        // Expand the writer buffer to accommodate the length prefix (4 bytes) + exact bytes
        writer.Expand(sizeof(int) + byteCount);

        freeBuffer = writer.FreeBuffer;

        // Encode directly into the free buffer starting at offset 4
        int bytesWritten = s_utf8.GetBytes(value.AsSpan(), freeBuffer[sizeof(int)..]);

        // Write the actual encoded length at offset 0
        MemoryMarshal.Write(freeBuffer[..sizeof(int)], in bytesWritten);

        // Advance by the length prefix (4 bytes) + the actual written bytes
        writer.Advance(sizeof(int) + bytesWritten);
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void THROW_TOO_LONG(int byteCount) => throw new SerializationFailureException(
        $"String encoded size {byteCount} exceeds the allowed limit of {SerializationStaticOptions.Instance.MaxStringLength} (Config: Serialization.MaxStringLength)");

    /// <summary>
    /// Deserializes a string value from the provided reader.
    /// </summary>
    /// <remarks>
    /// The reader mirrors the serializer's sentinel rules so <see langword="null"/>,
    /// empty, and populated strings all round-trip correctly.
    /// </remarks>
    /// <param name="reader">The serialization reader containing the data to deserialize.</param>
    /// <returns>The deserialized string value.</returns>
    /// <exception cref="SerializationFailureException">
    /// Thrown if the string length exceeds the maximum allowed limit or the reader does not contain enough bytes.
    /// </exception>
    /// <exception cref="InvalidOperationException">Thrown when no formatter is available for the string length prefix.</exception>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public string Deserialize(ref DataReader reader)
    {
        int length = reader.ReadInt32();

        // Zero length means an empty string, not null.
        if (length == 0)
        {
            return string.Empty;
        }

        // The sentinel is reserved for null and must be checked before any range validation.
        if (length == SerializerBounds.Null)
        {
            return null!;
        }

        int limit = SerializationStaticOptions.Instance.MaxStringLength;
        if (length < 0 || length > limit || length > reader.BytesRemaining)
        {
            SerializationDiagnostics.Poison(ref reader, "Out of bounds read");
            return null!;
        }

        // Build a read-only span over the exact UTF-8 byte range and decode it directly.
        ref byte start = ref reader.GetSpanReference(length);
        string result = s_utf8.GetString(MemoryMarshal.CreateReadOnlySpan(ref start, length));

        reader.Advance(length);
        return result;
    }
}
