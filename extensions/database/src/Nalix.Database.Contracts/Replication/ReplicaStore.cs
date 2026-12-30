// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Contracts.Packets;
using Nalix.Environment.Memory;

namespace Nalix.Database.Contracts.Replication;

/// <summary>
/// Manages client-side replicated tables and applies server snapshots and transaction deltas
/// atomically across all registered tables in three phases (<c>PreApply</c>, <c>Apply</c>, <c>PostApply</c>)
/// with zero intermediate array allocation.
/// </summary>
public sealed class ReplicaStore
{
    private readonly Dictionary<TableId, IReplicaTable> _tables = new();
    private readonly List<IReplicaTable> _orderedTables = [];

    /// <summary>
    /// Gets the highest <see cref="LogSequenceNumber"/> applied to this client replica.
    /// </summary>
    public LogSequenceNumber AppliedLsn { get; private set; }

    /// <summary>
    /// Registers a <see cref="ReplicaTable{TKey, TRow}"/> for the specified table schema.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>This <see cref="ReplicaStore"/> instance for chaining.</returns>
    public ReplicaStore RegisterTable<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        TableId tableId = TRow.Schema.Id;
        if (!_tables.ContainsKey(tableId))
        {
            ReplicaTable<TKey, TRow> table = new();
            _tables.Add(tableId, table);
            _orderedTables.Add(table);
        }

        return this;
    }

    /// <summary>
    /// Gets the registered <see cref="ReplicaTable{TKey, TRow}"/> for <typeparamref name="TRow"/>.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>The typed <see cref="ReplicaTable{TKey, TRow}"/> instance.</returns>
    public ReplicaTable<TKey, TRow> Table<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        if (!_tables.TryGetValue(TRow.Schema.Id, out IReplicaTable? table) ||
            table is not ReplicaTable<TKey, TRow> typed)
        {
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this ReplicaStore.");
        }

        return typed;
    }

    /// <summary>
    /// Applies a <see cref="ReplicationSnapshotChunk"/>, committing atomically once <see cref="ReplicationSnapshotChunk.IsEndOfStream"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="chunk">The incoming snapshot chunk.</param>
    public void ApplySnapshotChunk(ReplicationSnapshotChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        if (!_tables.TryGetValue(new TableId(chunk.TableId), out IReplicaTable? table))
        {
            return;
        }

        if (!chunk.RowsPayload.IsEmpty)
        {
            table.StageSnapshotRows(chunk.RowsPayload.Span);
        }

        if (chunk.IsEndOfStream)
        {
            table.CommitSnapshot();
            if (chunk.SnapshotLsn > this.AppliedLsn.Value)
            {
                this.AppliedLsn = new LogSequenceNumber(chunk.SnapshotLsn);
            }
        }
    }

    /// <summary>
    /// Applies a raw binary change-set batch encoded via <see cref="ChangeBatchFormat"/> using 3-phase orchestration
    /// (<c>PreApply</c> -> <c>Apply</c> -> <c>PostApply</c>).
    /// </summary>
    /// <param name="committedLsn">The committed <see cref="LogSequenceNumber"/> of the batch.</param>
    /// <param name="entriesPayload">The binary change-batch payload.</param>
    public void ApplyChangeBatch(LogSequenceNumber committedLsn, ReadOnlySpan<byte> entriesPayload)
    {
        if (committedLsn <= this.AppliedLsn)
        {
            return;
        }

        if (!entriesPayload.IsEmpty)
        {
            DataReader reader = new(entriesPayload);
            while (ChangeBatchFormat.TryReadEntrySpan(
                ref reader,
                entriesPayload,
                out TableId tableId,
                out ChangeAction action,
                out ReadOnlySpan<byte> rowBytes))
            {
                if (_tables.TryGetValue(tableId, out IReplicaTable? table))
                {
                    table.PreApply(action, rowBytes);
                }
            }

            for (int i = 0; i < _orderedTables.Count; i++)
            {
                _orderedTables[i].ApplyStaged();
            }
        }

        this.AppliedLsn = committedLsn;

        for (int i = 0; i < _orderedTables.Count; i++)
        {
            _orderedTables[i].PostApply();
        }
    }

    /// <summary>
    /// Applies an atomic <see cref="ReplicationChangeSet"/> packet using 3-phase orchestration.
    /// </summary>
    /// <param name="changeSet">The incoming transaction change-set packet.</param>
    public void ApplyChangeSet(ReplicationChangeSet changeSet)
    {
        ArgumentNullException.ThrowIfNull(changeSet);
        this.ApplyChangeBatch(new LogSequenceNumber(changeSet.CommittedLsn), changeSet.EntriesPayload.Span);
    }
}
