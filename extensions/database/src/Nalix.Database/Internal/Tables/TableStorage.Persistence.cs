// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Collections;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Tables;

internal sealed partial class TableStorage<TKey, TRow>
{
    public int GetCommittedRowSize(RowAddress address, int deletedSavedRowIndex)
    {
        if (deletedSavedRowIndex >= 0)
        {
            return TRow.GetSerializedSize(in _savedRows[deletedSavedRowIndex]);
        }

        ref TRow rowRef = ref _pages[(int)address.PageId].GetRowRef(address.SlotIndex, address.Generation);
        return TRow.GetSerializedSize(in rowRef);
    }

    public void WriteCommittedRow(ref DataWriter writer, RowAddress address, int deletedSavedRowIndex)
    {
        if (deletedSavedRowIndex >= 0)
        {
            TRow.Write(ref writer, in _savedRows[deletedSavedRowIndex]);
            return;
        }

        ref TRow rowRef = ref _pages[(int)address.PageId].GetRowRef(address.SlotIndex, address.Generation);
        TRow.Write(ref writer, in rowRef);
    }

    public int GetSnapshotPayloadSize(out int rowCount)
    {
        int total = 0;
        int count = 0;

        for (int p = 0; p < _pages.Count; p++)
        {
            DataPage<TRow> page = _pages[p];
            if (page.LiveRowCount == 0)
            {
                continue;
            }

            TRow[]? tempTieredSlots = null;
            try
            {
                if (!page.IsResident && page.HasSwapFile && _tieredDevice is not null)
                {
                    tempTieredSlots = TieredPageCodec.ReadPage<TRow>(_tieredDevice, this.Schema.Id, page.PageId, _pageSlotCapacity);
                }

                page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
                while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
                {
                    TRow row;
                    if (tempTieredSlots is not null)
                    {
                        row = tempTieredSlots[slotIndex];
                    }
                    else if (!page.TryGetResidentRow(slotIndex, generation, out row) &&
                             !page.TryGetRow(slotIndex, generation, out row))
                    {
                        continue;
                    }

                    total += sizeof(int) + TRow.GetSerializedSize(in row);
                    count++;
                }
            }
            finally
            {
                if (tempTieredSlots is not null)
                {
                    ArrayPool<TRow>.Shared.Return(tempTieredSlots, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TRow>());
                }
            }
        }

        rowCount = count;
        return total;
    }

    public void WriteSnapshotRows(ref DataWriter writer)
    {
        for (int p = 0; p < _pages.Count; p++)
        {
            DataPage<TRow> page = _pages[p];
            if (page.LiveRowCount == 0)
            {
                continue;
            }

            TRow[]? tempTieredSlots = null;
            try
            {
                if (!page.IsResident && page.HasSwapFile && _tieredDevice is not null)
                {
                    tempTieredSlots = TieredPageCodec.ReadPage<TRow>(_tieredDevice, this.Schema.Id, page.PageId, _pageSlotCapacity);
                }

                page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
                while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
                {
                    TRow row;
                    if (tempTieredSlots is not null)
                    {
                        row = tempTieredSlots[slotIndex];
                    }
                    else if (!page.TryGetResidentRow(slotIndex, generation, out row) &&
                             !page.TryGetRow(slotIndex, generation, out row))
                    {
                        continue;
                    }

                    int rowBytes = TRow.GetSerializedSize(in row);
                    ChangeBatchFormat.WriteSnapshotRowHeader(ref writer, rowBytes);
                    TRow.Write(ref writer, in row);
                }
            }
            finally
            {
                if (tempTieredSlots is not null)
                {
                    ArrayPool<TRow>.Shared.Return(tempTieredSlots, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TRow>());
                }
            }
        }
    }

    public void WriteSnapshotStream(SnapshotChunkWriter writer)
    {
        IReadOnlyList<ColumnSchema> cols = this.Schema.Columns;
        writer.WriteUInt32(this.Schema.Id.Value);
        writer.WriteUInt32(this.Schema.SchemaHash);
        writer.WriteUInt64(_nextAutoIncrementValue);
        writer.WriteInt32(this.Count);
        writer.WriteInt32(cols.Count);

        for (int c = 0; c < cols.Count; c++)
        {
            ColumnSchema col = cols[c];
            writer.WriteUInt16(col.Ordinal);
            writer.WriteByte((byte)col.DataType);
            writer.WriteByte(col.IsKey ? (byte)1 : (byte)0);
            writer.WriteByte((byte)((col.IsAutoIncrement ? 1 : 0) | (col.IsNullable ? 2 : 0)));
            writer.WriteString(col.Name);
        }

        byte[] rowBuf = BufferLease.ByteArrayPool.Rent(4096);
        try
        {
            for (int p = 0; p < _pages.Count; p++)
            {
                DataPage<TRow> page = _pages[p];
                if (page.LiveRowCount == 0)
                {
                    continue;
                }

                TRow[]? tempTieredSlots = null;
                try
                {
                    if (!page.IsResident && page.HasSwapFile && _tieredDevice is not null)
                    {
                        tempTieredSlots = TieredPageCodec.ReadPage<TRow>(_tieredDevice, this.Schema.Id, page.PageId, _pageSlotCapacity);
                    }

                    page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
                    while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
                    {
                        TRow row;
                        if (tempTieredSlots is not null)
                        {
                            row = tempTieredSlots[slotIndex];
                        }
                        else if (!page.TryGetResidentRow(slotIndex, generation, out row) &&
                                 !page.TryGetRow(slotIndex, generation, out row))
                        {
                            continue;
                        }

                        int rowBytes = TRow.GetSerializedSize(in row);
                        writer.WriteInt32(rowBytes);

                        if (rowBytes == 0)
                        {
                            continue;
                        }

                        if (rowBytes > rowBuf.Length)
                        {
                            BufferLease.ByteArrayPool.Return(rowBuf);
                            rowBuf = BufferLease.ByteArrayPool.Rent(rowBytes);
                        }

                        DataWriter rowWriter = new(rowBuf.AsSpan(0, rowBytes));
                        TRow.Write(ref rowWriter, in row);
                        writer.WriteBytes(rowBuf.AsSpan(0, rowWriter.WrittenCount));
                    }
                }
                finally
                {
                    if (tempTieredSlots is not null)
                    {
                        ArrayPool<TRow>.Shared.Return(tempTieredSlots, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TRow>());
                    }
                }
            }
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rowBuf);
        }
    }

    public void ReadSnapshotStream(SnapshotChunkReader reader, int rowCount, ulong nextAutoIncrementValue)
    {
        this.ClearAll();
        _nextAutoIncrementValue = nextAutoIncrementValue;

        if (rowCount == 0)
        {
            return;
        }

        byte[] rowBuf = BufferLease.ByteArrayPool.Rent(4096);
        try
        {
            for (int i = 0; i < rowCount; i++)
            {
                int rowLen = reader.ReadInt32();
                if (rowLen < 0)
                {
                    throw new DatabaseCorruptionException($"Snapshot row length {rowLen} is invalid.");
                }

                if (rowLen > rowBuf.Length)
                {
                    BufferLease.ByteArrayPool.Return(rowBuf);
                    rowBuf = BufferLease.ByteArrayPool.Rent(rowLen);
                }

                Span<byte> rowSpan = rowBuf.AsSpan(0, rowLen);
                reader.ReadExact(rowSpan);

                DataReader rowReader = new(rowSpan);
                TRow row = TRow.Read(ref rowReader);
                if (rowReader.BytesRemaining != 0)
                {
                    throw new DatabaseSchemaMismatchException($"Snapshot row byte layout mismatch for table '{this.Schema.Name}'.");
                }

                this.ApplyUpsert(in row);
            }
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rowBuf);
        }
    }

    public void ReadSnapshotStreamCompatible(
        SnapshotChunkReader reader,
        int rowCount,
        ulong nextAutoIncrementValue,
        ReadOnlySpan<ColumnSchema> sourceColumns)
    {
        this.ClearAll();
        _nextAutoIncrementValue = nextAutoIncrementValue;

        if (rowCount == 0)
        {
            return;
        }

        byte[] rowBuf = BufferLease.ByteArrayPool.Rent(4096);
        try
        {
            for (int i = 0; i < rowCount; i++)
            {
                int rowLen = reader.ReadInt32();
                if (rowLen < 0)
                {
                    throw new DatabaseCorruptionException($"Snapshot row length {rowLen} is invalid.");
                }

                if (rowLen > rowBuf.Length)
                {
                    BufferLease.ByteArrayPool.Return(rowBuf);
                    rowBuf = BufferLease.ByteArrayPool.Rent(rowLen);
                }

                Span<byte> rowSpan = rowBuf.AsSpan(0, rowLen);
                reader.ReadExact(rowSpan);

                DataReader rowReader = new(rowSpan);
                TRow row = TRow.ReadCompatible(ref rowReader, sourceColumns);
                if (rowReader.BytesRemaining != 0)
                {
                    throw new DatabaseSchemaMismatchException($"Compatible snapshot row byte layout mismatch for table '{this.Schema.Name}'.");
                }

                this.ApplyUpsert(in row);
            }
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rowBuf);
        }
    }

    public void ApplyWalOperation(
        ChangeAction action,
        ReadOnlySpan<byte> rowBytes,
        uint writerSchemaHash,
        ColumnSchema[] writerColumns,
        bool allowAutomaticSchemaUpgrade)
    {
        DataReader reader = new(rowBytes);
        TRow row;
        if (writerSchemaHash != this.Schema.SchemaHash)
        {
            if (!allowAutomaticSchemaUpgrade)
            {
                throw new DatabaseSchemaMismatchException(
                    $"WAL schema mismatch for table '{this.Schema.Name}' (expected 0x{this.Schema.SchemaHash:X8}, found 0x{writerSchemaHash:X8}).");
            }

            row = TRow.ReadCompatible(ref reader, writerColumns);
        }
        else
        {
            row = TRow.Read(ref reader);
        }

        if (reader.BytesRemaining != 0)
        {
            throw new DatabaseSchemaMismatchException($"WAL row byte layout mismatch for table '{this.Schema.Name}'.");
        }

        TKey key = TRow.GetKey(in row);

        switch (action)
        {
            case ChangeAction.Insert:
            case ChangeAction.Update:
                if (_isAutoIncrement)
                {
                    ulong numericKey = ToUInt64(key);
                    if (numericKey > _nextAutoIncrementValue)
                    {
                        _nextAutoIncrementValue = numericKey;
                    }
                }

                this.ApplyUpsert(in row);
                break;

            case ChangeAction.Delete:
                if (_primaryIndex.TryGetValue(key, out RowAddress delAddr))
                {
                    DataPage<TRow> page = _pages[(int)delAddr.PageId];
                    if (page.TryGetRow(delAddr.SlotIndex, delAddr.Generation, out TRow existing))
                    {
                        for (int i = 0; i < _secondaryIndexes.Length; i++)
                        {
                            _secondaryIndexes[i].Remove(delAddr, in existing);
                        }
                    }

                    _ = _primaryIndex.Remove(key);
                    page.FreeSlot(delAddr.SlotIndex, delAddr.Generation);
                    this.MarkPageHasFreeSlot(delAddr.PageId);
                }
                break;
            case ChangeAction.None:
            default:
                break;
        }
    }

    public void UndoInsert(RowAddress address)
    {
        DataPage<TRow> page = _pages[(int)address.PageId];
        if (!page.TryGetRow(address.SlotIndex, address.Generation, out TRow row))
        {
            return;
        }

        TKey key = TRow.GetKey(in row);
        _ = _primaryIndex.Remove(key);

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Remove(address, in row);
        }

        page.FreeSlot(address.SlotIndex, address.Generation);
        this.MarkPageHasFreeSlot(address.PageId);
        _ = unchecked(_mutationVersion++);
    }

    public void UndoUpdate(RowAddress address, int savedRowIndex)
    {
        DataPage<TRow> page = _pages[(int)address.PageId];
        ref TRow currentRef = ref page.GetRowRef(address.SlotIndex, address.Generation);
        TRow oldRow = _savedRows[savedRowIndex];

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Update(address, in currentRef, in oldRow);
        }

        currentRef = oldRow;
        page.NotifyRowUpdated(address.SlotIndex, in oldRow);
        _ = unchecked(_mutationVersion++);
    }

    public void UndoDelete(RowAddress address, int savedRowIndex)
    {
        TRow restored = _savedRows[savedRowIndex];
        DataPage<TRow> page = _pages[(int)address.PageId];
        page.RestoreSlotAt(address.SlotIndex, address.Generation, in restored);

        TKey key = TRow.GetKey(in restored);
        _ = _primaryIndex.TryAdd(key, address);

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Insert(address, in restored);
        }

        _ = unchecked(_mutationVersion++);
    }

    public void PrepareWalBatchOperation(
        ChangeAction action,
        ReadOnlySpan<byte> rowPayload,
        uint writerSchemaHash,
        ColumnSchema[] writerColumns,
        bool allowAutomaticSchemaUpgrade)
    {
        if (action is ChangeAction.None or ChangeAction.Insert)
        {
            return;
        }

        TRow row = this.DecodeWalRow(rowPayload, writerSchemaHash, writerColumns, allowAutomaticSchemaUpgrade);
        TKey key = TRow.GetKey(in row);

        if (action == ChangeAction.Delete)
        {
            if (_primaryIndex.TryGetValue(key, out RowAddress delAddr))
            {
                DataPage<TRow> page = _pages[(int)delAddr.PageId];
                if (page.TryGetRow(delAddr.SlotIndex, delAddr.Generation, out TRow existing))
                {
                    for (int i = 0; i < _secondaryIndexes.Length; i++)
                    {
                        _secondaryIndexes[i].Remove(delAddr, in existing);
                    }
                }

                _ = _primaryIndex.Remove(key);
                page.FreeSlot(delAddr.SlotIndex, delAddr.Generation);
                this.MarkPageHasFreeSlot(delAddr.PageId);
            }

            return;
        }

        if (action == ChangeAction.Update && _primaryIndex.TryGetValue(key, out RowAddress addr))
        {
            DataPage<TRow> page = _pages[(int)addr.PageId];
            if (page.TryGetRow(addr.SlotIndex, addr.Generation, out TRow existing))
            {
                for (int i = 0; i < _secondaryIndexes.Length; i++)
                {
                    _secondaryIndexes[i].Remove(addr, in existing);
                }

                _walDetachedAddresses ??= [];
                _ = _walDetachedAddresses.Add(addr);
            }
        }
    }

    public void CommitWalBatchOperation(
        ChangeAction action,
        ReadOnlySpan<byte> rowPayload,
        uint writerSchemaHash,
        ColumnSchema[] writerColumns,
        bool allowAutomaticSchemaUpgrade)
    {
        if (action is ChangeAction.None or ChangeAction.Delete)
        {
            return;
        }

        TRow row = this.DecodeWalRow(rowPayload, writerSchemaHash, writerColumns, allowAutomaticSchemaUpgrade);
        TKey key = TRow.GetKey(in row);

        if (action == ChangeAction.Update &&
            _primaryIndex.TryGetValue(key, out RowAddress addr) &&
            _walDetachedAddresses is not null &&
            _walDetachedAddresses.Remove(addr))
        {
            if (_isAutoIncrement)
            {
                ulong numericKey = ToUInt64(key);
                if (numericKey > _nextAutoIncrementValue)
                {
                    _nextAutoIncrementValue = numericKey;
                }
            }

            DataPage<TRow> page = _pages[(int)addr.PageId];
            page.GetRowRef(addr.SlotIndex, addr.Generation) = row;
            page.NotifyRowUpdated(addr.SlotIndex, in row);
            for (int i = 0; i < _secondaryIndexes.Length; i++)
            {
                _secondaryIndexes[i].Insert(addr, in row);
            }

            return;
        }

        this.ApplyUpsert(in row);
    }

    private TRow DecodeWalRow(
        ReadOnlySpan<byte> rowPayload,
        uint writerSchemaHash,
        ColumnSchema[] writerColumns,
        bool allowAutomaticSchemaUpgrade)
    {
        DataReader reader = new(rowPayload);
        TRow row;
        if (writerSchemaHash != this.Schema.SchemaHash)
        {
            if (!allowAutomaticSchemaUpgrade)
            {
                throw new DatabaseSchemaMismatchException(
                    $"WAL schema mismatch for table '{this.Schema.Name}' (expected 0x{this.Schema.SchemaHash:X8}, found 0x{writerSchemaHash:X8}).");
            }

            row = TRow.ReadCompatible(ref reader, writerColumns);
        }
        else
        {
            row = TRow.Read(ref reader);
        }

        if (reader.BytesRemaining != 0)
        {
            throw new DatabaseSchemaMismatchException($"WAL row byte layout mismatch for table '{this.Schema.Name}'.");
        }

        return row;
    }

    private void ApplyUpsert(in TRow row)
    {
        TKey key = TRow.GetKey(in row);
        if (_isAutoIncrement)
        {
            ulong numericKey = ToUInt64(key);
            if (numericKey > _nextAutoIncrementValue)
            {
                _nextAutoIncrementValue = numericKey;
            }
        }

        if (_primaryIndex.TryGetValue(key, out RowAddress existingAddr))
        {
            DataPage<TRow> page = _pages[(int)existingAddr.PageId];
            ref TRow oldRef = ref page.GetRowRef(existingAddr.SlotIndex, existingAddr.Generation);
            for (int i = 0; i < _secondaryIndexes.Length; i++)
            {
                _secondaryIndexes[i].Update(existingAddr, in oldRef, in row);
            }

            oldRef = row;
            page.NotifyRowUpdated(existingAddr.SlotIndex, in row);
            return;
        }

        int pagesBefore = _pages.Count;
        RowAddress addr = this.AllocateSlot(out DataPage<TRow> newPage);
        newPage.SetRowUnchecked(addr.SlotIndex, in row);
        _ = _primaryIndex.TryAdd(key, addr);
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Insert(addr, in row);
        }

        if (_pages.Count > pagesBefore)
        {
            _tieredManager?.EvictIfOverBudget();
        }
    }

    public void BindTieredStorage(IStorageDevice device, TieredStorageManager manager, bool compressSwap)
    {
        if (this.Schema.EvictionPolicy != Abstractions.Attributes.TableEvictionPolicy.Tiered || this.Schema.IsEphemeral)
        {
            return;
        }

        _tieredDevice = device;
        _tieredManager = manager;
        _compressTieredSwap = compressSwap;
        _tieredFaultLoader = pageId =>
        {
            long start = Stopwatch.GetTimestamp();
            TRow[] hydrated = TieredPageCodec.ReadPage<TRow>(device, this.Schema.Id, pageId, _pageSlotCapacity);
            manager.IncrementEvictedPageCount(-1);
            manager.RecordSwapRead(start);
            return hydrated;
        };
        _tieredEvictor = (pageId, slots, occupiedBits, liveCount) =>
        {
            long start = Stopwatch.GetTimestamp();
            TieredPageCodec.WritePage(device, this.Schema.Id, pageId, _pageSlotCapacity, slots, occupiedBits, liveCount, compressSwap);
            manager.RecordSwapWrite(start);
        };
        _tieredBytesDelta = manager.AddResidentBytes;
        _tieredSwapDeleter = pageId => device.DeleteFile(TieredPageCodec.GetSwapFileName(this.Schema.Id, pageId));
        _tieredEvictedDelta = manager.IncrementEvictedPageCount;
    }

    public void CollectTieredEvictionCandidates(ref PooledValueBuffer<TieredPageCandidate> candidates, int minResidentPagesToKeep)
    {
        if (_tieredManager is null || _pages.Count == 0)
        {
            return;
        }

        PooledValueBuffer<TieredPageCandidate> local = new(16);
        try
        {
            for (int i = 0; i < _pages.Count; i++)
            {
                DataPage<TRow> page = _pages[i];
                if (page.IsResident)
                {
                    local.Add(new TieredPageCandidate(this, page.PageId, page.LastAccessSequence, page.ResidentBytes));
                }
            }

            if (local.Count <= minResidentPagesToKeep)
            {
                return;
            }

            Span<TieredPageCandidate> sorted = local.MutableSpan;
            sorted.Sort(static (a, b) => a.LastAccessSequence.CompareTo(b.LastAccessSequence));
            int evictable = sorted.Length - minResidentPagesToKeep;
            for (int i = 0; i < evictable; i++)
            {
                candidates.Add(in sorted[i]);
            }
        }
        finally
        {
            local.Dispose();
        }
    }

    public bool TryEvictPage(uint pageId)
    {
        if ((int)pageId >= _pages.Count)
        {
            return false;
        }

        DataPage<TRow> page = _pages[(int)pageId];
        if (page.TryEvict())
        {
            if (page.HasSwapFile)
            {
                _tieredManager?.IncrementEvictedPageCount(1);
            }

            return true;
        }

        return false;
    }

    public void CollectReferencedBlobs(HashSet<BlobId> liveBlobs)
    {
        for (int p = 0; p < _pages.Count; p++)
        {
            DataPage<TRow> page = _pages[p];
            bool wasEvicted = !page.IsResident;
            page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
            while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
            {
                if (page.TryGetRow(slotIndex, generation, out TRow row))
                {
                    TRow.CollectReferencedBlobs(in row, liveBlobs);
                }
            }

            if (wasEvicted && page.ReleaseCleanSwap())
            {
                _tieredManager?.IncrementEvictedPageCount(1);
            }
        }
    }

    public IMvccTableSnapshot CaptureMvccSnapshot()
    {
        if (this.Count == 0 || _pages.Count == 0)
        {
            return new MvccTableSnapshot<TRow>(this.Schema.Id, [], 0);
        }

        List<MvccPagePin<TRow>> pins = new(_pages.Count);
        int totalRows = 0;
        try
        {
            for (int p = 0; p < _pages.Count; p++)
            {
                DataPage<TRow> page = _pages[p];
                if (page.TryCaptureMvccPin(out MvccPagePin<TRow> pin))
                {
                    pins.Add(pin);
                    totalRows += page.LiveRowCount;
                }
            }

            return new MvccTableSnapshot<TRow>(this.Schema.Id, [.. pins], totalRows);
        }
        catch
        {
            Span<MvccPagePin<TRow>> captured = CollectionsMarshal.AsSpan(pins);
            for (int k = 0; k < captured.Length; k++)
            {
                captured[k].Release();
            }

            throw;
        }
    }
}
