// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Transactions;

/// <summary>
/// Tracks and coalesces intra-transaction row mutations in zero-allocation pre-allocated buffers.
/// </summary>
internal sealed class ChangeLog
{
    private readonly struct MutationKey(ushort tableOrdinal, RowAddress address) : IEquatable<MutationKey>
    {
        public readonly ushort TableOrdinal = tableOrdinal;
        public readonly RowAddress Address = address;

        public bool Equals(MutationKey other)
            => TableOrdinal == other.TableOrdinal && Address == other.Address;

        public override bool Equals(object? obj) => obj is MutationKey other && this.Equals(other);

        public override int GetHashCode() => HashCode.Combine(TableOrdinal, Address);
    }

    internal readonly struct ChangeRecord(
        ITableStorage table,
        RowAddress address,
        ChangeAction action,
        int deletedSavedRowIndex)
    {
        public readonly ITableStorage Table = table;
        public readonly RowAddress Address = address;
        public readonly ChangeAction Action = action;
        public readonly int DeletedSavedRowIndex = deletedSavedRowIndex;
    }

    private readonly Dictionary<MutationKey, int> _indexByKey = new();
    private ChangeRecord[] _records = new ChangeRecord[64];
    private int _count;
    private int _effectiveCount;

    public int EffectiveCount => _effectiveCount;

    public ReadOnlySpan<ChangeRecord> Records => _records.AsSpan(0, _count);

    public void RecordInsert(ITableStorage table, RowAddress address)
    {
        MutationKey key = new(table.Ordinal, address);
        if (_indexByKey.TryGetValue(key, out int idx))
        {
            if (_records[idx].Action == ChangeAction.None)
            {
                _effectiveCount++;
            }

            _records[idx] = new ChangeRecord(table, address, ChangeAction.Insert, -1);
            return;
        }

        _indexByKey[key] = _count;
        this.Add(new ChangeRecord(table, address, ChangeAction.Insert, -1));
        _effectiveCount++;
    }

    public void RecordUpdate(ITableStorage table, RowAddress address)
    {
        MutationKey key = new(table.Ordinal, address);
        if (_indexByKey.TryGetValue(key, out int idx))
        {
            ChangeRecord existing = _records[idx];
            if (existing.Action == ChangeAction.Insert)
            {
                return;
            }

            if (existing.Action == ChangeAction.None)
            {
                _effectiveCount++;
            }

            _records[idx] = new ChangeRecord(table, address, ChangeAction.Update, -1);
            return;
        }

        _indexByKey[key] = _count;
        this.Add(new ChangeRecord(table, address, ChangeAction.Update, -1));
        _effectiveCount++;
    }

    public void RecordDelete(ITableStorage table, RowAddress address, int savedRowIndex)
    {
        MutationKey key = new(table.Ordinal, address);
        if (_indexByKey.TryGetValue(key, out int idx))
        {
            ChangeRecord existing = _records[idx];
            if (existing.Action == ChangeAction.Insert)
            {
                // Inserted and deleted inside the same transaction: net no-op.
                _records[idx] = new ChangeRecord(table, address, ChangeAction.None, -1);
                _effectiveCount--;
                return;
            }

            if (existing.Action == ChangeAction.None)
            {
                _effectiveCount++;
            }

            _records[idx] = new ChangeRecord(table, address, ChangeAction.Delete, savedRowIndex);
            return;
        }

        _indexByKey[key] = _count;
        this.Add(new ChangeRecord(table, address, ChangeAction.Delete, savedRowIndex));
        _effectiveCount++;
    }

    public void Clear()
    {
        _indexByKey.Clear();
        _count = 0;
        _effectiveCount = 0;
    }

    private void Add(in ChangeRecord record)
    {
        if (_count == _records.Length)
        {
            Array.Resize(ref _records, _records.Length * 2);
        }

        _records[_count++] = record;
    }
}
