// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Contracts.Replication;

/// <summary>
/// Maintains a client-side in-memory replica of a server database table synchronized via
/// snapshots and 3-phase atomic transaction deltas.
/// </summary>
/// <typeparam name="TKey">The primary key type.</typeparam>
/// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
public sealed class ReplicaTable<TKey, TRow> : IReplicaTable
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
    where TRow : struct, IKeyedTableRow<TRow, TKey>
{
    private readonly struct StagedMutation(
        ReplicationAction action,
        TKey key,
        TRow newRow,
        TRow oldRow,
        bool hadOld)
    {
        public readonly ReplicationAction Action = action;
        public readonly TKey Key = key;
        public readonly TRow NewRow = newRow;
        public readonly TRow OldRow = oldRow;
        public readonly bool HadOld = hadOld;
    }

    private readonly Dictionary<TKey, TRow> _rows = new();
    private readonly List<TRow> _stagedSnapshot = [];
    private readonly List<StagedMutation> _stagedMutations = [];
    private readonly List<StagedMutation> _pendingCallbacks = [];

    /// <summary>
    /// Raised after a new row is inserted into this replica.
    /// </summary>
    public event Action<TRow>? OnInsert;

    /// <summary>
    /// Raised after an existing row is updated, providing <c>(oldRow, newRow)</c>.
    /// </summary>
    public event Action<TRow, TRow>? OnUpdate;

    /// <summary>
    /// Raised after a row is deleted from this replica.
    /// </summary>
    public event Action<TRow>? OnDelete;

    /// <summary>
    /// Gets the number of rows currently held in the local replica.
    /// </summary>
    public int Count => _rows.Count;

    TableId IReplicaTable.TableId => TRow.Schema.Id;

    /// <summary>
    /// Attempts to find a row in the local replica by its primary key.
    /// </summary>
    public bool TryFindByKey(TKey key, out TRow row) => _rows.TryGetValue(key, out row);

    /// <summary>
    /// Determines whether the local replica contains a row with the specified primary key.
    /// </summary>
    public bool ContainsKey(TKey key) => _rows.ContainsKey(key);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows from the local replica.
    /// </summary>
    public int CopyAllTo(Span<TRow> destination)
    {
        int count = 0;
        foreach (TRow row in _rows.Values)
        {
            if (count >= destination.Length)
            {
                break;
            }

            destination[count++] = row;
        }

        return count;
    }

    void IReplicaTable.StageSnapshotRows(IReadOnlyList<ReadOnlyMemory<byte>> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            TRow row = TRow.DeserializeWire(rows[i].Span, out _);
            _stagedSnapshot.Add(row);
        }
    }

    void IReplicaTable.CommitSnapshot()
    {
        _rows.Clear();
        for (int i = 0; i < _stagedSnapshot.Count; i++)
        {
            TRow row = _stagedSnapshot[i];
            TKey key = TRow.GetKey(in row);
            _rows[key] = row;
        }

        _stagedSnapshot.Clear();

        foreach (TRow row in _rows.Values)
        {
            this.OnInsert?.Invoke(row);
        }
    }

    void IReplicaTable.PreApply(ReplicationAction action, ReadOnlySpan<byte> rowWireBytes)
    {
        TRow row = TRow.DeserializeWire(rowWireBytes, out _);
        TKey key = TRow.GetKey(in row);
        bool hadOld = _rows.TryGetValue(key, out TRow oldRow);
        _stagedMutations.Add(new StagedMutation(action, key, row, oldRow, hadOld));
    }

    void IReplicaTable.ApplyStaged()
    {
        for (int i = 0; i < _stagedMutations.Count; i++)
        {
            StagedMutation m = _stagedMutations[i];
            switch (m.Action)
            {
                case ReplicationAction.Insert:
                case ReplicationAction.Update:
                    _rows[m.Key] = m.NewRow;
                    break;

                case ReplicationAction.Delete:
                    _ = _rows.Remove(m.Key);
                    break;

                default:
                    break;
            }

            _pendingCallbacks.Add(m);
        }

        _stagedMutations.Clear();
    }

    void IReplicaTable.PostApply()
    {
        for (int i = 0; i < _pendingCallbacks.Count; i++)
        {
            StagedMutation m = _pendingCallbacks[i];
            switch (m.Action)
            {
                case ReplicationAction.Insert:
                    if (m.HadOld)
                    {
                        this.OnUpdate?.Invoke(m.OldRow, m.NewRow);
                    }
                    else
                    {
                        this.OnInsert?.Invoke(m.NewRow);
                    }
                    break;

                case ReplicationAction.Update:
                    if (m.HadOld)
                    {
                        this.OnUpdate?.Invoke(m.OldRow, m.NewRow);
                    }
                    else
                    {
                        this.OnInsert?.Invoke(m.NewRow);
                    }
                    break;

                case ReplicationAction.Delete:
                    if (m.HadOld)
                    {
                        this.OnDelete?.Invoke(m.OldRow);
                    }
                    break;

                default:
                    break;
            }
        }

        _pendingCallbacks.Clear();
    }
}
