// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Shared size model used by <see cref="ITableIndex{TRow}.EstimateResidentBytes"/> and
/// <see cref="DirectKeyMap{TKey}.EstimateResidentBytes"/>. The numbers are estimates of managed heap use
/// (object headers, array headers and hash table load factor included), not exact measurements.
/// </summary>
internal static class IndexMemoryEstimate
{
    private const long ObjectHeaderBytes = 24L;

    // A Dictionary/HashSet is sized to a prime above the entry count and grows by doubling, so it is on average
    // about a third larger than its live entries; each entry also owns a 4-byte bucket slot.
    private const int HashLoadNumerator = 4;
    private const int HashLoadDenominator = 3;

    /// <summary>Estimates a <see cref="Dictionary{TKey, TValue}"/> holding <paramref name="count"/> entries.</summary>
    /// <param name="count">The number of live entries.</param>
    /// <param name="keySize">The in-entry size of the key.</param>
    /// <param name="valueSize">The in-entry size of the value.</param>
    public static long Dictionary(int count, int keySize, int valueSize)
    {
        if (count <= 0)
        {
            return 0L;
        }

        // Entry layout: hashCode (4) + next (4) + key + value, plus one 4-byte bucket slot per entry.
        long perEntry = 8L + keySize + valueSize + 4L;
        return ObjectHeaderBytes + (count * perEntry * HashLoadNumerator / HashLoadDenominator);
    }

    /// <summary>Estimates a <see cref="HashSet{T}"/> holding <paramref name="count"/> items.</summary>
    public static long HashSet(int count, int itemSize) => Dictionary(count, itemSize, 0);

    /// <summary>Estimates the heap owned by the overflow set of <paramref name="bucket"/> (zero for inline buckets).</summary>
    public static long BucketOverflow(in AddressBucket bucket)
    {
        HashSet<RowAddress>? overflow = bucket.Overflow;
        return overflow is null ? 0L : Dictionary(overflow.Count, Unsafe.SizeOf<RowAddress>(), 0);
    }

    /// <summary>
    /// Estimates heap kept alive by an index key beyond its in-entry size (<see cref="string"/>, <see cref="byte"/>[],
    /// and <see cref="ReadOnlyMemory{T}"/>) without boxing value types.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long KeyPayload<TColumn>(in TColumn key)
    {
        if (typeof(TColumn) == typeof(string))
        {
            string? text = Unsafe.As<TColumn, string?>(ref Unsafe.AsRef(in key));
            return text is null ? 0L : ObjectHeaderBytes + 6L + (2L * text.Length);
        }

        if (typeof(TColumn) == typeof(byte[]))
        {
            byte[]? bytes = Unsafe.As<TColumn, byte[]?>(ref Unsafe.AsRef(in key));
            return bytes is null ? 0L : ObjectHeaderBytes + bytes.Length;
        }

        if (typeof(TColumn) == typeof(ReadOnlyMemory<byte>))
        {
            ReadOnlyMemory<byte> rom = Unsafe.As<TColumn, ReadOnlyMemory<byte>>(ref Unsafe.AsRef(in key));
            return rom.IsEmpty ? 0L : ObjectHeaderBytes + rom.Length;
        }

        return 0L;
    }
}
