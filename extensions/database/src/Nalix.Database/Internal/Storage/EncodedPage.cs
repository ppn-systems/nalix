// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// The verified payload of a page that was read from disk and whose rows are not all decoded yet.
/// </summary>
/// <remarks>
/// Most reads over the budget need one row of a page. Decoding only that one saves the strings of all the others. Not thread-safe:
/// the page uses it under its gate. The buffers are pooled, so it must not be used after <see cref="Release"/>.
/// </remarks>
/// <param name="tableId">The table.</param>
/// <param name="pageId">The page.</param>
/// <param name="capacitySlots">The number of slots of the page.</param>
/// <param name="rowCount">The number of rows in the payload.</param>
/// <param name="payload">A buffer of <see cref="BufferLease.ByteArrayPool"/>, which the page takes over.</param>
/// <param name="payloadLength">The number of bytes used.</param>
internal sealed class EncodedPage(TableId tableId, uint pageId, int capacitySlots, int rowCount, byte[] payload, int payloadLength)
{
    private int[]? _rowStarts;
    private int[]? _rowLengths;
    private int _readsBeforeFullDecode = rowCount / 4;

    public TableId TableId => tableId;

    public uint PageId => pageId;

    public int CapacitySlots => capacitySlots;

    public int RowCount => rowCount;

    /// <summary>Gets the memory that the payload holds.</summary>
    public int PayloadBytes => payload.Length;

    public ReadOnlySpan<byte> Payload => payload.AsSpan(0, payloadLength);

    /// <summary>Gets a value indicating whether the places of the rows are known, which reading single rows needs.</summary>
    [MemberNotNullWhen(true, nameof(_rowStarts), nameof(_rowLengths))]
    public bool HasRowIndex => _rowStarts is not null && _rowLengths is not null;

    /// <summary>
    /// Counts one read of a row, and returns <see langword="true"/> once the page is read so much that decoding the rest at once is
    /// cheaper than going on row by row.
    /// </summary>
    public bool CountRead() => --_readsBeforeFullDecode < 0;

    public void CreateRowIndex()
    {
        _rowStarts = ArrayPool<int>.Shared.Rent(capacitySlots);
        _rowLengths = ArrayPool<int>.Shared.Rent(capacitySlots);
        Array.Clear(_rowStarts, 0, capacitySlots);
    }

    public void SetRow(int slotIndex, int start, int length)
    {
        _rowStarts![slotIndex] = start;
        _rowLengths![slotIndex] = length;
    }

    /// <summary>Returns the bytes of the row in a slot. Empty when it is already decoded, or the slot holds no row.</summary>
    public ReadOnlySpan<byte> GetRow(int slotIndex)
        => _rowStarts![slotIndex] is > 0 and int start ? payload.AsSpan(start, _rowLengths![slotIndex]) : default;

    public void MarkDecoded(int slotIndex) => _rowStarts![slotIndex] = 0;

    public void Release()
    {
        if (this.HasRowIndex)
        {
            ArrayPool<int>.Shared.Return(_rowStarts);
            ArrayPool<int>.Shared.Return(_rowLengths);
        }

        BufferLease.ByteArrayPool.Return(payload);
    }
}
