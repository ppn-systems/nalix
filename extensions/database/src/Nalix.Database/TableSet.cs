// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Collections;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Transactions;
using Nalix.Database.Queries;

namespace Nalix.Database;

/// <summary>
/// Provides strongly typed, zero-allocation transactional CRUD and index operations against a registered database table.
/// </summary>
/// <typeparam name="TKey">The primary key type.</typeparam>
/// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
public readonly struct TableSet<TKey, TRow> : IEquatable<TableSet<TKey, TRow>>
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
    where TRow : struct, IKeyedTableRow<TRow, TKey>
{
    private readonly TableStorage<TKey, TRow>? _storage;
    private readonly UndoLog? _undoLog;
    private readonly ChangeLog? _changeLog;
    private readonly DatabaseDataSource? _owner;
    private readonly ulong _txToken;

    internal TableSet(
        TableStorage<TKey, TRow> storage,
        UndoLog undoLog,
        ChangeLog changeLog,
        DatabaseDataSource? owner = null,
        ulong txToken = 0UL)
    {
        _storage = storage;
        _undoLog = undoLog;
        _changeLog = changeLog;
        _owner = owner;
        _txToken = txToken;
    }

    /// <summary>
    /// Gets the number of live rows currently in the table.
    /// </summary>
    public int Count => this.EnsureStorage().Count;

    /// <summary>
    /// Attempts to find a row by its primary key.
    /// </summary>
    /// <param name="key">The primary key to locate.</param>
    /// <param name="row">When this method returns <see langword="true"/>, contains the matching row.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryFindByKey(TKey key, out TRow row)
        => this.EnsureStorage().TryFindByKey(key, out row);

    /// <summary>
    /// Attempts to find a row using a unique secondary index.
    /// </summary>
    /// <typeparam name="TColumn">The indexed column type.</typeparam>
    /// <param name="indexName">The declared unique index name.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="row">When this method returns <see langword="true"/>, contains the matching row.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryFindByUniqueIndex<TColumn>(string indexName, TColumn value, out TRow row)
        => this.EnsureStorage().TryFindByUniqueIndex(indexName, value, out row);

    /// <summary>
    /// Attempts to find a row in <c>O(1)</c> using a source-generated typed index handle.
    /// </summary>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="row">When this method returns <see langword="true"/>, contains the matching row.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryFindByUniqueIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, out TRow row)
        => this.EnsureStorage().TryFindByUniqueIndex(index, value, out row);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows matching a secondary index value.
    /// </summary>
    /// <typeparam name="TColumn">The indexed column type.</typeparam>
    /// <param name="indexName">The declared index name.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of matching rows copied.</returns>
    public int QueryByIndex<TColumn>(string indexName, TColumn value, Span<TRow> destination)
        => this.EnsureStorage().QueryByIndex(indexName, value, destination);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows matching a source-generated typed index handle.
    /// </summary>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of matching rows copied.</returns>
    public int QueryByIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, Span<TRow> destination)
        => this.EnsureStorage().QueryByIndex(index, value, destination);

    /// <summary>
    /// Opens a zero-allocation cursor scanning all live rows in the table.
    /// </summary>
    /// <returns>A stack-only <see cref="TableRowCursor{TRow}"/> enumerator.</returns>
    public TableRowCursor<TRow> Scan()
        => this.EnsureStorage().Scan();

    /// <summary>
    /// Opens a zero-allocation cursor yielding all rows matching <paramref name="value"/> in <paramref name="index"/>.
    /// </summary>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <returns>A stack-only <see cref="IndexRowCursor{TRow}"/> enumerator.</returns>
    public IndexRowCursor<TRow> QueryIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value)
        => this.EnsureStorage().QueryIndex(index, value);

    /// <summary>
    /// Opens a zero-allocation cursor yielding rows across an ordered key range.
    /// </summary>
    /// <typeparam name="TColumn">The ordered column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated ordered index handle.</param>
    /// <param name="minValue">The lower bound key.</param>
    /// <param name="maxValue">The upper bound key.</param>
    /// <param name="includeMin">Whether <paramref name="minValue"/> is inclusive.</param>
    /// <param name="includeMax">Whether <paramref name="maxValue"/> is inclusive.</param>
    /// <returns>A stack-only <see cref="RangeRowCursor{TRow, TColumn}"/> enumerator.</returns>
    public RangeRowCursor<TRow, TColumn> QueryRange<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn minValue,
        TColumn maxValue,
        bool includeMin = true,
        bool includeMax = true)
        => this.EnsureStorage().QueryRange(index, minValue, maxValue, includeMin, includeMax);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows ordered by <paramref name="index"/>.
    /// </summary>
    /// <typeparam name="TColumn">The ordered column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated ordered index handle.</param>
    /// <param name="destination">The destination span.</param>
    /// <param name="descending">Whether to return highest keys first.</param>
    /// <returns>The number of rows copied.</returns>
    public int QueryTop<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        Span<TRow> destination,
        bool descending = true)
        => this.EnsureStorage().QueryTop(index, destination, descending);

    /// <summary>Opens a zero-allocation fluent query scanning all live rows in the table.</summary>
    public TableQuery<TRow> AsQuery() => new(this.EnsureStorage().Scan());

    /// <summary>Opens a zero-allocation fluent query filtered by <paramref name="predicate"/>.</summary>
    public TableQuery<TRow> Where(RowPredicate<TRow> predicate)
        => new TableQuery<TRow>(this.EnsureStorage().Scan()).Where(predicate);

    /// <summary>Opens a zero-allocation stateful fluent query filtered by <paramref name="predicate"/> without closure allocation.</summary>
    public StatefulTableQuery<TRow, TState> Where<TState>(TState state, StatefulRowPredicate<TRow, TState> predicate)
        => new(this.EnsureStorage().Scan(), state, predicate);

    /// <summary>Opens a zero-allocation fluent query over rows matching <paramref name="value"/> in <paramref name="index"/>.</summary>
    public IndexQuery<TRow> WhereIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value)
        => new(this.EnsureStorage().QueryIndex(index, value));

    /// <summary>Opens a zero-allocation fluent query over rows across an ordered index range.</summary>
    public RangeQuery<TRow, TColumn> WhereRange<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn minValue,
        TColumn maxValue,
        bool includeMin = true,
        bool includeMax = true)
        => new(this.EnsureStorage().QueryRange(index, minValue, maxValue, includeMin, includeMax));

    /// <summary>
    /// Deletes all rows matching <paramref name="predicate"/> within the current transaction and returns the number of deleted rows.
    /// </summary>
    /// <param name="predicate">The row filter predicate.</param>
    /// <returns>The number of matching rows deleted, including matching rows removed earlier in the same call by a
    /// cascading foreign key; rows removed only through a cascade are not counted.</returns>
    public int ExecuteDelete(RowPredicate<TRow> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        TableStorage<TKey, TRow> storage = this.EnsureStorage();
        PooledValueBuffer<TKey> keys = new(0);
        try
        {
            foreach (TRow row in storage.Scan())
            {
                if (predicate(in row))
                {
                    TKey key = TRow.GetKey(in row);
                    keys.Add(in key);
                }
            }

            return this.DeletePooledKeys(storage, keys.Span);
        }
        finally
        {
            keys.Dispose();
        }
    }

    /// <summary>
    /// Deletes all rows matching <paramref name="predicate"/> using caller-supplied state without closure allocation.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="predicate"/>.</param>
    /// <param name="predicate">The stateful row filter predicate.</param>
    /// <returns>The number of matching rows deleted, including matching rows removed earlier in the same call by a
    /// cascading foreign key; rows removed only through a cascade are not counted.</returns>
    public int ExecuteDelete<TState>(TState state, StatefulRowPredicate<TRow, TState> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        TableStorage<TKey, TRow> storage = this.EnsureStorage();
        PooledValueBuffer<TKey> keys = new(0);
        try
        {
            foreach (TRow row in storage.Scan())
            {
                if (predicate(in row, state))
                {
                    TKey key = TRow.GetKey(in row);
                    keys.Add(in key);
                }
            }

            return this.DeletePooledKeys(storage, keys.Span);
        }
        finally
        {
            keys.Dispose();
        }
    }

    /// <summary>
    /// Deletes all rows matching <paramref name="value"/> in <paramref name="index"/> within the current transaction.
    /// </summary>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <returns>The number of matching rows deleted, including matching rows removed earlier in the same call by a
    /// cascading foreign key; rows removed only through a cascade are not counted.</returns>
    public int ExecuteDeleteByIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value)
    {
        TableStorage<TKey, TRow> storage = this.EnsureStorage();
        PooledValueBuffer<TKey> keys = new(0);
        try
        {
            foreach (TRow row in storage.QueryIndex(index, value))
            {
                TKey key = TRow.GetKey(in row);
                keys.Add(in key);
            }

            return this.DeletePooledKeys(storage, keys.Span);
        }
        finally
        {
            keys.Dispose();
        }
    }

    /// <summary>
    /// Deletes all rows within the specified ordered index key range within the current transaction.
    /// </summary>
    /// <typeparam name="TColumn">The ordered column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated ordered index handle.</param>
    /// <param name="min">The lower bound key.</param>
    /// <param name="max">The upper bound key.</param>
    /// <param name="includeMin">Whether <paramref name="min"/> is inclusive.</param>
    /// <param name="includeMax">Whether <paramref name="max"/> is inclusive.</param>
    /// <returns>The number of matching rows deleted, including matching rows removed earlier in the same call by a
    /// cascading foreign key; rows removed only through a cascade are not counted.</returns>
    public int ExecuteDeleteByRange<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn min,
        TColumn max,
        bool includeMin = true,
        bool includeMax = true)
    {
        TableStorage<TKey, TRow> storage = this.EnsureStorage();
        PooledValueBuffer<TKey> keys = new(0);
        try
        {
            foreach (TRow row in storage.QueryRange(index, min, max, includeMin, includeMax))
            {
                TKey key = TRow.GetKey(in row);
                keys.Add(in key);
            }

            return this.DeletePooledKeys(storage, keys.Span);
        }
        finally
        {
            keys.Dispose();
        }
    }

    /// <summary>
    /// Updates all rows matching <paramref name="predicate"/> in-place within the current transaction.
    /// </summary>
    /// <param name="predicate">The row filter predicate.</param>
    /// <param name="mutator">The mutation callback applied to each matching row.</param>
    /// <returns>The number of rows updated.</returns>
    public int ExecuteUpdate(RowPredicate<TRow> predicate, RowMutator<TRow> mutator)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(mutator);

        TableStorage<TKey, TRow> storage = this.EnsureStorage();
        PooledValueBuffer<TRow> matches = new(0);
        try
        {
            foreach (TRow row in storage.Scan())
            {
                if (predicate(in row))
                {
                    matches.Add(in row);
                }
            }

            return this.ApplyPooledUpdates(storage, matches.Span, mutator, static (ref r, cb) => cb(ref r));
        }
        finally
        {
            matches.Dispose();
        }
    }

    /// <summary>
    /// Updates all rows matching <paramref name="predicate"/> using caller-supplied state without closure allocation.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="mutator"/>.</param>
    /// <param name="predicate">The row filter predicate.</param>
    /// <param name="mutator">The mutation callback applied to each matching row.</param>
    /// <returns>The number of rows updated.</returns>
    public int ExecuteUpdate<TState>(
        TState state,
        RowPredicate<TRow> predicate,
        StatefulRowMutator<TRow, TState> mutator)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(mutator);

        TableStorage<TKey, TRow> storage = this.EnsureStorage();
        PooledValueBuffer<TRow> matches = new(0);
        try
        {
            foreach (TRow row in storage.Scan())
            {
                if (predicate(in row))
                {
                    matches.Add(in row);
                }
            }

            return this.ApplyPooledUpdates(storage, matches.Span, state, mutator);
        }
        finally
        {
            matches.Dispose();
        }
    }

    /// <summary>
    /// Updates all rows matching a stateful <paramref name="predicate"/> using caller-supplied <paramref name="state"/> without closure allocation.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <param name="state">The caller state forwarded to both <paramref name="predicate"/> and <paramref name="mutator"/>.</param>
    /// <param name="predicate">The stateful row filter predicate.</param>
    /// <param name="mutator">The mutation callback applied to each matching row.</param>
    /// <returns>The number of rows updated.</returns>
    public int ExecuteUpdate<TState>(
        TState state,
        StatefulRowPredicate<TRow, TState> predicate,
        StatefulRowMutator<TRow, TState> mutator)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(mutator);

        TableStorage<TKey, TRow> storage = this.EnsureStorage();
        PooledValueBuffer<TRow> matches = new(0);
        try
        {
            foreach (TRow row in storage.Scan())
            {
                if (predicate(in row, state))
                {
                    matches.Add(in row);
                }
            }

            return this.ApplyPooledUpdates(storage, matches.Span, state, mutator);
        }
        finally
        {
            matches.Dispose();
        }
    }

    /// <summary>
    /// Determines whether a row with the specified primary key exists.
    /// </summary>
    /// <param name="key">The primary key to check.</param>
    /// <returns><see langword="true"/> if present; otherwise, <see langword="false"/>.</returns>
    public bool ContainsKey(TKey key)
        => this.EnsureStorage().ContainsKey(key);

    /// <summary>
    /// Inserts a new row into the table, assigning an auto-increment key when configured and unset.
    /// </summary>
    /// <param name="row">The row to insert.</param>
    /// <returns>The inserted row (including any assigned auto-increment key).</returns>
    public TRow Insert(TRow row)
        => this.EnsureStorage().Insert(row, _undoLog!, _changeLog!);

    /// <summary>
    /// Updates an existing row matching its primary key.
    /// </summary>
    /// <param name="row">The updated row value.</param>
    /// <returns><see langword="true"/> if the row existed and was updated; otherwise, <see langword="false"/>.</returns>
    public bool Update(in TRow row)
        => this.EnsureStorage().Update(in row, _undoLog!, _changeLog!);

    /// <summary>
    /// Inserts or updates a row by its primary key.
    /// </summary>
    /// <param name="row">The row value to upsert.</param>
    public void Upsert(in TRow row)
        => this.EnsureStorage().Upsert(in row, _undoLog!, _changeLog!);

    /// <summary>
    /// Deletes a row by its primary key.
    /// </summary>
    /// <param name="key">The primary key to delete.</param>
    /// <returns><see langword="true"/> if the row existed and was deleted; otherwise, <see langword="false"/>.</returns>
    public bool Delete(TKey key)
        => this.EnsureStorage().Delete(key, _undoLog!, _changeLog!);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length live rows into <paramref name="destination"/>.
    /// </summary>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of rows copied.</returns>
    public int CopyAllTo(Span<TRow> destination)
        => this.EnsureStorage().CopyAllTo(destination);

    /// <summary>
    /// Evaluates <paramref name="predicate"/> over live rows and returns matching copies.
    /// </summary>
    /// <param name="predicate">The filter predicate.</param>
    /// <returns>A read-only list of matching rows.</returns>
    public IReadOnlyList<TRow> QueryWhere(Predicate<TRow> predicate)
        => this.EnsureStorage().QueryWhere(predicate);

    /// <inheritdoc/>
    public bool Equals(TableSet<TKey, TRow> other)
        => ReferenceEquals(_storage, other._storage)
        && ReferenceEquals(_undoLog, other._undoLog)
        && ReferenceEquals(_changeLog, other._changeLog);

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is TableSet<TKey, TRow> other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(_storage, _undoLog, _changeLog);

    /// <summary>
    /// Determines whether two <see cref="TableSet{TKey, TRow}"/> handles are equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if both handles reference the same transaction context.</returns>
    public static bool operator ==(TableSet<TKey, TRow> left, TableSet<TKey, TRow> right)
        => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="TableSet{TKey, TRow}"/> handles are not equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if the handles differ.</returns>
    public static bool operator !=(TableSet<TKey, TRow> left, TableSet<TKey, TRow> right)
        => !left.Equals(right);

    private TableStorage<TKey, TRow> EnsureStorage()
    {
        if (_owner is not null && (!_owner.IsWriteLockHeld || _owner.ActiveTxToken != _txToken))
        {
            throw new InvalidOperationException("TableSet cannot be accessed outside its active DatabaseTransaction callback.");
        }

        return _storage ?? throw new InvalidOperationException("TableSet is not initialized.");
    }

    private int DeletePooledKeys(TableStorage<TKey, TRow> storage, ReadOnlySpan<TKey> keys)
    {
        if (keys.IsEmpty)
        {
            return 0;
        }

        int undoSavepoint = _undoLog!.Count;
        ChangeLog.ChangeLogSavepoint changeSavepoint = _changeLog!.CaptureSavepoint();
        int deleted = 0;
        try
        {
            for (int i = 0; i < keys.Length; i++)
            {
                // A matched row already removed by a cascade from an earlier match in this call is still deleted by it.
                if (storage.Delete(keys[i], _undoLog, _changeLog) || !storage.ContainsKey(keys[i]))
                {
                    deleted++;
                }
            }

            return deleted;
        }
        catch
        {
            _undoLog.RollbackTo(undoSavepoint);
            _changeLog.RollbackTo(changeSavepoint);
            throw;
        }
    }

    private int ApplyPooledUpdates<TState>(
        TableStorage<TKey, TRow> storage,
        ReadOnlySpan<TRow> matches,
        TState state,
        StatefulRowMutator<TRow, TState> mutator)
    {
        if (matches.IsEmpty)
        {
            return 0;
        }

        int undoSavepoint = _undoLog!.Count;
        ChangeLog.ChangeLogSavepoint changeSavepoint = _changeLog!.CaptureSavepoint();
        int updated = 0;
        try
        {
            for (int i = 0; i < matches.Length; i++)
            {
                TRow row = matches[i];
                TKey originalKey = TRow.GetKey(in row);
                mutator(ref row, state);
                EnsurePrimaryKeyUnchanged(originalKey, TRow.GetKey(in row));
                if (storage.Update(in row, _undoLog, _changeLog))
                {
                    updated++;
                }
            }

            return updated;
        }
        catch
        {
            _undoLog.RollbackTo(undoSavepoint);
            _changeLog.RollbackTo(changeSavepoint);
            throw;
        }
    }

    private static void EnsurePrimaryKeyUnchanged(TKey originalKey, TKey updatedKey)
    {
        if (!EqualityComparer<TKey>.Default.Equals(originalKey, updatedKey))
        {
            throw new InvalidOperationException($"ExecuteUpdate cannot modify the primary key of table '{TRow.TableName}'.");
        }
    }
}
