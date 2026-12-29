// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Contracts.Messages;

namespace Nalix.Database.Contracts.Replication;

/// <summary>
/// Manages client-side replicated tables and applies server snapshots and transaction deltas
/// atomically across all registered tables in three phases (<c>PreApply</c>, <c>Apply</c>, <c>PostApply</c>).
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
            IReadOnlyList<ReadOnlyMemory<byte>> rows = ChangeSetEncoder.DecodeSnapshotRows(chunk.RowsPayload);
            table.StageSnapshotRows(rows);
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
    /// Applies an atomic <see cref="ReplicationChangeSet"/> using 3-phase orchestration
    /// (<c>PreApply</c> -> <c>Apply</c> -> <c>PostApply</c>).
    /// </summary>
    /// <param name="changeSet">The incoming transaction change set.</param>
    public void ApplyChangeSet(ReplicationChangeSet changeSet)
    {
        ArgumentNullException.ThrowIfNull(changeSet);

        if (changeSet.CommittedLsn <= this.AppliedLsn.Value)
        {
            return;
        }

        IReadOnlyList<ChangeSetEntry> entries = ChangeSetEncoder.Decode(changeSet.EntriesPayload);

        // Phase 1: Decode all entries and capture pre-mutation snapshots before touching any table.
        for (int i = 0; i < entries.Count; i++)
        {
            ChangeSetEntry entry = entries[i];
            if (_tables.TryGetValue(entry.TableId, out IReplicaTable? table))
            {
                table.PreApply(entry.Action, entry.RowWireBytes.Span);
            }
        }

        // Phase 2: Commit all table mutations together so callbacks observe a consistent multi-table state.
        for (int i = 0; i < _orderedTables.Count; i++)
        {
            _orderedTables[i].ApplyStaged();
        }

        this.AppliedLsn = new LogSequenceNumber(changeSet.CommittedLsn);

        // Phase 3: Fire user callbacks after every table in the transaction is updated.
        for (int i = 0; i < _orderedTables.Count; i++)
        {
            _orderedTables[i].PostApply();
        }
    }
}
