// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Transactions;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Tables;

/// <summary>
/// Stores rows of <typeparamref name="TRow"/> in typed <see cref="DataPage{TRow}"/> slabs,
/// maintaining <c>O(1)</c> free-page allocation, primary key lookups, zero-boxing secondary/ordered indexes, and pre-allocated undo scratch.
/// </summary>
internal sealed class TableStorage<TKey, TRow> : ITableStorage
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
    where TRow : struct, IKeyedTableRow<TRow, TKey>
{
    private readonly int _pageSlotCapacity;
    private readonly List<DataPage<TRow>> _pages = [];
    private readonly Stack<uint> _freePages = new();
    private ulong[] _inFreePagesBits = new ulong[4];
    private readonly PrimaryKeyMap<TKey> _primaryIndex = new();
    private readonly ITableIndex<TRow>[] _secondaryIndexes;
    private readonly Dictionary<string, ITableIndex<TRow>>? _indexByName;
    private IOutboundForeignKey<TRow>[] _outboundForeignKeys = [];
    private List<IInboundForeignKey<TKey>>? _inboundForeignKeys;
    private readonly bool _isAutoIncrement;
    private TRow[] _savedRows = new TRow[32];
    private int _savedRowCount;
    private ulong _nextAutoIncrementValue;

    public ushort Ordinal { get; }

    public TableSchema Schema { get; }

    public int Count => _primaryIndex.Count;

    public ulong NextAutoIncrementValue => _nextAutoIncrementValue;

    public TableStorage(ushort ordinal, int pageSlotCapacity)
    {
        this.Ordinal = ordinal;
        _pageSlotCapacity = pageSlotCapacity;
        this.Schema = TRow.Schema;
        _secondaryIndexes = TRow.CreateIndexes();
        _isAutoIncrement = this.Schema.KeyColumnOrdinal >= 0 &&
                           this.Schema.Columns[this.Schema.KeyColumnOrdinal].IsAutoIncrement;

        if (_secondaryIndexes.Length > 0)
        {
            _indexByName = new Dictionary<string, ITableIndex<TRow>>(_secondaryIndexes.Length, StringComparer.Ordinal);
            for (int i = 0; i < _secondaryIndexes.Length; i++)
            {
                _indexByName[_secondaryIndexes[i].Schema.Name] = _secondaryIndexes[i];
            }
        }
    }

    public void SetNextAutoIncrementValue(ulong value) => _nextAutoIncrementValue = value;

    public void BindForeignKeys(Dictionary<TableId, ITableStorage> tables)
    {
        ITableForeignKeyMetadata<TRow>[] metadata = TRow.CreateForeignKeys();
        if (metadata.Length == 0)
        {
            return;
        }

        ForeignKeyConstraintBinder<TKey, TRow> binder = new(this, tables);
        _outboundForeignKeys = new IOutboundForeignKey<TRow>[metadata.Length];
        for (int i = 0; i < metadata.Length; i++)
        {
            _outboundForeignKeys[i] = metadata[i].Accept(binder);
        }
    }

    internal void RegisterInboundForeignKey(IInboundForeignKey<TKey> inbound)
    {
        _inboundForeignKeys ??= [];
        _inboundForeignKeys.Add(inbound);
    }

    internal bool TryGetTypedIndexByOrdinal<TColumn>(int ordinal, out ITypedTableIndex<TRow, TColumn>? typedIndex)
    {
        if ((uint)ordinal < (uint)_secondaryIndexes.Length &&
            _secondaryIndexes[ordinal] is ITypedTableIndex<TRow, TColumn> typed)
        {
            typedIndex = typed;
            return true;
        }

        typedIndex = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetRowAtAddress(RowAddress address, out TRow row)
        => _pages[(int)address.PageId].TryGetRow(address.SlotIndex, address.Generation, out row);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryFindByKey(TKey key, out TRow row)
    {
        if (!_primaryIndex.TryGetValue(key, out RowAddress address))
        {
            row = default;
            return false;
        }

        return _pages[(int)address.PageId].TryGetRow(address.SlotIndex, address.Generation, out row);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsKey(TKey key) => _primaryIndex.ContainsKey(key);

    public bool TryFindByUniqueIndex<TColumn>(string indexName, TColumn value, out TRow row)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

        ITypedTableIndex<TRow, TColumn> typedIndex = this.GetTypedIndex<TColumn>(indexName);
        if (!typedIndex.TryFindUnique(value, out RowAddress address))
        {
            row = default;
            return false;
        }

        return _pages[(int)address.PageId].TryGetRow(address.SlotIndex, address.Generation, out row);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryFindByUniqueIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, out TRow row)
    {
        ITypedTableIndex<TRow, TColumn> typedIndex = this.GetTypedIndexByHandle(index);
        if (!typedIndex.TryFindUnique(value, out RowAddress address))
        {
            row = default;
            return false;
        }

        return _pages[(int)address.PageId].TryGetRow(address.SlotIndex, address.Generation, out row);
    }

    public int QueryByIndex<TColumn>(string indexName, TColumn value, Span<TRow> destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

        if (destination.IsEmpty)
        {
            return 0;
        }

        ITypedTableIndex<TRow, TColumn> typedIndex = this.GetTypedIndex<TColumn>(indexName);
        return this.CopyRowsForIndex(typedIndex, value, destination);
    }

    public int QueryByIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, Span<TRow> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        ITypedTableIndex<TRow, TColumn> typedIndex = this.GetTypedIndexByHandle(index);
        return this.CopyRowsForIndex(typedIndex, value, destination);
    }

    public TableRowCursor<TRow> Scan() => new(_pages);

    public IndexRowCursor<TRow> QueryIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value)
    {
        ITypedTableIndex<TRow, TColumn> typedIndex = this.GetTypedIndexByHandle(index);
        return new IndexRowCursor<TRow>(_pages, typedIndex.Seek(value));
    }

    public RangeRowCursor<TRow, TColumn> QueryRange<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn minValue,
        TColumn maxValue,
        bool includeMin = true,
        bool includeMax = true)
    {
        OrderedTableIndex<TRow, TColumn> ordered = this.GetOrderedIndexByHandle(index);
        return new RangeRowCursor<TRow, TColumn>(_pages, ordered.SeekRange(minValue, maxValue, includeMin, includeMax));
    }

    public int QueryTop<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        Span<TRow> destination,
        bool descending = true)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        OrderedTableIndex<TRow, TColumn> ordered = this.GetOrderedIndexByHandle(index);
        Span<RowAddress> addresses = destination.Length <= 64
            ? stackalloc RowAddress[destination.Length]
            : new RowAddress[destination.Length];

        int count = ordered.CopyTop(addresses, descending);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            RowAddress addr = addresses[i];
            if (_pages[(int)addr.PageId].TryGetRow(addr.SlotIndex, addr.Generation, out TRow row))
            {
                destination[written++] = row;
            }
        }

        return written;
    }

    public TRow Insert(TRow row, UndoLog undoLog, ChangeLog changeLog)
    {
        TKey key = TRow.GetKey(in row);
        if (_isAutoIncrement && EqualityComparer<TKey>.Default.Equals(key, default))
        {
            undoLog.RecordAutoIncrementWatermark(this, _nextAutoIncrementValue);
            _nextAutoIncrementValue++;
            key = FromUInt64(_nextAutoIncrementValue);
            TRow.SetKey(ref row, key);
        }
        else if (_isAutoIncrement)
        {
            ulong numericKey = ToUInt64(key);
            if (numericKey > _nextAutoIncrementValue)
            {
                undoLog.RecordAutoIncrementWatermark(this, _nextAutoIncrementValue);
                _nextAutoIncrementValue = numericKey;
            }
        }

        if (_primaryIndex.ContainsKey(key))
        {
            throw new DuplicateKeyException($"Duplicate primary key '{key}' in table '{this.Schema.Name}'.");
        }

        for (int i = 0; i < _outboundForeignKeys.Length; i++)
        {
            _outboundForeignKeys[i].ValidateReference(in row);
        }

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].ValidateInsert(in row);
        }

        RowAddress address = this.AllocateSlot(out DataPage<TRow> page);
        page.SetRowUnchecked(address.SlotIndex, in row);

        _ = _primaryIndex.TryAdd(key, address);
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Insert(address, in row);
        }

        undoLog.RecordInsert(this, address);
        changeLog.RecordInsert(this, address);
        return row;
    }

    public bool Update(in TRow row, UndoLog undoLog, ChangeLog changeLog)
    {
        TKey key = TRow.GetKey(in row);
        if (!_primaryIndex.TryGetValue(key, out RowAddress address))
        {
            return false;
        }

        DataPage<TRow> page = _pages[(int)address.PageId];
        ref TRow slotRef = ref page.GetRowRef(address.SlotIndex, address.Generation);

        for (int i = 0; i < _outboundForeignKeys.Length; i++)
        {
            _outboundForeignKeys[i].ValidateReference(in row);
        }

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].ValidateUpdate(in slotRef, in row);
        }

        int savedIdx = this.SaveRow(in slotRef);
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Update(address, in _savedRows[savedIdx], in row);
        }

        slotRef = row;
        undoLog.RecordUpdate(this, address, savedIdx);
        changeLog.RecordUpdate(this, address);
        return true;
    }

    public void Upsert(in TRow row, UndoLog undoLog, ChangeLog changeLog)
    {
        TKey key = TRow.GetKey(in row);
        if (_primaryIndex.ContainsKey(key))
        {
            _ = this.Update(in row, undoLog, changeLog);
        }
        else
        {
            _ = this.Insert(row, undoLog, changeLog);
        }
    }

    public bool Delete(TKey key, UndoLog undoLog, ChangeLog changeLog)
        => this.DeleteInternal(key, undoLog, changeLog, depth: 0);

    internal bool DeleteInternal(TKey key, UndoLog undoLog, ChangeLog changeLog, int depth)
    {
        if (!_primaryIndex.TryGetValue(key, out RowAddress address))
        {
            return false;
        }

        if (_inboundForeignKeys is not null)
        {
            for (int i = 0; i < _inboundForeignKeys.Count; i++)
            {
                _inboundForeignKeys[i].EnforceOnPrincipalDelete(key, undoLog, changeLog, depth);
            }
        }

        DataPage<TRow> page = _pages[(int)address.PageId];
        if (!page.TryGetRow(address.SlotIndex, address.Generation, out TRow existingRow))
        {
            return false;
        }

        int savedIdx = this.SaveRow(in existingRow);

        _ = _primaryIndex.Remove(key);
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Remove(address, in existingRow);
        }

        page.FreeSlot(address.SlotIndex, address.Generation);
        this.MarkPageHasFreeSlot(address.PageId);

        undoLog.RecordDelete(this, address, savedIdx);
        changeLog.RecordDelete(this, address, savedIdx);
        return true;
    }

    public int CopyAllTo(Span<TRow> destination)
    {
        int copied = 0;
        for (int p = 0; p < _pages.Count && copied < destination.Length; p++)
        {
            DataPage<TRow> page = _pages[p];
            page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
            while (copied < destination.Length &&
                   page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
            {
                if (page.TryGetRow(slotIndex, generation, out TRow row))
                {
                    destination[copied++] = row;
                }
            }
        }

        return copied;
    }

    public IReadOnlyList<TRow> QueryWhere(Predicate<TRow> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        List<TRow> results = [];
        for (int p = 0; p < _pages.Count; p++)
        {
            DataPage<TRow> page = _pages[p];
            page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
            while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
            {
                if (page.TryGetRow(slotIndex, generation, out TRow row) && predicate(row))
                {
                    results.Add(row);
                }
            }
        }

        return results;
    }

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
            page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
            while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
            {
                if (page.TryGetRow(slotIndex, generation, out TRow row))
                {
                    total += sizeof(int) + TRow.GetSerializedSize(in row);
                    count++;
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
            page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
            while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
            {
                if (page.TryGetRow(slotIndex, generation, out TRow row))
                {
                    int rowBytes = TRow.GetSerializedSize(in row);
                    ChangeBatchFormat.WriteSnapshotRowHeader(ref writer, rowBytes);
                    TRow.Write(ref writer, in row);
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
            writer.WriteByte(col.IsAutoIncrement ? (byte)1 : (byte)0);
            writer.WriteString(col.Name);
        }

        byte[] rowBuf = BufferLease.ByteArrayPool.Rent(4096);
        try
        {
            for (int p = 0; p < _pages.Count; p++)
            {
                DataPage<TRow> page = _pages[p];
                page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
                while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
                {
                    if (!page.TryGetRow(slotIndex, generation, out TRow row))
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

    public void ApplyWalOperation(ChangeAction action, ReadOnlySpan<byte> rowBytes)
    {
        DataReader reader = new(rowBytes);
        TRow row = TRow.Read(ref reader);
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
    }

    public void ResetTransactionScratch()
    {
        if (_savedRowCount > 0 && RuntimeHelpers.IsReferenceOrContainsReferences<TRow>())
        {
            Array.Clear(_savedRows, 0, _savedRowCount);
        }

        _savedRowCount = 0;
    }

    public void ClearAll()
    {
        _primaryIndex.Clear();
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Clear();
        }

        for (int i = 0; i < _pages.Count; i++)
        {
            _pages[i].Dispose();
        }

        _pages.Clear();
        _freePages.Clear();
        Array.Clear(_inFreePagesBits);
        this.ResetTransactionScratch();
        _nextAutoIncrementValue = 0UL;
    }

    public void Dispose() => this.ClearAll();

    private void ApplyUpsert(in TRow row)
    {
        TKey key = TRow.GetKey(in row);
        if (_primaryIndex.TryGetValue(key, out RowAddress existingAddr))
        {
            DataPage<TRow> page = _pages[(int)existingAddr.PageId];
            ref TRow oldRef = ref page.GetRowRef(existingAddr.SlotIndex, existingAddr.Generation);
            for (int i = 0; i < _secondaryIndexes.Length; i++)
            {
                _secondaryIndexes[i].Update(existingAddr, in oldRef, in row);
            }

            oldRef = row;
            return;
        }

        RowAddress addr = this.AllocateSlot(out DataPage<TRow> newPage);
        newPage.SetRowUnchecked(addr.SlotIndex, in row);
        _ = _primaryIndex.TryAdd(key, addr);
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Insert(addr, in row);
        }
    }

    private int CopyRowsForIndex<TColumn>(ITypedTableIndex<TRow, TColumn> typedIndex, TColumn value, Span<TRow> destination)
    {
        Span<RowAddress> addresses = destination.Length <= 64
            ? stackalloc RowAddress[destination.Length]
            : new RowAddress[destination.Length];

        int count = typedIndex.CopyMatches(value, addresses);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            RowAddress addr = addresses[i];
            if (_pages[(int)addr.PageId].TryGetRow(addr.SlotIndex, addr.Generation, out TRow row))
            {
                destination[written++] = row;
            }
        }

        return written;
    }

    private ITypedTableIndex<TRow, TColumn> GetTypedIndex<TColumn>(string indexName)
    {
        if (_indexByName is null || !_indexByName.TryGetValue(indexName, out ITableIndex<TRow>? index))
        {
            throw new KeyNotFoundException($"Index '{indexName}' is not registered on table '{this.Schema.Name}'.");
        }

        if (index is not ITypedTableIndex<TRow, TColumn> typed)
        {
            throw new InvalidOperationException($"Index '{indexName}' column type does not match '{typeof(TColumn).Name}'.");
        }

        return typed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ITypedTableIndex<TRow, TColumn> GetTypedIndexByHandle<TColumn>(TableIndexHandle<TRow, TColumn> handle)
    {
        if (handle.Ordinal >= _secondaryIndexes.Length ||
            _secondaryIndexes[handle.Ordinal] is not ITypedTableIndex<TRow, TColumn> typed)
        {
            throw new InvalidOperationException($"Index handle '{handle.Name}' is not valid for table '{this.Schema.Name}'.");
        }

        return typed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private OrderedTableIndex<TRow, TColumn> GetOrderedIndexByHandle<TColumn>(TableIndexHandle<TRow, TColumn> handle)
    {
        if (handle.Ordinal >= _secondaryIndexes.Length ||
            _secondaryIndexes[handle.Ordinal] is not OrderedTableIndex<TRow, TColumn> ordered)
        {
            throw new InvalidOperationException($"Index '{handle.Name}' on table '{this.Schema.Name}' is not an ordered index.");
        }

        return ordered;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private RowAddress AllocateSlot(out DataPage<TRow> targetPage)
    {
        while (_freePages.Count > 0)
        {
            uint pageId = _freePages.Peek();
            DataPage<TRow> page = _pages[(int)pageId];
            if (page.TryAllocateSlot(out ushort slotIndex, out ushort generation))
            {
                if (!page.HasFreeSlot)
                {
                    _ = _freePages.Pop();
                    this.ClearFreePageBit(pageId);
                }

                targetPage = page;
                return new RowAddress(pageId, slotIndex, generation);
            }

            _ = _freePages.Pop();
            this.ClearFreePageBit(pageId);
        }

        uint newPageId = (uint)_pages.Count;
        DataPage<TRow> newPage = new(newPageId, _pageSlotCapacity);
        _pages.Add(newPage);
        _ = newPage.TryAllocateSlot(out ushort newSlot, out ushort newGen);
        if (newPage.HasFreeSlot)
        {
            this.MarkPageHasFreeSlot(newPageId);
        }

        targetPage = newPage;
        return new RowAddress(newPageId, newSlot, newGen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkPageHasFreeSlot(uint pageId)
    {
        int wordIdx = (int)(pageId >> 6);
        if (wordIdx >= _inFreePagesBits.Length)
        {
            Array.Resize(ref _inFreePagesBits, Math.Max(wordIdx + 1, _inFreePagesBits.Length * 2));
        }

        ulong mask = 1UL << ((int)pageId & 63);
        if ((_inFreePagesBits[wordIdx] & mask) == 0UL)
        {
            _inFreePagesBits[wordIdx] |= mask;
            _freePages.Push(pageId);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClearFreePageBit(uint pageId)
    {
        int wordIdx = (int)(pageId >> 6);
        if (wordIdx < _inFreePagesBits.Length)
        {
            _inFreePagesBits[wordIdx] &= ~(1UL << ((int)pageId & 63));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int SaveRow(in TRow row)
    {
        if (_savedRowCount == _savedRows.Length)
        {
            Array.Resize(ref _savedRows, _savedRows.Length * 2);
        }

        int index = _savedRowCount++;
        _savedRows[index] = row;
        return index;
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
}
