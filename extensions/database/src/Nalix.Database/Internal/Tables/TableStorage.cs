// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Subscriptions;
using Nalix.Database.Internal.Transactions;

namespace Nalix.Database.Internal.Tables;

/// <summary>
/// Stores rows of <typeparamref name="TRow"/> in typed <see cref="DataPage{TRow}"/> slabs,
/// maintaining <c>O(1)</c> free-page allocation, primary key lookups, zero-boxing secondary/ordered indexes, and pre-allocated undo scratch.
/// </summary>
internal sealed partial class TableStorage<TKey, TRow> : IRowTableStorage<TRow>
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
    where TRow : struct, IKeyedTableRow<TRow, TKey>
{
    private readonly int _pageSlotCapacity;
    private readonly List<DataPage<TRow>> _pages = [];
    private readonly Stack<uint> _freePages = new();
    private ulong[] _inFreePagesBits = new ulong[4];
    private readonly DirectKeyMap<TKey> _primaryIndex = new();
    private readonly ITableIndex<TRow>[] _secondaryIndexes;
    private readonly Dictionary<string, ITableIndex<TRow>>? _indexByName;
    private IOutboundForeignKey<TRow>[] _outboundForeignKeys = [];
    private List<IInboundForeignKey<TKey>>? _inboundForeignKeys;
    private HashSet<TKey>? _deletingKeys;
    private TieredSwapFile? _tieredSwap;
    private TieredStorageManager? _tieredManager;
    private bool _compressTieredSwap;
    private Func<uint, TRow[]>? _tieredFaultLoader;
    private TieredPageEvictor<TRow>? _tieredEvictor;
    private Action<long>? _tieredBytesDelta;
    private Action<uint>? _tieredSwapDeleter;
    private Action<int>? _tieredEvictedDelta;
    private readonly bool _isAutoIncrement;
    private readonly bool _hasStringColumns;
    private TRow[] _savedRows = new TRow[32];
    private int _savedRowCount;
    private ulong _nextAutoIncrementValue;
    private uint _mutationVersion;
    private HashSet<RowAddress>? _walDetachedAddresses;
    private TableSubscriptionHub<TRow>? _subscriptionHub;

    public ITableSubscriptionHub? SubscriptionHub => Volatile.Read(ref _subscriptionHub);

    public ushort Ordinal { get; }

    public TableSchema Schema { get; }

    public int Count => _primaryIndex.Count;

    public uint MutationVersion => _mutationVersion;

    public ulong NextAutoIncrementValue => _nextAutoIncrementValue;

    public TableStorage(ushort ordinal, int pageSlotCapacity)
    {
        this.Ordinal = ordinal;
        _pageSlotCapacity = pageSlotCapacity;
        this.Schema = TRow.Schema;
        _secondaryIndexes = TRow.CreateIndexes();
        _isAutoIncrement = this.Schema.KeyColumnOrdinal >= 0 &&
                           this.Schema.Columns[this.Schema.KeyColumnOrdinal].IsAutoIncrement;
        _hasStringColumns = HasStringColumn(this.Schema);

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
    public bool TryGetRowAtAddress(RowAddress address, out TRow row)
        => _pages[(int)address.PageId].TryGetRow(address.SlotIndex, address.Generation, out row);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetSavedRow(int savedRowIndex, out TRow row)
    {
        if ((uint)savedRowIndex < (uint)_savedRowCount)
        {
            row = _savedRows[savedRowIndex];
            return true;
        }

        row = default;
        return false;
    }

    public TableSubscriptionHub<TRow> GetOrCreateSubscriptionHub()
    {
        TableSubscriptionHub<TRow>? existing = Volatile.Read(ref _subscriptionHub);
        if (existing is not null)
        {
            return existing;
        }

        TableSubscriptionHub<TRow> created = new(this);
        return Interlocked.CompareExchange(ref _subscriptionHub, created, null) ?? created;
    }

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

    public long EstimateIndexResidentBytes()
    {
        long bytes = _primaryIndex.EstimateResidentBytes();
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            bytes += _secondaryIndexes[i].EstimateResidentBytes();
        }

        return bytes;
    }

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

    public TableRowCursor<TRow> Scan() => new(_pages, this);

    public IndexRowCursor<TRow> QueryIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value)
    {
        ITypedTableIndex<TRow, TColumn> typedIndex = this.GetTypedIndexByHandle(index);
        return new IndexRowCursor<TRow>(_pages, this, typedIndex.Seek(value));
    }

    public RangeRowCursor<TRow, TColumn> QueryRange<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn minValue,
        TColumn maxValue,
        bool includeMin = true,
        bool includeMax = true)
    {
        OrderedTableIndex<TRow, TColumn> ordered = this.GetOrderedIndexByHandle(index);
        return new RangeRowCursor<TRow, TColumn>(_pages, this, ordered.SeekRange(minValue, maxValue, includeMin, includeMax));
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
        RowAddress[]? rented = destination.Length > 64 ? ArrayPool<RowAddress>.Shared.Rent(destination.Length) : null;
        try
        {
            Span<RowAddress> addresses = rented is not null
                ? rented.AsSpan(0, destination.Length)
                : stackalloc RowAddress[destination.Length];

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
        finally
        {
            if (rented is not null)
            {
                ArrayPool<RowAddress>.Shared.Return(rented);
            }
        }
    }

    public TRow Insert(TRow row, UndoLog undoLog, ChangeLog changeLog)
    {
        TKey key = TRow.GetKey(in row);
        ArgumentNullException.ThrowIfNull(key);
        this.EnsureEncodable(in row);

        bool assignAutoInc = false;
        ulong previousAutoInc = _nextAutoIncrementValue;
        ulong nextAutoInc = previousAutoInc;

        if (_isAutoIncrement && EqualityComparer<TKey>.Default.Equals(key, default))
        {
            nextAutoInc = checked(previousAutoInc + 1UL);
            key = FromUInt64(nextAutoInc);
            TRow.SetKey(ref row, key);
            assignAutoInc = true;
        }
        else if (_isAutoIncrement)
        {
            ulong numericKey = ToUInt64(key);
            if (numericKey > previousAutoInc)
            {
                nextAutoInc = numericKey;
                assignAutoInc = true;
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

        if (assignAutoInc)
        {
            undoLog.RecordAutoIncrementWatermark(this, previousAutoInc);
            _nextAutoIncrementValue = nextAutoInc;
        }

        RowAddress address = this.AllocateSlot(out DataPage<TRow> page);
        bool addedToPrimary = false;
        int insertedIdx = 0;
        try
        {
            page.SetRowUnchecked(address.SlotIndex, in row);

            if (!_primaryIndex.TryAdd(key, address))
            {
                throw new DuplicateKeyException($"Duplicate primary key '{key}' in table '{this.Schema.Name}'.");
            }

            addedToPrimary = true;
            for (; insertedIdx < _secondaryIndexes.Length; insertedIdx++)
            {
                _secondaryIndexes[insertedIdx].Insert(address, in row);
            }
        }
        catch
        {
            for (int j = insertedIdx - 1; j >= 0; j--)
            {
                _secondaryIndexes[j].Remove(address, in row);
            }

            if (addedToPrimary)
            {
                _ = _primaryIndex.Remove(key);
            }

            page.FreeSlot(address.SlotIndex, address.Generation);
            this.MarkPageHasFreeSlot(address.PageId);
            throw;
        }

        undoLog.RecordInsert(this, address);
        changeLog.RecordInsert(this, address);
        _ = unchecked(_mutationVersion++);
        return row;
    }

    public bool Update(in TRow row, UndoLog undoLog, ChangeLog changeLog)
    {
        TKey key = TRow.GetKey(in row);
        if (!_primaryIndex.TryGetValue(key, out RowAddress address))
        {
            return false;
        }

        this.EnsureEncodable(in row);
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
        page.NotifyRowUpdated(address.SlotIndex, in row);
        undoLog.RecordUpdate(this, address, savedIdx);
        changeLog.RecordUpdate(this, address, savedIdx);
        _ = unchecked(_mutationVersion++);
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
    {
        int undoSavepoint = undoLog.Count;
        ChangeLog.ChangeLogSavepoint changeSavepoint = changeLog.CaptureSavepoint();
        try
        {
            return this.DeleteInternal(key, undoLog, changeLog, depth: 0);
        }
        catch
        {
            undoLog.RollbackTo(undoSavepoint);
            changeLog.RollbackTo(changeSavepoint);
            throw;
        }
    }

    private static bool HasStringColumn(TableSchema schema)
    {
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            if (schema.Columns[i].DataType == ColumnDataType.String)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Rejects a row whose string columns cannot be encoded as strict UTF-8 (for example an unpaired surrogate) before any state
    /// is mutated, so the transaction fails cleanly instead of persisting a lossy U+FFFD substitute.
    /// </summary>
    private void EnsureEncodable(in TRow row)
    {
        if (!_hasStringColumns)
        {
            return;
        }

        try
        {
            _ = TRow.GetSerializedSize(in row);
        }
        catch (EncoderFallbackException ex)
        {
            throw new ArgumentException(
                $"A string column of table '{this.Schema.Name}' contains invalid UTF-16 (an unpaired surrogate) and cannot be stored.",
                nameof(row),
                ex);
        }
    }

    public TRow InsertRow(TRow row, UndoLog undoLog, ChangeLog changeLog)
        => this.Insert(row, undoLog, changeLog);

    public bool UpdateRow(in TRow row, UndoLog undoLog, ChangeLog changeLog)
        => this.Update(in row, undoLog, changeLog);

    public void UpsertRow(in TRow row, UndoLog undoLog, ChangeLog changeLog)
        => this.Upsert(in row, undoLog, changeLog);

    public bool DeleteRow(in TRow row, UndoLog undoLog, ChangeLog changeLog)
        => this.Delete(TRow.GetKey(in row), undoLog, changeLog);

    public void SeedIfAbsent(in TRow row, UndoLog undoLog, ChangeLog changeLog)
    {
        if (!_primaryIndex.ContainsKey(TRow.GetKey(in row)))
        {
            _ = this.Insert(row, undoLog, changeLog);
        }
    }

    internal bool DeleteInternal(TKey key, UndoLog undoLog, ChangeLog changeLog, int depth)
    {
        if (!_primaryIndex.TryGetValue(key, out RowAddress address))
        {
            return false;
        }

        _deletingKeys ??= [];
        if (!_deletingKeys.Add(key))
        {
            return false;
        }

        try
        {
            if (_inboundForeignKeys is not null)
            {
                for (int i = 0; i < _inboundForeignKeys.Count; i++)
                {
                    if (_inboundForeignKeys[i].IsRestrict)
                    {
                        _inboundForeignKeys[i].EnforceOnPrincipalDelete(key, undoLog, changeLog, depth);
                    }
                }

                for (int i = 0; i < _inboundForeignKeys.Count; i++)
                {
                    if (!_inboundForeignKeys[i].IsRestrict)
                    {
                        _inboundForeignKeys[i].EnforceOnPrincipalDelete(key, undoLog, changeLog, depth);
                    }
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
            _ = unchecked(_mutationVersion++);
            return true;
        }
        finally
        {
            _ = _deletingKeys.Remove(key);
        }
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ResetTransactionScratch()
    {
        if (_savedRowCount == 0 && (_deletingKeys is null || _deletingKeys.Count == 0))
        {
            return;
        }

        if (_savedRowCount > 0 && RuntimeHelpers.IsReferenceOrContainsReferences<TRow>())
        {
            Array.Clear(_savedRows, 0, _savedRowCount);
        }

        _savedRowCount = 0;
        _deletingKeys?.Clear();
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
        _deletingKeys?.Clear();
        _walDetachedAddresses?.Clear();
        this.ResetTransactionScratch();
        _nextAutoIncrementValue = 0UL;
        _ = unchecked(_mutationVersion++);
    }

    public void Dispose() => this.ClearAll();

    private int CopyRowsForIndex<TColumn>(ITypedTableIndex<TRow, TColumn> typedIndex, TColumn value, Span<TRow> destination)
    {
        RowAddress[]? rented = destination.Length > 64 ? ArrayPool<RowAddress>.Shared.Rent(destination.Length) : null;
        try
        {
            Span<RowAddress> addresses = rented is not null
                ? rented.AsSpan(0, destination.Length)
                : stackalloc RowAddress[destination.Length];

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
        finally
        {
            if (rented is not null)
            {
                ArrayPool<RowAddress>.Shared.Return(rented);
            }
        }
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
        RowVariableBytesSelector<TRow>? varSelector =
            _tieredManager is not null && RuntimeHelpers.IsReferenceOrContainsReferences<TRow>()
                ? static (in TRow r) => TRow.GetHeapSize(in r)
                : null;
        DataPage<TRow> newPage = _tieredManager is not null
            ? new(newPageId, _pageSlotCapacity, _tieredFaultLoader, _tieredEvictor, _tieredBytesDelta, _tieredSwapDeleter, _tieredEvictedDelta, varSelector)
            : new(newPageId, _pageSlotCapacity);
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
