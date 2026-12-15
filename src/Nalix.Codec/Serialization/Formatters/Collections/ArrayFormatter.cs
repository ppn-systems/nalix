// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.InteropServices;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.Extensions;
using Nalix.Codec.Serialization.Internal;
using Nalix.Codec.Serialization.Internal.Types;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Serialization.Formatters.Collections;

/// <summary>
/// Provides serialization and deserialization for arrays of unmanaged types.
/// </summary>
/// <typeparam name="T">The unmanaged type of the array elements.</typeparam>
[System.Diagnostics.StackTraceHidden]
[System.Diagnostics.DebuggerStepThrough]
[System.Runtime.CompilerServices.SkipLocalsInit]
[System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed class ArrayFormatter<
    [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicProperties)] T> : IFormatter<T[]> where T : unmanaged
{
    private static readonly int s_elementSize = TypeMetadata.SizeOf<T>();
    private static readonly bool s_elementwise = CollectionGuard.HasCanonicalWireForm<T>();
    private static string DebuggerDisplay => $"ArrayFormatter<{typeof(T).FullName}>";

    /// <summary>
    /// Serializes an array of unmanaged values into the provided writer.
    /// </summary>
    /// <param name="writer">The serialization writer used to store the serialized data.</param>
    /// <param name="value">The array to serialize.</param>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void Serialize(ref DataWriter writer, in T[] value)
    {
        if (value == null)
        {
            writer.Write(SerializerBounds.Null);
            return;
        }

        writer.Write(value.Length);

        if (value.Length == 0)
        {
            return;
        }

        if (s_elementwise)
        {
            IFormatter<T> elem = FormatterProvider.Get<T>();
            for (int i = 0; i < value.Length; i++)
            {
                elem.Serialize(ref writer, value[i]);
            }

            return;
        }

        long totalBytesLong = (long)value.Length * s_elementSize;
        if (totalBytesLong > int.MaxValue)
        {
            throw new SerializationFailureException(
                $"Array data size overflow: {totalBytesLong} bytes exceeds int.MaxValue.");
        }

        int totalBytes = (int)totalBytesLong;
        writer.Expand(totalBytes);
        ref byte destination = ref writer.GetFreeBufferReference();
        ref T source = ref MemoryMarshal.GetArrayDataReference(value);
        ref byte sourceBytes = ref System.Runtime.CompilerServices.Unsafe.As<T, byte>(ref source);

        System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(
            ref destination,
            ref sourceBytes,
            (uint)totalBytes);

        writer.Advance(totalBytes);
    }

    /// <summary>
    /// Deserializes an array of unmanaged values from the provided reader.
    /// </summary>
    /// <param name="reader">The serialization reader containing the data to deserialize.</param>
    /// <returns>The deserialized array of unmanaged values, or null if applicable.</returns>
    /// <exception cref="SerializationFailureException">Thrown when the encoded array length is outside supported bounds or the reader does not contain enough bytes.</exception>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public T[] Deserialize(ref DataReader reader)
    {
        int length = reader.ReadInt32();

        if (length == 0)
        {
            return [];
        }

        if (length == SerializerBounds.Null)
        {
            return null!;
        }

        if (!CollectionGuard.TryEnsureCan(ref reader, length, s_elementSize, out int total))
        {
            return default!;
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
                    return null!;
                }
            }

            return items;
        }

        T[] result = System.GC.AllocateUninitializedArray<T>(length);
        ref byte src = ref reader.GetSpanReference(total);
        ref T dst = ref MemoryMarshal.GetArrayDataReference(result);

        System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(
            ref System.Runtime.CompilerServices.Unsafe.As<T, byte>(ref dst),
            ref src, (uint)total);

        reader.Advance(total);
        CollectionGuard.NormalizeBooleans<T>(result);
        return result;
    }
}
