// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Serialization.Internal;

internal static class CollectionGuard
{
    public const int MaxInitialCapacity = 4096;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SafeInitialCapacity(int count) => count > MaxInitialCapacity ? MaxInitialCapacity : count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int MinSerializedSize<T>()
    {
        if (typeof(T) == typeof(string))
        {
            return sizeof(int);
        }

        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && IsWrittenAtFullSize<T>())
        {
            return Unsafe.SizeOf<T>();
        }

        return sizeof(byte);
    }

    /// <summary>
    /// Whether every <typeparamref name="T"/> value is written as exactly <c>Unsafe.SizeOf&lt;T&gt;()</c> bytes:
    /// the built-in unmanaged types and enums. Other value types (value tuples, generated struct formatters)
    /// are written field by field and can take fewer bytes than their padded in-memory size.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWrittenAtFullSize<T>()
        => typeof(T).IsEnum
        || typeof(T) == typeof(bool) || typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte)
        || typeof(T) == typeof(char) || typeof(T) == typeof(short) || typeof(T) == typeof(ushort)
        || typeof(T) == typeof(int) || typeof(T) == typeof(uint) || typeof(T) == typeof(long)
        || typeof(T) == typeof(ulong) || typeof(T) == typeof(float) || typeof(T) == typeof(double)
        || typeof(T) == typeof(decimal) || typeof(T) == typeof(Half) || typeof(T) == typeof(Int128)
        || typeof(T) == typeof(UInt128) || typeof(T) == typeof(Guid) || typeof(T) == typeof(DateTime)
        || typeof(T) == typeof(DateTimeOffset) || typeof(T) == typeof(TimeSpan) || typeof(T) == typeof(DateOnly)
        || typeof(T) == typeof(TimeOnly);

    /// <summary>
    /// Whether <typeparamref name="T"/> has a canonical wire form that differs from its in-memory layout
    /// (<see cref="decimal"/> and <see cref="DateTimeOffset"/>), or raw bytes that can fall outside its range
    /// (<see cref="DateTime"/>, <see cref="DateOnly"/> and <see cref="TimeOnly"/>), so collections of it must be
    /// written and read element by element through its formatter instead of as one raw block. The formatter
    /// rejects payloads that would build an invalid value, such as a decimal scale above 28, an offset beyond
    /// 14 hours or a tick count past <see cref="DateTime.MaxValue"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasCanonicalWireForm<T>()
        => typeof(T) == typeof(decimal) || typeof(T) == typeof(DateTimeOffset)
        || typeof(T) == typeof(DateTime) || typeof(T) == typeof(DateOnly) || typeof(T) == typeof(TimeOnly);

    /// <summary>
    /// Whether <paramref name="value"/>, read as raw bytes, is a <see cref="DateTime"/>, <see cref="DateOnly"/> or
    /// <see cref="TimeOnly"/> outside its type's range. These types store a bare tick or day count and do not check
    /// it, so such a value compares above <c>MaxValue</c>, formats as garbage and throws from later arithmetic.
    /// Always false for any other <typeparamref name="T"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsOutOfRange<T>(in T value)
    {
        if (typeof(T) == typeof(DateTime))
        {
            return Unsafe.As<T, DateTime>(ref Unsafe.AsRef(in value)).Ticks > DateTime.MaxValue.Ticks;
        }

        if (typeof(T) == typeof(DateOnly))
        {
            return (uint)Unsafe.As<T, DateOnly>(ref Unsafe.AsRef(in value)).DayNumber > (uint)DateOnly.MaxValue.DayNumber;
        }

        if (typeof(T) == typeof(TimeOnly))
        {
            return (ulong)Unsafe.As<T, TimeOnly>(ref Unsafe.AsRef(in value)).Ticks > (ulong)TimeOnly.MaxValue.Ticks;
        }

        return false;
    }

    /// <summary>
    /// Rewrites every non-zero byte of a raw-copied <see cref="bool"/> block as 1, so each element reads the way
    /// <c>UnmanagedFormatter&lt;bool&gt;</c> and <c>DataReaderExtensions.ReadBoolean</c> read a single value.
    /// A raw byte of 2 would otherwise build a bool that is neither true nor false for Equals, GetHashCode and
    /// set or key lookups. Does nothing for any other <typeparamref name="T"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void NormalizeBooleans<T>(Span<T> values)
    {
        if (typeof(T) != typeof(bool))
        {
            return;
        }

        Span<byte> bytes = MemoryMarshal.CreateSpan(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(values)), values.Length);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] > 1)
            {
                bytes[i] = 1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryEnsureRead<T>(ref DataReader reader, int count)
        => TryEnsureRead(ref reader, count, MinSerializedSize<T>());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryEnsureRead(ref DataReader reader, int count, int bytesPerElement)
    {
        if (count < 0 || count > SerializationStaticOptions.Instance.MaxArrayLength)
        {
            SerializationDiagnostics.Poison(ref reader, "Out of bounds read");
            return false;
        }

        long minimumBytes = (long)count * bytesPerElement;
        if (minimumBytes > int.MaxValue)
        {
            SerializationDiagnostics.Poison(ref reader, "Out of bounds read");
            return false;
        }

        if (reader.BytesRemaining < minimumBytes)
        {
            SerializationDiagnostics.Poison(ref reader, "Out of bounds read");
            return false;
        }

        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static bool TryEnsureCan(ref DataReader reader, int count, int elementSize, out int totalBytes)
    {
        if (count < 0 || count > SerializationStaticOptions.Instance.MaxArrayLength)
        {
            totalBytes = 0;
            SerializationDiagnostics.Poison(ref reader, "Out of bounds read");
            return false;
        }

        long totalBytesLong = (long)count * elementSize;
        if (totalBytesLong > int.MaxValue)
        {
            totalBytes = 0;
            SerializationDiagnostics.Poison(ref reader, "Out of bounds read");
            return false;
        }

        totalBytes = (int)totalBytesLong;
        if (reader.BytesRemaining < totalBytes)
        {
            SerializationDiagnostics.Poison(ref reader, "Out of bounds read");
            return false;
        }

        return true;
    }
}
