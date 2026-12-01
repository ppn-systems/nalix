// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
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

        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            return default(T) is null ? sizeof(byte) : Unsafe.SizeOf<T>();
        }

        return sizeof(byte);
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
