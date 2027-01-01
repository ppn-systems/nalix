// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Snapshots;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Default <see cref="ITieredPageBacking{TRow}"/> of one table: pages go to the shared <see cref="TieredSwapFile"/>
/// when evicted dirty and come back from it or from the snapshot block they were loaded from.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
internal sealed class TieredPageBacking<TRow>(TieredStorageManager manager, TableId tableId, int pageSlotCapacity, bool compress)
    : ITieredPageBacking<TRow>
    where TRow : struct, ITableRow<TRow>
{
    private readonly TieredStorageManager _manager = manager;
    private readonly TableId _tableId = tableId;
    private readonly int _pageSlotCapacity = pageSlotCapacity;
    private readonly bool _compress = compress;

    public bool IsReadOnly => _manager.IsReadOnly;

    public void AddResidentBytes(long delta) => _manager.AddResidentBytes(delta);

    public void AddEvictedPages(int delta) => _manager.IncrementEvictedPageCount(delta);

    public void OnPageLoaded() => _manager.TrimWhileReading();

    public TRow[] ReadSwap(uint pageId)
    {
        long start = Stopwatch.GetTimestamp();
        TRow[] slots = TieredPageCodec.ReadPage<TRow>(_manager.SwapFile, _tableId, pageId, _pageSlotCapacity);
        _manager.RecordSwapRead(start);
        return slots;
    }

    public void WriteSwap(uint pageId, TRow[] slots, ulong[] occupiedBits, int liveRowCount)
    {
        long start = Stopwatch.GetTimestamp();
        TieredPageCodec.WritePage(_manager.SwapFile, _tableId, pageId, _pageSlotCapacity, slots, occupiedBits, liveRowCount, _compress);
        _manager.RecordSwapWrite(start);
    }

    public void ReleaseSwap(uint pageId) => _manager.SwapFile.Release(_tableId, pageId);

    public TRow[] ReadSnapshot(in SnapshotPageBlock block, uint pageId)
    {
        byte[] record = block.Source.RentBlock(block.Offset, block.Length, block.Hash);
        try
        {
            return TieredPageCodec.DecodeRecord<TRow>(record.AsSpan(0, block.Length), _tableId, pageId, _pageSlotCapacity, default);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(record);
        }
    }

    public byte[] RentSnapshotRecord(in SnapshotPageBlock block, out int length)
    {
        length = block.Length;
        return block.Source.RentBlock(block.Offset, block.Length, block.Hash);
    }

    public byte[] RentSwapRecord(uint pageId, out int length)
    {
        byte[] record = _manager.SwapFile.RentRead(_tableId, pageId, out length);
        try
        {
            TieredPageCodec.ValidateRecord(record.AsSpan(0, length), _tableId, pageId, _pageSlotCapacity);
            return record;
        }
        catch
        {
            BufferLease.ByteArrayPool.Return(record);
            throw;
        }
    }

    public byte[] EncodeRecord(uint pageId, TRow[] slots, ulong[] occupiedBits, int liveRowCount, out int length)
        => TieredPageCodec.EncodePage(_tableId, pageId, _pageSlotCapacity, slots, occupiedBits, liveRowCount, _compress, out length);
}
