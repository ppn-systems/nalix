// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Tables;

/// <summary>
/// Page-addressable snapshot layout of <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> tables.
/// </summary>
/// <remarks>
/// The table payload is a directory (page count, slot capacity, then per page: id, block offset, block length, XxHash32 of the
/// block, live row count, generations, occupancy bits). Each non-empty page is stored as one block that has exactly the format
/// of a swap record, in its own frame between the stream chunks. The directory lives in the checksummed chunk stream, the blocks
/// are verified with the directory hash, so a clean evicted page can be dropped without a swap write and read back from the snapshot.
/// </remarks>
internal sealed partial class TableStorage<TKey, TRow>
{
    private const byte SnapshotLayoutRows = 0;
    private const byte SnapshotLayoutPages = 1;
    private const int DirectoryHeadBytes = 24;

    private SnapshotPageSource? _pageSource;
    private List<PendingPage>? _pendingPages;
    private uint _pendingMutationVersion;

    public bool HasPendingSnapshotPages => _pendingPages is not null;

    public void ClearPendingSnapshotPages() => _pendingPages = null;

    /// <summary>
    /// Points every page at its block in the snapshot that was just committed, so pages become clean with respect to it,
    /// their swap images are released and the previous snapshot file is no longer referenced by this table.
    /// </summary>
    public void AdoptCommittedSnapshot(SnapshotPageSource source)
    {
        List<PendingPage>? pending = _pendingPages;
        _pendingPages = null;
        if (pending is null || pending.Count != _pages.Count || _pendingMutationVersion != _mutationVersion)
        {
            // The table changed after the snapshot was written: its pages keep pointing at the previous snapshot.
            return;
        }

        for (int p = 0; p < pending.Count; p++)
        {
            PendingPage entry = pending[p];
            _pages[p].RebaseOnSnapshot(entry.Length > 0 ? new SnapshotPageBlock(source, entry.Offset, entry.Length, entry.Hash) : null);
        }

        SnapshotPageSource? previous = _pageSource;
        source.AddRef();
        _pageSource = source;
        previous?.Release();
    }

    private void WriteSnapshotPages(SnapshotChunkWriter writer)
    {
        int words = (_pageSlotCapacity + 63) >> 6;
        int entryBytes = DirectoryHeadBytes + (words * sizeof(ulong)) + (_pageSlotCapacity * sizeof(ushort));
        byte[] entry = BufferLease.ByteArrayPool.Rent(entryBytes);
        ulong[] bits = new ulong[words];
        ushort[] generations = new ushort[_pageSlotCapacity];
        List<PendingPage> pending = new(_pages.Count);
        try
        {
            writer.WriteInt32(_pages.Count);
            writer.WriteInt32(_pageSlotCapacity);

            for (int p = 0; p < _pages.Count; p++)
            {
                DataPage<TRow> page = _pages[p];
                long offset = -1L;
                int length = 0;
                uint hash = 0;
                if (page.LiveRowCount > 0)
                {
                    byte[] record = page.RentSnapshotRecord(out length);
                    try
                    {
                        offset = writer.AppendBlock(record.AsSpan(0, length), out hash);
                    }
                    finally
                    {
                        BufferLease.ByteArrayPool.Return(record);
                    }
                }

                page.CopyDirectoryState(bits, generations);
                Span<byte> span = entry.AsSpan(0, entryBytes);
                BinaryPrimitives.WriteUInt32LittleEndian(span[..4], page.PageId);
                BinaryPrimitives.WriteInt64LittleEndian(span.Slice(4, 8), offset);
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(12, 4), length);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), hash);
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(20, 4), page.LiveRowCount);
                int position = DirectoryHeadBytes;
                for (int g = 0; g < generations.Length; g++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(position, sizeof(ushort)), generations[g]);
                    position += sizeof(ushort);
                }

                for (int w = 0; w < bits.Length; w++)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(position, sizeof(ulong)), bits[w]);
                    position += sizeof(ulong);
                }

                writer.WriteBytes(span);
                pending.Add(new PendingPage(offset, length, hash));
            }

            _pendingPages = pending;
            _pendingMutationVersion = _mutationVersion;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(entry);
        }
    }

    private void ReadSnapshotPages(
        SnapshotChunkReader reader,
        int rowCount,
        bool compatible,
        ReadOnlySpan<ColumnSchema> sourceColumns,
        RescueRecorder? rescue)
    {
        int pageCount = reader.ReadInt32();
        int capacity = reader.ReadInt32();
        if (pageCount < 0 || capacity < 1 || capacity > ushort.MaxValue)
        {
            throw new DatabaseCorruptionException($"Snapshot page directory of table '{this.Schema.Name}' is invalid ({pageCount} pages of {capacity} slots).");
        }

        bool adopt = _tieredBacking is not null && !compatible && capacity == _pageSlotCapacity;
        for (int p = 0; p < pageCount; p++)
        {
            PageDirectoryEntry entry = ReadDirectoryEntry(reader, (uint)p, capacity, this.Schema.Name);
            if (adopt)
            {
                this.RestorePage(reader, entry, rescue);
            }
            else
            {
                this.ImportPageRows(reader, entry, capacity, compatible, sourceColumns, rescue);
            }
        }

        if (rescue is null && this.Count != rowCount)
        {
            throw new DatabaseCorruptionException(
                $"Snapshot page directory of table '{this.Schema.Name}' restored {this.Count} rows but the table header announced {rowCount}.");
        }
    }

    private static PageDirectoryEntry ReadDirectoryEntry(SnapshotChunkReader reader, uint expectedPageId, int capacity, string tableName)
    {
        int words = (capacity + 63) >> 6;
        Span<byte> head = stackalloc byte[DirectoryHeadBytes];
        reader.ReadExact(head);
        uint pageId = BinaryPrimitives.ReadUInt32LittleEndian(head[..4]);
        long offset = BinaryPrimitives.ReadInt64LittleEndian(head.Slice(4, 8));
        int length = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(12, 4));
        uint hash = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(16, 4));
        int live = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(20, 4));

        byte[] raw = BufferLease.ByteArrayPool.Rent((words * sizeof(ulong)) + (capacity * sizeof(ushort)));
        try
        {
            reader.ReadExact(raw.AsSpan(0, (words * sizeof(ulong)) + (capacity * sizeof(ushort))));
            ushort[] generations = new ushort[capacity];
            ulong[] bits = new ulong[words];
            int position = 0;
            for (int g = 0; g < capacity; g++)
            {
                generations[g] = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(position, sizeof(ushort)));
                position += sizeof(ushort);
                if (generations[g] == 0)
                {
                    throw new DatabaseCorruptionException($"Snapshot page {expectedPageId} of table '{tableName}' has a zero slot generation.");
                }
            }

            int occupied = 0;
            for (int w = 0; w < words; w++)
            {
                bits[w] = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(position, sizeof(ulong)));
                position += sizeof(ulong);
                occupied += BitOperations.PopCount(bits[w]);
            }

            int tailBits = capacity & 63;
            if (tailBits != 0 && (bits[words - 1] >> tailBits) != 0UL)
            {
                throw new DatabaseCorruptionException($"Snapshot page {expectedPageId} of table '{tableName}' marks slots beyond its capacity.");
            }

            bool hasBlock = live > 0;
            if (pageId != expectedPageId ||
                live < 0 ||
                live > capacity ||
                occupied != live ||
                (hasBlock && (offset < SnapshotChunkWriter.HeaderSize || length <= 0)) ||
                (!hasBlock && (offset != -1L || length != 0)))
            {
                throw new DatabaseCorruptionException($"Snapshot page directory entry {expectedPageId} of table '{tableName}' is inconsistent.");
            }

            return new PageDirectoryEntry(pageId, offset, length, hash, live, bits, generations);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(raw);
        }
    }

    private void RestorePage(SnapshotChunkReader reader, PageDirectoryEntry entry, RescueRecorder? rescue)
    {
        SnapshotPageBlock? block = null;
        if (entry.Live > 0)
        {
            SnapshotPageSource source = reader.PageSource;
            if (!ReferenceEquals(_pageSource, source))
            {
                source.AddRef();
                _pageSource?.Release();
                _pageSource = source;
            }

            block = new SnapshotPageBlock(source, entry.Offset, entry.Length, entry.Hash);
        }

        SnapshotPageInit init = new(entry.Bits, entry.Generations, entry.Live, block);
        DataPage<TRow> page = this.CreatePage(entry.PageId, init);
        _pages.Add(page);
        if (page.HasFreeSlot)
        {
            this.MarkPageHasFreeSlot(entry.PageId);
        }

        if (rescue is not null && entry.Live > 0 && !this.TryVerifyRestoredPage(page, reader.FileName, entry, rescue))
        {
            // The block is damaged: keep an empty page in its place so page ids stay dense, and let the report show the loss.
            page.Dispose();
            _pages[(int)entry.PageId] = this.CreatePage(
                entry.PageId,
                new SnapshotPageInit(new ulong[entry.Bits.Length], entry.Generations, 0, null));
            return;
        }

        page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
        while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
        {
            if (!page.TryGetRow(slotIndex, generation, out TRow row))
            {
                throw new DatabaseCorruptionException($"Snapshot page {entry.PageId} of table '{this.Schema.Name}' lost slot {slotIndex}.");
            }

            this.RegisterRestoredRow(new RowAddress(entry.PageId, slotIndex, generation), in row);
        }

        _tieredManager?.EvictIfOverBudget();
    }

    private bool TryVerifyRestoredPage(DataPage<TRow> page, string fileName, PageDirectoryEntry entry, RescueRecorder rescue)
    {
        try
        {
            TRow[]? copy = page.ReadEvictedCopy();
            if (copy is not null)
            {
                ArrayPool<TRow>.Shared.Return(copy, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TRow>());
            }

            return true;
        }
        catch (Exception ex) when (RescueRecorder.IsDamage(ex))
        {
            rescue.RecordSnapshotDamage(fileName, entry.Offset, entry.Length, ex.Message);
            return false;
        }
    }

    private void RegisterRestoredRow(RowAddress address, in TRow row)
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

        this.AddToIndexes(address, key, in row);
    }

    /// <summary>
    /// Loads the rows of a page block into the table through the ordinary insert path. Used when the page layout cannot be
    /// adopted as is: the table is no longer Tiered, the slot capacity changed, or the rows need a schema upgrade.
    /// </summary>
    private void ImportPageRows(
        SnapshotChunkReader reader,
        PageDirectoryEntry entry,
        int capacity,
        bool compatible,
        ReadOnlySpan<ColumnSchema> sourceColumns,
        RescueRecorder? rescue)
    {
        if (entry.Live == 0)
        {
            return;
        }

        TRow[]? slots = null;
        try
        {
            byte[] record = reader.PageSource.RentBlock(entry.Offset, entry.Length, entry.Hash);
            try
            {
                slots = TieredPageCodec.DecodeRecord<TRow>(
                    record.AsSpan(0, entry.Length),
                    this.Schema.Id,
                    entry.PageId,
                    capacity,
                    compatible ? sourceColumns : default);
            }
            finally
            {
                BufferLease.ByteArrayPool.Return(record);
            }

            for (int w = 0; w < entry.Bits.Length; w++)
            {
                ulong word = entry.Bits[w];
                while (word != 0UL)
                {
                    int slotIndex = (w << 6) + BitOperations.TrailingZeroCount(word);
                    word &= word - 1UL;
                    this.ApplyUpsert(in slots[slotIndex]);
                }
            }
        }
        catch (Exception ex) when (rescue is not null && RescueRecorder.IsDamage(ex))
        {
            rescue.RecordSnapshotDamage(reader.FileName, entry.Offset, entry.Length, ex.Message);
        }
        finally
        {
            if (slots is not null)
            {
                ArrayPool<TRow>.Shared.Return(slots, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TRow>());
            }
        }
    }

    private void AddToIndexes(RowAddress address, TKey key, in TRow row)
    {
        if (!_primaryIndex.TryAdd(key, address))
        {
            throw new DatabaseCorruptionException($"Duplicate primary key '{key}' while restoring table '{this.Schema.Name}'.");
        }

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Insert(address, in row);
        }
    }

    private readonly record struct PendingPage(long Offset, int Length, uint Hash);

    private readonly record struct PageDirectoryEntry(
        uint PageId,
        long Offset,
        int Length,
        uint Hash,
        int Live,
        ulong[] Bits,
        ushort[] Generations);
}
