// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Contracts.Replication;
using Nalix.Database.Indexing;
using Nalix.Database.Memory;
using Nalix.Database.Transactions;

namespace Nalix.Database.Tables;

/// <summary>
/// Stores rows of <typeparamref name="TRow"/> in off-GC <see cref="DataPage"/> slabs and a <see cref="BlobArena"/>,
/// maintaining primary and secondary indexes with undoable mutations.
/// </summary>
internal sealed class TableContainer<TKey, TRow> : ITableContainer
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
    where TRow : struct, IKeyedTableRow<TRow, TKey>
{
    private readonly PagePool _pagePool;
    private readonly BlobArena _blobArena = new();
    private readonly List<DataPage> _pages = [];
    private readonly PrimaryHashIndex<TKey> _primaryIndex = new();
    private readonly SecondaryColumnIndex[] _secondaryIndexes;
    private readonly int _fixedRowSize;
    private readonly bool _isAutoIncrement;
    private ulong _nextAutoIncrementValue;

    public TableSchema Schema { get; }

    public int Count => _primaryIndex.Count;

    public ulong NextAutoIncrementValue => _nextAutoIncrementValue;

    public TableContainer(PagePool pagePool)
    {
        ArgumentNullException.ThrowIfNull(pagePool);

        _pagePool = pagePool;
        this.Schema = TRow.Schema;
        _fixedRowSize = Math.Max(1, TRow.FixedRowSize);
        _isAutoIncrement = this.Schema.KeyColumnOrdinal >= 0 &&
                           this.Schema.Columns[this.Schema.KeyColumnOrdinal].IsAutoIncrement;

        IReadOnlyList<IndexSchema> indexSchemas = this.Schema.Indexes;
        _secondaryIndexes = new SecondaryColumnIndex[indexSchemas.Count];
        for (int i = 0; i < indexSchemas.Count; i++)
        {
            IndexSchema idxSchema = indexSchemas[i];
            ColumnSchema col = this.Schema.Columns[idxSchema.ColumnOrdinal];
            _secondaryIndexes[i] = new SecondaryColumnIndex(idxSchema, col);
        }
    }

    public void SetNextAutoIncrementValue(ulong value) => _nextAutoIncrementValue = value;

    public bool TryFindByKey(TKey key, out TRow row)
    {
        if (!_primaryIndex.TryGet(key, out RowAddress address))
        {
            row = default;
            return false;
        }

        DataPage page = _pages[(int)address.PageId];
        if (!page.TryGetSlotReadOnly(address.SlotIndex, address.Generation, out ReadOnlySpan<byte> slotSpan))
        {
            row = default;
            return false;
        }

        row = TRow.ReadFixed(slotSpan, _blobArena);
        return true;
    }

    public bool ContainsKey(TKey key) => _primaryIndex.Contains(key);

    public TRow Insert(TRow row, UndoBuffer undoBuffer, ChangeTracker changeTracker)
    {
        TKey key = TRow.GetKey(in row);
        if (_isAutoIncrement && EqualityComparer<TKey>.Default.Equals(key, default))
        {
            undoBuffer.RecordAutoIncrementWatermark(this, _nextAutoIncrementValue);
            _nextAutoIncrementValue++;
            key = FROM_ULONG(_nextAutoIncrementValue);
            TRow.SetKey(ref row, key);
        }
        else if (_isAutoIncrement)
        {
            ulong numericKey = TO_ULONG(key);
            if (numericKey > _nextAutoIncrementValue)
            {
                undoBuffer.RecordAutoIncrementWatermark(this, _nextAutoIncrementValue);
                _nextAutoIncrementValue = numericKey;
            }
        }

        if (_primaryIndex.Contains(key))
        {
            throw new DuplicateKeyException($"Duplicate primary key '{key}' in table '{this.Schema.Name}'.");
        }

        Span<byte> staging = _fixedRowSize <= 512 ? stackalloc byte[_fixedRowSize] : new byte[_fixedRowSize];
        staging.Clear();
        TRow.WriteFixed(in row, staging, _blobArena);

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].ValidateInsert(staging, _blobArena);
        }

        RowAddress address = this.ALLOCATE_SLOT(out Span<byte> slotSpan);
        staging.CopyTo(slotSpan);

        _ = _primaryIndex.TryAdd(key, address);
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Insert(address, slotSpan, _blobArena);
        }

        undoBuffer.RecordInsert(this, address);
        changeTracker.RecordInsert(this, address);
        return row;
    }

    public bool Update(in TRow row, UndoBuffer undoBuffer, ChangeTracker changeTracker)
    {
        TKey key = TRow.GetKey(in row);
        if (!_primaryIndex.TryGet(key, out RowAddress address))
        {
            return false;
        }

        DataPage page = _pages[(int)address.PageId];
        Span<byte> slotSpan = page.GetSlotWritable(address.SlotIndex, address.Generation);

        Span<byte> oldFixed = _fixedRowSize <= 512 ? stackalloc byte[_fixedRowSize] : new byte[_fixedRowSize];
        slotSpan.CopyTo(oldFixed);

        Span<byte> newFixed = _fixedRowSize <= 512 ? stackalloc byte[_fixedRowSize] : new byte[_fixedRowSize];
        newFixed.Clear();
        TRow.WriteFixed(in row, newFixed, _blobArena);

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].ValidateUpdate(oldFixed, newFixed, _blobArena);
        }

        newFixed.CopyTo(slotSpan);

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Update(address, oldFixed, slotSpan, _blobArena);
        }

        undoBuffer.RecordUpdate(this, address, oldFixed);
        changeTracker.RecordUpdate(this, address);
        return true;
    }

    public void Upsert(in TRow row, UndoBuffer undoBuffer, ChangeTracker changeTracker)
    {
        TKey key = TRow.GetKey(in row);
        if (_primaryIndex.Contains(key))
        {
            _ = this.Update(in row, undoBuffer, changeTracker);
        }
        else
        {
            _ = this.Insert(row, undoBuffer, changeTracker);
        }
    }

    public bool Delete(TKey key, UndoBuffer undoBuffer, ChangeTracker changeTracker)
    {
        if (!_primaryIndex.TryGet(key, out RowAddress address))
        {
            return false;
        }

        DataPage page = _pages[(int)address.PageId];
        if (!page.TryGetSlotReadOnly(address.SlotIndex, address.Generation, out ReadOnlySpan<byte> slotSpan))
        {
            return false;
        }

        TRow existingRow = TRow.ReadFixed(slotSpan, _blobArena);
        int wireLen = TRow.GetWireByteCount(in existingRow);
        byte[] deletedWireBytes = new byte[wireLen];
        _ = TRow.SerializeWire(in existingRow, deletedWireBytes);

        Span<byte> oldFixed = _fixedRowSize <= 512 ? stackalloc byte[_fixedRowSize] : new byte[_fixedRowSize];
        slotSpan.CopyTo(oldFixed);

        _ = _primaryIndex.Remove(key);
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Remove(address, oldFixed, _blobArena);
        }

        page.FreeSlot(address.SlotIndex, address.Generation);

        undoBuffer.RecordDelete(this, address, oldFixed);
        changeTracker.RecordDelete(this, address, deletedWireBytes);
        return true;
    }

    public int CopyAllTo(Span<TRow> destination)
    {
        int copied = 0;
        for (int p = 0; p < _pages.Count && copied < destination.Length; p++)
        {
            DataPage page = _pages[p];
            int cursor = 0;
            while (copied < destination.Length &&
                   page.TryGetNextLiveSlot(ref cursor, out ushort slotIndex, out ushort generation))
            {
                if (page.TryGetSlotReadOnly(slotIndex, generation, out ReadOnlySpan<byte> slotSpan))
                {
                    destination[copied++] = TRow.ReadFixed(slotSpan, _blobArena);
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
            DataPage page = _pages[p];
            page.ForEachLiveSlot((slotIndex, generation) =>
            {
                if (page.TryGetSlotReadOnly(slotIndex, generation, out ReadOnlySpan<byte> slotSpan))
                {
                    TRow candidate = TRow.ReadFixed(slotSpan, _blobArena);
                    if (predicate(candidate))
                    {
                        results.Add(candidate);
                    }
                }
            });
        }

        return results;
    }

    public byte[] SerializeRowWire(RowAddress address)
    {
        DataPage page = _pages[(int)address.PageId];
        if (!page.TryGetSlotReadOnly(address.SlotIndex, address.Generation, out ReadOnlySpan<byte> slotSpan))
        {
            throw new InvalidOperationException($"Row slot {address.PageId}:{address.SlotIndex} is not live.");
        }

        TRow row = TRow.ReadFixed(slotSpan, _blobArena);
        byte[] wire = new byte[TRow.GetWireByteCount(in row)];
        _ = TRow.SerializeWire(in row, wire);
        return wire;
    }

    public void ApplyWalOperation(ReplicationAction action, ReadOnlySpan<byte> rowWireBytes)
    {
        TRow row = TRow.DeserializeWire(rowWireBytes, out _);
        TKey key = TRow.GetKey(in row);

        switch (action)
        {
            case ReplicationAction.Insert:
            case ReplicationAction.Update:
                if (_isAutoIncrement)
                {
                    ulong numericKey = TO_ULONG(key);
                    if (numericKey > _nextAutoIncrementValue)
                    {
                        _nextAutoIncrementValue = numericKey;
                    }
                }

                if (_primaryIndex.TryGet(key, out RowAddress existingAddr))
                {
                    DataPage page = _pages[(int)existingAddr.PageId];
                    Span<byte> slotSpan = page.GetSlotWritable(existingAddr.SlotIndex, existingAddr.Generation);
                    Span<byte> oldFixed = _fixedRowSize <= 512 ? stackalloc byte[_fixedRowSize] : new byte[_fixedRowSize];
                    slotSpan.CopyTo(oldFixed);
                    slotSpan.Clear();
                    TRow.WriteFixed(in row, slotSpan, _blobArena);
                    for (int i = 0; i < _secondaryIndexes.Length; i++)
                    {
                        _secondaryIndexes[i].Update(existingAddr, oldFixed, slotSpan, _blobArena);
                    }
                }
                else
                {
                    RowAddress addr = this.ALLOCATE_SLOT(out Span<byte> slotSpan);
                    TRow.WriteFixed(in row, slotSpan, _blobArena);
                    _ = _primaryIndex.TryAdd(key, addr);
                    for (int i = 0; i < _secondaryIndexes.Length; i++)
                    {
                        _secondaryIndexes[i].Insert(addr, slotSpan, _blobArena);
                    }
                }
                break;

            case ReplicationAction.Delete:
                if (_primaryIndex.TryGet(key, out RowAddress delAddr))
                {
                    DataPage page = _pages[(int)delAddr.PageId];
                    if (page.TryGetSlotReadOnly(delAddr.SlotIndex, delAddr.Generation, out ReadOnlySpan<byte> slotSpan))
                    {
                        for (int i = 0; i < _secondaryIndexes.Length; i++)
                        {
                            _secondaryIndexes[i].Remove(delAddr, slotSpan, _blobArena);
                        }
                    }

                    _ = _primaryIndex.Remove(key);
                    page.FreeSlot(delAddr.SlotIndex, delAddr.Generation);
                }
                break;

            default:
                break;
        }
    }

    public void ExportSnapshotRows(List<byte[]> destinationRows)
    {
        for (int p = 0; p < _pages.Count; p++)
        {
            DataPage page = _pages[p];
            page.ForEachLiveSlot((slotIndex, generation) =>
            {
                if (page.TryGetSlotReadOnly(slotIndex, generation, out ReadOnlySpan<byte> slotSpan))
                {
                    TRow row = TRow.ReadFixed(slotSpan, _blobArena);
                    byte[] wire = new byte[TRow.GetWireByteCount(in row)];
                    _ = TRow.SerializeWire(in row, wire);
                    destinationRows.Add(wire);
                }
            });
        }
    }

    public void ImportSnapshotRows(IReadOnlyList<byte[]> rows, ulong nextAutoIncrementValue)
    {
        this.ClearAll();
        _nextAutoIncrementValue = nextAutoIncrementValue;

        for (int i = 0; i < rows.Count; i++)
        {
            this.ApplyWalOperation(ReplicationAction.Insert, rows[i]);
        }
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
        _blobArena.Clear();
        _nextAutoIncrementValue = 0UL;
    }

    public void UndoInsert(RowAddress address)
    {
        DataPage page = _pages[(int)address.PageId];
        if (!page.TryGetSlotReadOnly(address.SlotIndex, address.Generation, out ReadOnlySpan<byte> slotSpan))
        {
            return;
        }

        TRow row = TRow.ReadFixed(slotSpan, _blobArena);
        TKey key = TRow.GetKey(in row);
        _ = _primaryIndex.Remove(key);

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Remove(address, slotSpan, _blobArena);
        }

        page.FreeSlot(address.SlotIndex, address.Generation);
    }

    public void UndoUpdate(RowAddress address, ReadOnlySpan<byte> oldFixedBytes)
    {
        DataPage page = _pages[(int)address.PageId];
        Span<byte> slotSpan = page.GetSlotWritable(address.SlotIndex, address.Generation);

        Span<byte> currentFixed = _fixedRowSize <= 512 ? stackalloc byte[_fixedRowSize] : new byte[_fixedRowSize];
        slotSpan.CopyTo(currentFixed);

        oldFixedBytes.CopyTo(slotSpan);

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Update(address, currentFixed, slotSpan, _blobArena);
        }
    }

    public void UndoDelete(RowAddress address, ReadOnlySpan<byte> oldFixedBytes)
    {
        DataPage page = _pages[(int)address.PageId];
        page.RestoreSlotAt(address.SlotIndex, address.Generation, oldFixedBytes);

        TRow restored = TRow.ReadFixed(oldFixedBytes, _blobArena);
        TKey key = TRow.GetKey(in restored);
        _ = _primaryIndex.TryAdd(key, address);

        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Insert(address, oldFixedBytes, _blobArena);
        }
    }

    public void Dispose()
    {
        this.ClearAll();
        _blobArena.Dispose();
    }

    private RowAddress ALLOCATE_SLOT(out Span<byte> slotSpan)
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].TryAllocateSlot(out ushort slotIndex, out ushort generation, out slotSpan))
            {
                return new RowAddress((uint)i, slotIndex, generation);
            }
        }

        DataPage newPage = new((uint)_pages.Count, _fixedRowSize, _pagePool);
        _pages.Add(newPage);
        _ = newPage.TryAllocateSlot(out ushort newSlot, out ushort newGen, out slotSpan);
        return new RowAddress(newPage.PageId, newSlot, newGen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TKey FROM_ULONG(ulong value)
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
    private static ulong TO_ULONG(TKey key)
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
