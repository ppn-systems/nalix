// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Snapshots;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Default <see cref="ITieredPageBacking{TRow}"/> of one table: pages go to the shared <see cref="TieredSwapFile"/>
/// when evicted dirty and come back from it or from the snapshot block they were loaded from.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <param name="manager">The memory accounting and the swap file.</param>
/// <param name="tableId">The table.</param>
/// <param name="pageSlotCapacity">The number of slots of a page.</param>
/// <param name="compress">Whether records are compressed.</param>
/// <param name="describeDamage">Records that a page cannot be read from its snapshot block and returns the exception to throw.</param>
internal sealed class TieredPageBacking<TRow>(
    TieredStorageManager manager,
    TableId tableId,
    int pageSlotCapacity,
    bool compress,
    Func<uint, Exception, Exception> describeDamage)
    : ITieredPageBacking<TRow>
    where TRow : struct, ITableRow<TRow>
{
    private readonly TieredStorageManager _manager = manager;
    private readonly TableId _tableId = tableId;
    private readonly int _pageSlotCapacity = pageSlotCapacity;
    private readonly bool _compress = compress;
    private readonly Func<uint, Exception, Exception> _describeDamage = describeDamage;

    public bool IsReadOnly => _manager.IsReadOnly;

    public void AddResidentBytes(long delta) => _manager.AddResidentBytes(delta);

    public void AddEvictedPages(int delta) => _manager.IncrementEvictedPageCount(delta);

    public void OnPageLoaded() => _manager.TrimWhileReading();

    public EncodedPage ReadSwap(uint pageId)
    {
        long start = Stopwatch.GetTimestamp();
        byte[] record = _manager.SwapFile.RentRead(_tableId, pageId, out int length);
        try
        {
            EncodedPage page = TieredPageCodec.OpenRecord(record.AsSpan(0, length), _tableId, pageId, _pageSlotCapacity);
            _manager.RecordSwapRead(start);
            return page;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(record);
        }
    }

    public void WriteSwap(uint pageId, TRow[] slots, ulong[] occupiedBits, int liveRowCount)
    {
        long start = Stopwatch.GetTimestamp();
        TieredPageCodec.WritePage(_manager.SwapFile, _tableId, pageId, _pageSlotCapacity, slots, occupiedBits, liveRowCount, _compress);
        _manager.RecordSwapWrite(start);
    }

    public void ReleaseSwap(uint pageId) => _manager.SwapFile.Release(_tableId, pageId);

    public EncodedPage ReadSnapshot(in SnapshotPageBlock block, uint pageId)
    {
        byte[] record = this.RentSnapshotRecord(in block, pageId, out int length);
        try
        {
            return TieredPageCodec.OpenRecord(record.AsSpan(0, length), _tableId, pageId, _pageSlotCapacity);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(record);
        }
    }

    public bool TryDecodeRow(EncodedPage page, int slotIndex, out TRow row) => TieredPageCodec.TryDecodeRow(page, slotIndex, out row);

    public void DecodeRows(EncodedPage page, TRow[] slots) => TieredPageCodec.DecodeRows(page, slots);

    public TRow[] DecodeRows(EncodedPage page) => TieredPageCodec.DecodeRows<TRow>(page);

    public void CountDroppedRowBytes(long bytes) => _manager.CountDroppedRowBytes(bytes);

    public void RetireSlots(CowPageSlab<TRow> slots, long bytes) => _manager.Retire(slots, bytes);

    public byte[] RentSnapshotRecord(in SnapshotPageBlock block, uint pageId, out int length)
    {
        length = block.Length;
        try
        {
            return block.Source.RentBlock(block.Offset, block.Length, block.Hash);
        }
        catch (Exception ex) when (RescueRecorder.IsDamage(ex))
        {
            throw _describeDamage(pageId, ex);
        }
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
