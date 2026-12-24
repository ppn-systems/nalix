// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Serialization.Internal;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Serialization.Formatters.Primitives;

/// <summary>
/// Provides formatting for unmanaged types.
/// </summary>
/// <remarks>
/// Unmanaged types include:
/// <list type="bullet">
/// <item>
/// <description>
/// sbyte, byte, short, ushort, int, uint, long, ulong, char, float, double, decimal, or bool
/// </description>
/// </item>
/// <item><description>Any enum type</description></item>
/// <item><description>Any pointer type</description></item>
/// <item><description>Any user-defined struct type that contains fields of unmanaged types only</description></item>
/// </list>
/// Reference: <see href="https://docs.microsoft.com/en-us/dotnet/csharp/language-reference/builtin-types/unmanaged-types"/>.
/// <para>
/// A struct is written as its in-memory image, so its padding takes room on the wire. The earlier content of the
/// buffer does not show through that padding.
/// </para>
/// </remarks>
[System.Diagnostics.StackTraceHidden]
[System.Diagnostics.DebuggerStepThrough]
[System.Diagnostics.DebuggerNonUserCode]
[System.Runtime.CompilerServices.SkipLocalsInit]
[System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed partial class UnmanagedFormatter<
    [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicProperties)] T> : IFormatter<T> where T : unmanaged
{
    private static string DebuggerDisplay => $"UnmanagedFormatter<{typeof(T).FullName}>";

    /// <summary>
    /// Writes an unmanaged value to the buffer without alignment requirements.
    /// </summary>
    /// <param name="writer">The <see cref="DataWriter"/> to write to.</param>
    /// <param name="value">The unmanaged value to write.</param>
    /// <exception cref="SerializationFailureException">Thrown when the writer cannot expand to fit the unmanaged payload.</exception>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void Serialize(ref DataWriter writer, in T value)
    {
        int size = System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        writer.Expand(size);

        ref T valueRef = ref System.Runtime.CompilerServices.Unsafe.AsRef(in value);

        if (size == sizeof(byte))
        {
            Span<byte> dst = writer.FreeBuffer[..sizeof(byte)];
            // Bit-preserving cast for byte/sbyte/bool
            dst[0] = System.Runtime.CompilerServices.Unsafe.As<T, byte>(ref valueRef);
            writer.Advance(sizeof(byte));
            return;
        }

        if (size == sizeof(ushort))
        {
            ushort v = System.Runtime.CompilerServices.Unsafe.As<T, ushort>(ref valueRef);
            Span<byte> dst = writer.FreeBuffer[..sizeof(ushort)];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(dst, v);
            writer.Advance(sizeof(ushort));
            return;
        }

        if (size == sizeof(uint))
        {
            // Works for int/uint/float via bit reinterpret
            uint v = System.Runtime.CompilerServices.Unsafe.As<T, uint>(ref valueRef);
            Span<byte> dst = writer.FreeBuffer[..sizeof(uint)];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst, v);
            writer.Advance(sizeof(uint));
            return;
        }

        if (size == sizeof(ulong))
        {
            // Works for long/ulong/double via bit reinterpret
            ulong v = System.Runtime.CompilerServices.Unsafe.As<T, ulong>(ref valueRef);
            Span<byte> dst = writer.FreeBuffer[..sizeof(ulong)];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(dst, v);
            writer.Advance(sizeof(ulong));
            return;
        }

        if (size == sizeof(decimal))
        {
            if (typeof(T) == typeof(decimal))
            {
                decimal dec = System.Runtime.CompilerServices.Unsafe.As<T, decimal>(ref valueRef);
                Span<int> parts = stackalloc int[4];
                _ = decimal.GetBits(dec, parts);

                Span<byte> dst = writer.FreeBuffer[..sizeof(decimal)];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dst[..4], parts[0]);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(4, 4), parts[1]);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(8, 4), parts[2]);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(12, 4), parts[3]);
                writer.Advance(sizeof(decimal));
                return;
            }

            if (typeof(T) == typeof(DateTimeOffset))
            {
                DateTimeOffset dto = System.Runtime.CompilerServices.Unsafe.As<T, DateTimeOffset>(ref valueRef);
                Span<byte> dst = writer.FreeBuffer[..16];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(dst[..8], dto.UtcTicks);
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(8, 2), (short)dto.Offset.TotalMinutes);
                dst.Slice(10, 6).Clear();
                writer.Advance(16);
                return;
            }
        }

        // General fallback for other unmanaged struct sizes (e.g. Guid, 12-byte, 32-byte).
        DataWriter.Overwrite(ref writer.GetFreeBufferReference(), in value);
        writer.Advance(size);
    }

    /// <summary>
    /// Reads an unmanaged value from the buffer without alignment requirements.
    /// </summary>
    /// <param name="reader">The <see cref="DataReader"/> to read from.</param>
    /// <returns>The unmanaged value read from the buffer.</returns>
    /// <remarks>When the reader does not contain enough bytes, the reader is marked as failed and <c>default</c> is returned.</remarks>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    [return: System.Diagnostics.CodeAnalysis.NotNull]
    public T Deserialize(ref DataReader reader)
    {
        int size = System.Runtime.CompilerServices.Unsafe.SizeOf<T>();

        // Poison like the other read paths instead of letting GetSpanReference throw, so a truncated payload makes
        // PacketRegistry.TryDeserialize return false rather than throw.
        if (reader.BytesRemaining < size)
        {
            SerializationDiagnostics.Poison(ref reader, "Out of bounds read");
            return default;
        }

        if (size == sizeof(byte))
        {
            ref byte start1 = ref reader.GetSpanReference(sizeof(byte));
            byte b = start1;
            reader.Advance(sizeof(byte));

            // Any non-zero byte means true, as DataReaderExtensions.ReadBoolean reads it. Reinterpreting the raw byte
            // would build a bool that is neither true nor false for Equals, GetHashCode and set or key lookups.
            if (typeof(T) == typeof(bool) && b > 1)
            {
                b = 1;
            }

            return System.Runtime.CompilerServices.Unsafe.As<byte, T>(ref b);
        }

        if (size == sizeof(ushort))
        {
            ref byte start2 = ref reader.GetSpanReference(sizeof(ushort));
            Span<byte> src2 = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref start2, sizeof(ushort));
            ushort v2 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(src2);
            reader.Advance(sizeof(ushort));
            return System.Runtime.CompilerServices.Unsafe.As<ushort, T>(ref v2);
        }

        if (size == sizeof(uint))
        {
            ref byte start4 = ref reader.GetSpanReference(sizeof(uint));
            Span<byte> src4 = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref start4, sizeof(uint));
            uint v4 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(src4);
            reader.Advance(sizeof(uint));

            // DateOnly is a bare day number; reject one past DateOnly.MaxValue like decimal rejects bad flags.
            return RejectOutOfRange(ref reader, System.Runtime.CompilerServices.Unsafe.As<uint, T>(ref v4));
        }

        if (size == sizeof(ulong))
        {
            ref byte start8 = ref reader.GetSpanReference(sizeof(ulong));
            Span<byte> src8 = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref start8, sizeof(ulong));
            ulong v8 = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(src8);
            reader.Advance(sizeof(ulong));

            // DateTime and TimeOnly are bare tick counts; reject one past their MaxValue.
            return RejectOutOfRange(ref reader, System.Runtime.CompilerServices.Unsafe.As<ulong, T>(ref v8));
        }

        if (size == sizeof(decimal))
        {
            if (typeof(T) == typeof(decimal))
            {
                ref byte start16 = ref reader.GetSpanReference(sizeof(decimal));
                Span<byte> src16 = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref start16, sizeof(decimal));

                int lo = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(src16[..4]);
                int mid = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(src16.Slice(4, 4));
                int hi = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(src16.Slice(8, 4));
                int flags = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(src16.Slice(12, 4));

                reader.Advance(sizeof(decimal));

                if ((flags & ~unchecked((int)0x801F_0000)) != 0 || ((flags >> 16) & 0xFF) > 28)
                {
                    SerializationDiagnostics.Poison(ref reader, "Invalid decimal flags.");
                    return default;
                }

                decimal dec = new([lo, mid, hi, flags]);
                return System.Runtime.CompilerServices.Unsafe.As<decimal, T>(ref dec);
            }

            if (typeof(T) == typeof(DateTimeOffset))
            {
                ref byte start16 = ref reader.GetSpanReference(16);
                Span<byte> src16 = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref start16, 16);

                long utcTicks = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(src16[..8]);
                short offsetMinutes = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(src16.Slice(8, 2));
                reader.Advance(16);

                if (utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks ||
                    offsetMinutes < -840 || offsetMinutes > 840)
                {
                    SerializationDiagnostics.Poison(ref reader, "Invalid DateTimeOffset payload.");
                    return default;
                }

                long localTicks = utcTicks + (offsetMinutes * TimeSpan.TicksPerMinute);
                if (localTicks < DateTime.MinValue.Ticks || localTicks > DateTime.MaxValue.Ticks)
                {
                    SerializationDiagnostics.Poison(ref reader, "DateTimeOffset local ticks out of range.");
                    return default;
                }

                DateTimeOffset dto = new(localTicks, TimeSpan.FromMinutes(offsetMinutes));
                return System.Runtime.CompilerServices.Unsafe.As<DateTimeOffset, T>(ref dto);
            }
        }

        // General fallback for other unmanaged struct sizes (e.g. Guid, 12-byte, 32-byte).
        ref byte startBody = ref reader.GetSpanReference(size);
        T result = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<T>(ref startBody);
        reader.Advance(size);
        return result;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static T RejectOutOfRange(ref DataReader reader, T value)
    {
        if (CollectionGuard.IsOutOfRange(in value))
        {
            SerializationDiagnostics.Poison(ref reader, "Temporal value out of range.");
            return default;
        }

        return value;
    }
}
