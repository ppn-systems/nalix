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
    private DiskIndexPendingHandle? _pendingPrimaryIndex;
    private DiskIndexPendingHandle[]? _pendingSecondaryIndexes;
    private uint _pendingMutationVersion;

    public bool NeedsDiskIndexUpgrade
        => _tieredBacking is not null &&
           _pages.Count > 0 &&
           this.AllSecondaryIndexesSupportDisk() &&
           !_primaryIndex.HasDiskSnapshot;

    public bool HasPendingSnapshotPages => _pendingPages is not null;

    public bool CanAdoptPendingSnapshotPages
        => _pendingPages is not null &&
           _pendingPages.Count == _pages.Count &&
           _pendingMutationVersion == _mutationVersion;

    public void ClearPendingSnapshotPages()
    {
        _pendingPages = null;
        _pendingPrimaryIndex = null;
        _pendingSecondaryIndexes = null;
    }

    /// <summary>
    /// Points every page and on-disk index at its blocks in the snapshot that was just committed, so pages become clean,
    /// swap images and index overlays are cleared, and the previous snapshot file is no longer referenced by this table.
    /// </summary>
    public void AdoptCommittedSnapshot(SnapshotPageSource source)
    {
        List<PendingPage>? pending = _pendingPages;
        DiskIndexPendingHandle? pendingPrimary = _pendingPrimaryIndex;
        DiskIndexPendingHandle[]? pendingSecondary = _pendingSecondaryIndexes;
        _pendingPages = null;
        _pendingPrimaryIndex = null;
        _pendingSecondaryIndexes = null;
        if (pending is null || pending.Count != _pages.Count || _pendingMutationVersion != _mutationVersion)
        {
            // The table changed after the snapshot was written: its pages keep pointing at the previous snapshot.
            return;
        }

        bool hasNonEmptyPage = false;
        for (int p = 0; p < pending.Count; p++)
        {
            PendingPage entry = pending[p];
            if (entry.Length > 0)
            {
                hasNonEmptyPage = true;
            }

            _pages[p].RebaseOnSnapshot(entry.Length > 0 ? new SnapshotPageBlock(source, entry.Offset, entry.Length, entry.Hash) : null);
        }

        bool adoptedDiskIndex = false;
        if (pendingPrimary is not null && _tieredManager is not null)
        {
            SnapshotDiskBlockReader blockReader = new(source, _tieredManager);
            _primaryIndex.AdoptDiskSnapshot(blockReader, pendingPrimary);
            adoptedDiskIndex = hasNonEmptyPage;
            if (pendingSecondary is not null)
            {
                for (int i = 0; i < pendingSecondary.Length && i < _secondaryIndexes.Length; i++)
                {
                    _secondaryIndexes[i].AdoptDiskSnapshot(blockReader, pendingSecondary[i]);
                }
            }
        }

        SnapshotPageSource? previous = _pageSource;
        if (hasNonEmptyPage || adoptedDiskIndex)
        {
            source.AddRef();
            _pageSource = source;
        }
        else
        {
            _pageSource = null;
        }

        previous?.Release();
    }

    public int EvictCachedDiskIndexBlocks()
    {
        int evicted = _primaryIndex.EvictCachedDiskBlocks();
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            evicted += _secondaryIndexes[i].EvictCachedDiskBlocks();
        }

        return evicted;
    }

    public void VerifyTieredIntegrity()
    {
        for (int p = 0; p < _pages.Count; p++)
        {
            _pages[p].VerifyEvictedBacking();
        }

        _primaryIndex.VerifyDiskBlocks();
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].VerifyDiskBlocks();
        }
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
            writer.BeginRows(_pageSlotCapacity);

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
                        offset = writer.AppendPageBlock(page.PageId, record.AsSpan(0, length), out hash);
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

            if (this.AllSecondaryIndexesSupportDisk())
            {
                writer.WriteByte(1);
                writer.WriteInt32(_secondaryIndexes.Length);

                SnapshotDiskIndexWriter diskWriter = new(writer);
                _pendingPrimaryIndex = _primaryIndex.WriteDiskSnapshot(diskWriter, TRow.PrimaryKeyCodec);

                DiskIndexPendingHandle[] secondaryHandles = _secondaryIndexes.Length == 0
                    ? []
                    : new DiskIndexPendingHandle[_secondaryIndexes.Length];
                for (int i = 0; i < _secondaryIndexes.Length; i++)
                {
                    IndexSchema idxSchema = _secondaryIndexes[i].Schema;
                    writer.WriteString(idxSchema.Name);
                    writer.WriteByte((byte)((idxSchema.IsUnique ? 1 : 0) | (idxSchema.IsOrdered ? 2 : 0)));
                    writer.WriteInt32(idxSchema.ColumnOrdinals.Count);
                    for (int c = 0; c < idxSchema.ColumnOrdinals.Count; c++)
                    {
                        writer.WriteUInt16(idxSchema.ColumnOrdinals[c]);
                    }

                    secondaryHandles[i] = _secondaryIndexes[i].WriteDiskSnapshot(diskWriter);
                }

                _pendingSecondaryIndexes = secondaryHandles;
            }
            else
            {
                writer.WriteByte(0);
                _pendingPrimaryIndex = null;
                _pendingSecondaryIndexes = null;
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
        bool verifyPagesOnOpen,
        RescueRecorder? rescue)
    {
        int pageCount = reader.ReadInt32();
        int capacity = reader.ReadInt32();
        if (pageCount < 0 || capacity < 1 || capacity > ushort.MaxValue)
        {
            throw new DatabaseCorruptionException($"Snapshot page directory of table '{this.Schema.Name}' is invalid ({pageCount} pages of {capacity} slots).");
        }

        PageDirectoryEntry[] entries = pageCount == 0 ? [] : new PageDirectoryEntry[pageCount];
        for (int p = 0; p < pageCount; p++)
        {
            entries[p] = ReadDirectoryEntry(reader, (uint)p, capacity, this.Schema.Name);
        }

        bool hasDiskIndexes = reader.ReadByte() != 0;
        bool adopt = _tieredBacking is not null && !compatible && capacity == _pageSlotCapacity;
        bool loadedDiskIndexes = false;

        if (hasDiskIndexes)
        {
            if (adopt && rescue is null && _tieredManager is not null && this.AllSecondaryIndexesSupportDisk())
            {
                loadedDiskIndexes = this.TryLoadDiskIndexes(reader);
            }
            else
            {
                SkipDiskIndexes(reader);
            }
        }

        if (loadedDiskIndexes)
        {
            SnapshotPageSource? source = rowCount > 0 ? reader.PageSource : null;
            if (source is not null)
            {
                this.AttachPageSource(source);
            }

            for (int p = 0; p < pageCount; p++)
            {
                PageDirectoryEntry entry = entries[p];
                SnapshotPageBlock? block = entry.Live > 0
                    ? new SnapshotPageBlock(source!, entry.Offset, entry.Length, entry.Hash)
                    : null;
                _ = this.AddRestoredPage(entry, block);

                if (verifyPagesOnOpen && block is { } verifiedBlock)
                {
                    verifiedBlock.Source.VerifyBlock(verifiedBlock.Offset, verifiedBlock.Length, verifiedBlock.Hash);
                }
            }

            if (verifyPagesOnOpen)
            {
                _primaryIndex.VerifyDiskBlocks();
                for (int i = 0; i < _secondaryIndexes.Length; i++)
                {
                    _secondaryIndexes[i].VerifyDiskBlocks();
                }
            }
        }
        else
        {
            for (int p = 0; p < pageCount; p++)
            {
                if (adopt)
                {
                    this.RestorePage(reader, entries[p], rescue);
                }
                else
                {
                    this.ImportPageRows(reader, entries[p], capacity, compatible, sourceColumns, rescue);
                }
            }
        }

        if (rescue is null && this.Count != rowCount)
        {
            throw new DatabaseCorruptionException(
                $"Snapshot page directory of table '{this.Schema.Name}' restored {this.Count} rows but the table header announced {rowCount}.");
        }
    }

    /// <summary>
    /// Restores the pages from their list as usual. When the list itself is damaged, it loads the rows of every block instead,
    /// which the directory of the snapshot still finds.
    /// </summary>
    private void RescueSnapshotPages(
        SnapshotChunkReader reader,
        int rowCount,
        ulong nextAutoIncrementValue,
        bool compatible,
        ReadOnlySpan<ColumnSchema> sourceColumns,
        RescueRecorder rescue)
    {
        try
        {
            this.ReadSnapshotPages(reader, rowCount, compatible, sourceColumns, verifyPagesOnOpen: true, rescue);
        }
        catch (Exception ex) when (RescueRecorder.IsDamage(ex))
        {
            rescue.RecordSnapshotDamage(reader.FileName, reader.CurrentChunkOffset, reader.CurrentChunkLength, ex.Message);
            this.ClearAll();
            _nextAutoIncrementValue = nextAutoIncrementValue;
            int capacity = reader.PageSlotCapacity;
            foreach (SnapshotDirectory.PageBlock block in reader.EnumeratePageBlocks())
            {
                // The occupied slots are not known here, so they come from the record.
                ulong[] bits = new ulong[(capacity + 63) >> 6];
                PageDirectoryEntry entry = new(block.PageId, block.Offset, block.Length, block.Hash, Live: 1, bits, Generations: []);
                this.ImportPageRows(reader, entry, capacity, compatible, sourceColumns, rescue);
            }
        }
    }

    private bool AllSecondaryIndexesSupportDisk()
    {
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            if (!_secondaryIndexes[i].SupportsDiskSnapshot)
            {
                return false;
            }
        }

        return true;
    }

    private bool TryLoadDiskIndexes(SnapshotChunkReader reader)
    {
        int secondaryCount = reader.ReadInt32();
        if (secondaryCount < 0)
        {
            throw new DatabaseCorruptionException($"Snapshot disk index count for table '{this.Schema.Name}' is negative.");
        }

        if (secondaryCount != _secondaryIndexes.Length)
        {
            SkipDiskIndexBody(reader, secondaryCount);
            return false;
        }

        SnapshotPageSource source = reader.PageSource;
        SnapshotDiskBlockReader blockReader = new(source, _tieredManager!);
        SnapshotDiskIndexReader diskReader = new(reader);

        _primaryIndex.LoadDiskSnapshot(diskReader, blockReader, TRow.PrimaryKeyCodec);

        for (int i = 0; i < secondaryCount; i++)
        {
            string idxName = reader.ReadString();
            byte flags = reader.ReadByte();
            bool isUnique = (flags & 1) != 0;
            bool isOrdered = (flags & 2) != 0;
            int colCount = reader.ReadInt32();
            if (colCount < 0)
            {
                throw new DatabaseCorruptionException($"Snapshot disk index '{idxName}' has negative column count.");
            }

            IndexSchema expected = _secondaryIndexes[i].Schema;
            bool matches = string.Equals(idxName, expected.Name, StringComparison.Ordinal) &&
                           isUnique == expected.IsUnique &&
                           isOrdered == expected.IsOrdered &&
                           colCount == expected.ColumnOrdinals.Count;

            for (int c = 0; c < colCount; c++)
            {
                ushort ord = reader.ReadUInt16();
                if (matches && ord != expected.ColumnOrdinals[c])
                {
                    matches = false;
                }
            }

            if (!matches)
            {
                SkipSingleDiskIndexDirectory(reader);
                SkipRemainingSecondaryIndexes(reader, secondaryCount - i - 1);
                _primaryIndex.Clear();
                for (int j = 0; j < i; j++)
                {
                    _secondaryIndexes[j].Clear();
                }

                return false;
            }

            _secondaryIndexes[i].LoadDiskSnapshot(diskReader, blockReader);
        }

        return true;
    }

    private static void SkipDiskIndexes(SnapshotChunkReader reader)
    {
        int secondaryCount = reader.ReadInt32();
        if (secondaryCount < 0)
        {
            throw new DatabaseCorruptionException("Snapshot disk index count is negative.");
        }

        SkipDiskIndexBody(reader, secondaryCount);
    }

    private static void SkipDiskIndexBody(SnapshotChunkReader reader, int secondaryCount)
    {
        SkipSingleDiskIndexDirectory(reader);
        SkipRemainingSecondaryIndexes(reader, secondaryCount);
    }

    private static void SkipRemainingSecondaryIndexes(SnapshotChunkReader reader, int remaining)
    {
        for (int i = 0; i < remaining; i++)
        {
            _ = reader.ReadString();
            _ = reader.ReadByte();
            int colCount = reader.ReadInt32();
            if (colCount < 0)
            {
                throw new DatabaseCorruptionException("Snapshot disk index column count is negative.");
            }

            reader.SkipBytes(colCount * sizeof(ushort));
            SkipSingleDiskIndexDirectory(reader);
        }
    }

    private static void SkipSingleDiskIndexDirectory(SnapshotChunkReader reader)
    {
        int dirBytes = reader.ReadInt32();
        if (dirBytes < 0)
        {
            throw new DatabaseCorruptionException("Snapshot disk index directory length is negative.");
        }

        reader.SkipBytes(dirBytes);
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

    private void AttachPageSource(SnapshotPageSource source)
    {
        if (!ReferenceEquals(_pageSource, source))
        {
            source.AddRef();
            _pageSource?.Release();
            _pageSource = source;
        }
    }

    private DataPage<TRow> AddRestoredPage(PageDirectoryEntry entry, SnapshotPageBlock? block)
    {
        DataPage<TRow> page = this.CreatePage(entry.PageId, new SnapshotPageInit(entry.Bits, entry.Generations, entry.Live, block));
        _pages.Add(page);
        if (page.HasFreeSlot)
        {
            this.MarkPageHasFreeSlot(entry.PageId);
        }

        return page;
    }

    private void RestorePage(SnapshotChunkReader reader, PageDirectoryEntry entry, RescueRecorder? rescue)
    {
        SnapshotPageBlock? block = null;
        if (entry.Live > 0)
        {
            SnapshotPageSource source = reader.PageSource;
            this.AttachPageSource(source);
            block = new SnapshotPageBlock(source, entry.Offset, entry.Length, entry.Hash);
        }

        DataPage<TRow> page = this.AddRestoredPage(entry, block);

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
                    compatible ? sourceColumns : default,
                    entry.Bits);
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
            _secondaryIndexes[i].ValidateInsert(in row);
            _secondaryIndexes[i].Insert(address, in row);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TKey FromUInt64(ulong value)
    {
        if (typeof(TKey) == typeof(ulong))
        {
            return Unsafe.As<ulong, TKey>(ref value);
        }

        if (typeof(TKey) == typeof(long))
        {
            long signed = checked((long)value);
            return Unsafe.As<long, TKey>(ref signed);
        }

        if (typeof(TKey) == typeof(uint))
        {
            uint u32 = checked((uint)value);
            return Unsafe.As<uint, TKey>(ref u32);
        }

        if (typeof(TKey) == typeof(int))
        {
            int i32 = checked((int)value);
            return Unsafe.As<int, TKey>(ref i32);
        }

        throw new NotSupportedException($"AutoIncrement is not supported for key type '{typeof(TKey).Name}'.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ToUInt64(TKey key)
    {
        if (typeof(TKey) == typeof(ulong))
        {
            return Unsafe.As<TKey, ulong>(ref key);
        }

        if (typeof(TKey) == typeof(long))
        {
            long signed = Unsafe.As<TKey, long>(ref key);
            return signed > 0 ? (ulong)signed : 0UL;
        }

        if (typeof(TKey) == typeof(uint))
        {
            return Unsafe.As<TKey, uint>(ref key);
        }

        if (typeof(TKey) == typeof(int))
        {
            int i32 = Unsafe.As<TKey, int>(ref key);
            return i32 > 0 ? (ulong)i32 : 0UL;
        }

        return 0UL;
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
