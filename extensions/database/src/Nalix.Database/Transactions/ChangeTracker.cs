// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Contracts.Replication;
using Nalix.Database.Tables;

namespace Nalix.Database.Transactions;

/// <summary>
/// Tracks and coalesces intra-transaction row mutations per <c>(TableId, RowAddress)</c>
/// for WAL commit framing and logical replication fan-out.
/// </summary>
internal sealed class ChangeTracker
{
    private readonly struct MutationKey(TableId tableId, RowAddress address) : IEquatable<MutationKey>
    {
        public readonly TableId TableId = tableId;
        public readonly RowAddress Address = address;

        public bool Equals(MutationKey other)
            => TableId == other.TableId && Address == other.Address;

        public override bool Equals(object? obj) => obj is MutationKey other && this.Equals(other);

        public override int GetHashCode() => HashCode.Combine(TableId, Address);
    }

    internal readonly struct TrackedChange(
        ITableContainer table,
        RowAddress address,
        ReplicationAction action,
        byte[]? deletedWireBytes)
    {
        public readonly ITableContainer Table = table;
        public readonly RowAddress Address = address;
        public readonly ReplicationAction Action = action;
        public readonly byte[]? DeletedWireBytes = deletedWireBytes;
    }

    private readonly Dictionary<MutationKey, int> _indexByKey = new();
    private readonly List<TrackedChange> _changes = [];

    public int Count => _changes.Count;

    public void RecordInsert(ITableContainer table, RowAddress address)
    {
        MutationKey key = new(table.Schema.Id, address);
        if (_indexByKey.TryGetValue(key, out int idx))
        {
            _changes[idx] = new TrackedChange(table, address, ReplicationAction.Insert, null);
            return;
        }

        _indexByKey[key] = _changes.Count;
        _changes.Add(new TrackedChange(table, address, ReplicationAction.Insert, null));
    }

    public void RecordUpdate(ITableContainer table, RowAddress address)
    {
        MutationKey key = new(table.Schema.Id, address);
        if (_indexByKey.TryGetValue(key, out int idx))
        {
            TrackedChange existing = _changes[idx];
            if (existing.Action == ReplicationAction.Insert)
            {
                return;
            }

            _changes[idx] = new TrackedChange(table, address, ReplicationAction.Update, null);
            return;
        }

        _indexByKey[key] = _changes.Count;
        _changes.Add(new TrackedChange(table, address, ReplicationAction.Update, null));
    }

    public void RecordDelete(ITableContainer table, RowAddress address, byte[] deletedWireBytes)
    {
        MutationKey key = new(table.Schema.Id, address);
        if (_indexByKey.TryGetValue(key, out int idx))
        {
            TrackedChange existing = _changes[idx];
            if (existing.Action == ReplicationAction.Insert)
            {
                // Inserted and deleted inside the same transaction: net no-op.
                _changes[idx] = new TrackedChange(table, address, 0, null);
                return;
            }
        }
        else
        {
            _indexByKey[key] = _changes.Count;
            _changes.Add(default);
            idx = _changes.Count - 1;
        }

        _changes[idx] = new TrackedChange(table, address, ReplicationAction.Delete, deletedWireBytes);
    }

    public IReadOnlyList<TrackedChange> GetEffectiveChanges()
    {
        if (_changes.Count == 0)
        {
            return [];
        }

        List<TrackedChange> result = new(_changes.Count);
        for (int i = 0; i < _changes.Count; i++)
        {
            if (_changes[i].Action != 0)
            {
                result.Add(_changes[i]);
            }
        }

        return result;
    }

    public void Clear()
    {
        _indexByKey.Clear();
        _changes.Clear();
    }
}
