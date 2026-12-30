// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Environment.Memory;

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
        ChangeAction action,
        TKey key,
        TRow newRow,
        TRow oldRow,
        bool hadOld)
    {
        public readonly ChangeAction Action = action;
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
    /// <param name="key">The primary key to locate.</param>
    /// <param name="row">When this method returns <see langword="true"/>, contains the matching row.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryFindByKey(TKey key, out TRow row) => _rows.TryGetValue(key, out row);

    /// <summary>
    /// Determines whether the local replica contains a row with the specified primary key.
    /// </summary>
    /// <param name="key">The primary key to check.</param>
    /// <returns><see langword="true"/> if present; otherwise, <see langword="false"/>.</returns>
    public bool ContainsKey(TKey key) => _rows.ContainsKey(key);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows from the local replica.
    /// </summary>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of rows copied.</returns>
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

    void IReplicaTable.StageSnapshotRows(ReadOnlySpan<byte> payload)
    {
        DataReader reader = new(payload);
        while (ChangeBatchFormat.TryReadSnapshotRowSpan(ref reader, payload, out ReadOnlySpan<byte> rowBytes))
        {
            DataReader rowReader = new(rowBytes);
            TRow row = TRow.Read(ref rowReader);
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

    void IReplicaTable.PreApply(ChangeAction action, ReadOnlySpan<byte> rowBytes)
    {
        DataReader rowReader = new(rowBytes);
        TRow row = TRow.Read(ref rowReader);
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
                case ChangeAction.Insert:
                case ChangeAction.Update:
                    _rows[m.Key] = m.NewRow;
                    break;

                case ChangeAction.Delete:
                    _ = _rows.Remove(m.Key);
                    break;
                case ChangeAction.None:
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
                case ChangeAction.Insert:
                case ChangeAction.Update:
                    if (m.HadOld)
                    {
                        this.OnUpdate?.Invoke(m.OldRow, m.NewRow);
                    }
                    else
                    {
                        this.OnInsert?.Invoke(m.NewRow);
                    }
                    break;

                case ChangeAction.Delete:
                    if (m.HadOld)
                    {
                        this.OnDelete?.Invoke(m.OldRow);
                    }
                    break;
                case ChangeAction.None:
                    break;
                default:
                    break;
            }
        }

        _pendingCallbacks.Clear();
    }
}
