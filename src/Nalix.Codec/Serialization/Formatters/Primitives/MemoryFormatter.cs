// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;
using Nalix.Codec.Extensions;
using Nalix.Codec.Serialization.Internal;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Serialization.Formatters.Primitives;

/// <summary>
/// Serializes unmanaged memory blocks as a length-prefixed raw byte payload.
/// <see cref="System.Memory{T}"/> and <see cref="System.ReadOnlyMemory{T}"/> use
/// the same wire format so callers can choose mutability without changing bytes on the wire.
/// </summary>
/// <typeparam name="T">The unmanaged element type.</typeparam>
/// <remarks>
/// The wire format is:
/// <list type="bullet">
/// <item><description>4-byte little-endian length prefix.</description></item>
/// <item><description>Raw element bytes copied as-is from the underlying span. <see cref="decimal"/> and
/// <see cref="System.DateTimeOffset"/> elements are written one by one in their single-value wire form instead.</description></item>
/// </list>
/// A zero length, or the null sentinel, is read as empty because <see cref="System.Memory{T}"/> itself
/// does not distinguish between default and empty in a way that matters on the wire.
/// </remarks>
[System.Diagnostics.StackTraceHidden]
[System.Diagnostics.DebuggerStepThrough]
[System.Runtime.CompilerServices.SkipLocalsInit]
[System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed class MemoryFormatter<
    [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicProperties)] T> : IFormatter<System.Memory<T>>
    where T : unmanaged
{
    private static readonly int s_elementSize = System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
    private static readonly bool s_elementwise = CollectionGuard.HasCanonicalWireForm<T>();
    private static string DebuggerDisplay => $"MemoryFormatter<{typeof(T).Name}>";

    // ------------------------------------------------------------------ //
    //  Serialize
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Serializes a <see cref="System.Memory{T}"/> into the specified <see cref="DataWriter"/>.
    /// </summary>
    /// <param name="writer">The writer to which data will be written.</param>
    /// <param name="value">The memory segment to serialize.</param>
    /// <remarks>
    /// The serializer writes the length first, then copies the raw element bytes directly
    /// using <see cref="System.Runtime.InteropServices.MemoryMarshal.AsBytes{T}(System.ReadOnlySpan{T})"/>.
    /// That keeps the path allocation-free and avoids per-element formatting overhead.
    /// </remarks>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void Serialize(ref DataWriter writer, in System.Memory<T> value)
    {
        int length = value.Length;
        writer.Write(length);

        // Zero length means there is no payload to copy.
        if (length is 0)
        {
            return;
        }

        if (s_elementwise)
        {
            IFormatter<T> elem = FormatterProvider.Get<T>();
            System.ReadOnlySpan<T> items = value.Span;
            for (int i = 0; i < items.Length; i++)
            {
                elem.Serialize(ref writer, items[i]);
            }

            return;
        }

        // Reinterpret the memory as bytes and copy it in one block.
        System.ReadOnlySpan<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(value.Span);

        writer.Expand(bytes.Length);
        bytes.CopyTo(writer.FreeBuffer);
        writer.Advance(bytes.Length);
    }

    // ------------------------------------------------------------------ //
    //  Deserialize
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Deserializes a <see cref="System.Memory{T}"/> from the specified <see cref="DataReader"/>.
    /// </summary>
    /// <param name="reader">The reader containing serialized data.</param>
    /// <returns>
    /// A <see cref="System.Memory{T}"/> wrapping a newly allocated array,
    /// or <see cref="System.Memory{T}.Empty"/> if the encoded length is zero or the null sentinel.
    /// </returns>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public System.Memory<T> Deserialize(ref DataReader reader)
    {
        int length = reader.ReadInt32();

        // Memory has no null, so the null sentinel (written for a null array) reads as empty.
        // Any other negative length is malformed and is rejected by the read guard below.
        if (length == 0 || length == SerializerBounds.Null)
        {
            return System.Memory<T>.Empty;
        }

        if (!CollectionGuard.TryEnsureRead(ref reader, length, s_elementSize))
        {
            return default;
        }

        if (s_elementwise)
        {
            T[] items = new T[length];
            IFormatter<T> elem = FormatterProvider.Get<T>();
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = elem.Deserialize(ref reader);
                if (reader.IsFailed)
                {
                    return default;
                }
            }

            return items;
        }

        int byteCount = length * s_elementSize;

        // Allocate once and copy the raw payload block directly into the array.
        T[] array = System.GC.AllocateUninitializedArray<T>(length);

        ref byte src = ref reader.GetSpanReference(byteCount);
        ref T first = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(array);
        ref byte dst = ref System.Runtime.CompilerServices.Unsafe.As<T, byte>(ref first);

        System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(ref dst, ref src, (uint)byteCount);
        reader.Advance(byteCount);
        CollectionGuard.NormalizeBooleans<T>(array);

        return System.MemoryExtensions.AsMemory(array);
    }
}

// --------------------------------------------------------------------------

/// <summary>
/// Serializes <see cref="System.ReadOnlyMemory{T}"/> using the same wire format
/// as <see cref="MemoryFormatter{T}"/>.
/// </summary>
/// <typeparam name="T">The unmanaged element type.</typeparam>
/// <remarks>
/// Delegates to <see cref="MemoryFormatter{T}"/> internally —
/// wire format is identical to <see cref="System.Memory{T}"/>.
/// </remarks>
[System.Diagnostics.StackTraceHidden]
[System.Diagnostics.DebuggerStepThrough]
[System.Runtime.CompilerServices.SkipLocalsInit]
[System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed class ReadOnlyMemoryFormatter<
    [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicProperties)] T> : IFormatter<System.ReadOnlyMemory<T>>
    where T : unmanaged
{
    private static string DebuggerDisplay => $"ReadOnlyMemoryFormatter<{typeof(T).Name}>";

    private static readonly MemoryFormatter<T> s_inner = new();

    /// <summary>
    /// Serializes a <see cref="System.ReadOnlyMemory{T}"/> into the specified <see cref="DataWriter"/>.
    /// </summary>
    /// <param name="writer">The writer to which data will be written.</param>
    /// <param name="value">The memory value to serialize.</param>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void Serialize(ref DataWriter writer, in System.ReadOnlyMemory<T> value) => s_inner.Serialize(ref writer, System.Runtime.InteropServices.MemoryMarshal.AsMemory(value));

    /// <summary>
    /// Deserializes a <see cref="System.ReadOnlyMemory{T}"/> from the specified <see cref="DataReader"/>.
    /// </summary>
    /// <param name="reader">The reader containing serialized data.</param>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public System.ReadOnlyMemory<T> Deserialize(ref DataReader reader) => s_inner.Deserialize(ref reader);
}

