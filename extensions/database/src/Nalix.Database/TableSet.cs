// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Transactions;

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

    internal TableSet(
        TableStorage<TKey, TRow> storage,
        UndoLog undoLog,
        ChangeLog changeLog)
    {
        _storage = storage;
        _undoLog = undoLog;
        _changeLog = changeLog;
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
        => _storage ?? throw new InvalidOperationException("TableSet is not initialized.");
}
