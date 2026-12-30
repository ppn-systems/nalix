// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Transactions;

/// <summary>
/// Tracks and coalesces intra-transaction row mutations in zero-allocation pre-allocated buffers,
/// using a linear L1-friendly fast-path for small transactions and savepoint rollback for nested bulk operations.
/// </summary>
internal sealed class ChangeLog
{
    private const int InlineScanThreshold = 8;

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
        int savedRowIndex)
    {
        public readonly ITableStorage Table = table;
        public readonly RowAddress Address = address;
        public readonly ChangeAction Action = action;
        public readonly int SavedRowIndex = savedRowIndex;
    }

    private readonly struct OverwriteHistoryEntry(int index, ChangeRecord previousRecord)
    {
        public readonly int Index = index;
        public readonly ChangeRecord PreviousRecord = previousRecord;
    }

    internal readonly struct ChangeLogSavepoint(int count, int historyCount, int effectiveCount)
    {
        public readonly int Count = count;
        public readonly int HistoryCount = historyCount;
        public readonly int EffectiveCount = effectiveCount;
    }

    private readonly Dictionary<MutationKey, int> _indexByKey = new();
    private MutationKey[] _keys = new MutationKey[64];
    private ChangeRecord[] _records = new ChangeRecord[64];
    private OverwriteHistoryEntry[] _overwriteHistory = new OverwriteHistoryEntry[16];
    private int _count;
    private int _historyCount;
    private int _effectiveCount;
    private bool _useDictionary;
    private bool _hasDuplicateKeys;

    public int EffectiveCount => _effectiveCount;

    public ReadOnlySpan<ChangeRecord> Records => _records.AsSpan(0, _count);

    public ChangeLogSavepoint CaptureSavepoint()
        => new(_count, _historyCount, _effectiveCount);

    public void RollbackTo(ChangeLogSavepoint savepoint)
    {
        for (int i = _historyCount - 1; i >= savepoint.HistoryCount; i--)
        {
            OverwriteHistoryEntry entry = _overwriteHistory[i];
            _records[entry.Index] = entry.PreviousRecord;
        }

        if (_useDictionary)
        {
            for (int i = _count - 1; i >= savepoint.Count; i--)
            {
                _ = _indexByKey.Remove(_keys[i]);
            }

            if (savepoint.Count == 0)
            {
                _hasDuplicateKeys = false;
            }
            else if (_hasDuplicateKeys)
            {
                for (int i = 0; i < savepoint.Count; i++)
                {
                    _indexByKey[_keys[i]] = i;
                }
            }
        }

        _count = savepoint.Count;
        _historyCount = savepoint.HistoryCount;
        _effectiveCount = savepoint.EffectiveCount;
    }

    public void RecordInsert(ITableStorage table, RowAddress address)
    {
        MutationKey key = new(table.Ordinal, address);
        if (this.TryFindExistingIndex(key, out int idx))
        {
            ChangeRecord previous = _records[idx];
            if (previous.Action == ChangeAction.Delete)
            {
                this.PushHistory(idx, in previous);
                _hasDuplicateKeys = true;
                this.AppendNew(key, new ChangeRecord(table, address, ChangeAction.Insert, -1));
                _effectiveCount++;
                return;
            }

            this.PushHistory(idx, in previous);
            if (previous.Action == ChangeAction.None)
            {
                _effectiveCount++;
            }

            _records[idx] = new ChangeRecord(table, address, ChangeAction.Insert, -1);
            return;
        }

        this.AppendNew(key, new ChangeRecord(table, address, ChangeAction.Insert, -1));
        _effectiveCount++;
    }

    public void RecordUpdate(ITableStorage table, RowAddress address, int savedRowIndex)
    {
        MutationKey key = new(table.Ordinal, address);
        if (this.TryFindExistingIndex(key, out int idx))
        {
            ChangeRecord existing = _records[idx];
            if (existing.Action == ChangeAction.Insert)
            {
                return;
            }

            if (existing.Action == ChangeAction.Update)
            {
                return;
            }

            this.PushHistory(idx, in existing);
            if (existing.Action == ChangeAction.None)
            {
                _effectiveCount++;
            }

            _records[idx] = new ChangeRecord(table, address, ChangeAction.Update, savedRowIndex);
            return;
        }

        this.AppendNew(key, new ChangeRecord(table, address, ChangeAction.Update, savedRowIndex));
        _effectiveCount++;
    }

    public void RecordDelete(ITableStorage table, RowAddress address, int savedRowIndex)
    {
        MutationKey key = new(table.Ordinal, address);
        if (this.TryFindExistingIndex(key, out int idx))
        {
            ChangeRecord existing = _records[idx];
            this.PushHistory(idx, in existing);
            if (existing.Action == ChangeAction.Insert)
            {
                // Inserted and deleted inside the same transaction: net no-op.
                _records[idx] = new ChangeRecord(table, address, ChangeAction.None, -1);
                _effectiveCount--;
                return;
            }

            int preservedSavedIdx = existing.Action == ChangeAction.Update && existing.SavedRowIndex >= 0
                ? existing.SavedRowIndex
                : savedRowIndex;

            if (existing.Action == ChangeAction.None)
            {
                _effectiveCount++;
            }

            _records[idx] = new ChangeRecord(table, address, ChangeAction.Delete, preservedSavedIdx);
            return;
        }

        this.AppendNew(key, new ChangeRecord(table, address, ChangeAction.Delete, savedRowIndex));
        _effectiveCount++;
    }

    public void Clear()
    {
        if (_useDictionary)
        {
            _indexByKey.Clear();
            _useDictionary = false;
        }

        _count = 0;
        _historyCount = 0;
        _effectiveCount = 0;
        _hasDuplicateKeys = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFindExistingIndex(MutationKey key, out int index)
    {
        if (!_useDictionary)
        {
            for (int i = _count - 1; i >= 0; i--)
            {
                if (_keys[i].Equals(key))
                {
                    index = i;
                    return true;
                }
            }

            index = -1;
            return false;
        }

        return _indexByKey.TryGetValue(key, out index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendNew(MutationKey key, in ChangeRecord record)
    {
        if (_count == _records.Length)
        {
            int newSize = _records.Length * 2;
            Array.Resize(ref _records, newSize);
            Array.Resize(ref _keys, newSize);
        }

        if (!_useDictionary && _count == InlineScanThreshold)
        {
            _useDictionary = true;
            for (int i = 0; i < _count; i++)
            {
                _indexByKey[_keys[i]] = i;
            }
        }

        int idx = _count++;
        _keys[idx] = key;
        _records[idx] = record;

        if (_useDictionary)
        {
            _indexByKey[key] = idx;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushHistory(int index, in ChangeRecord previous)
    {
        if (_historyCount == _overwriteHistory.Length)
        {
            Array.Resize(ref _overwriteHistory, _overwriteHistory.Length * 2);
        }

        _overwriteHistory[_historyCount++] = new OverwriteHistoryEntry(index, previous);
    }
}
