// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Tables;
using Nalix.Database.Transactions;

namespace Nalix.Database;

/// <summary>
/// Provides strongly typed transactional CRUD operations against a registered database table.
/// </summary>
/// <typeparam name="TKey">The primary key type.</typeparam>
/// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
public sealed class TableSet<TKey, TRow>
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
    where TRow : struct, IKeyedTableRow<TRow, TKey>
{
    private readonly TableContainer<TKey, TRow> _container;
    private readonly UndoBuffer _undoBuffer;
    private readonly ChangeTracker _changeTracker;

    internal TableSet(
        TableContainer<TKey, TRow> container,
        UndoBuffer undoBuffer,
        ChangeTracker changeTracker)
    {
        _container = container;
        _undoBuffer = undoBuffer;
        _changeTracker = changeTracker;
    }

    /// <summary>
    /// Gets the number of live rows currently in the table.
    /// </summary>
    public int Count => _container.Count;

    /// <summary>
    /// Attempts to find a row by its primary key.
    /// </summary>
    /// <param name="key">The primary key to locate.</param>
    /// <param name="row">When this method returns <see langword="true"/>, contains the matching row.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryFindByKey(TKey key, out TRow row) => _container.TryFindByKey(key, out row);

    /// <summary>
    /// Determines whether a row with the specified primary key exists.
    /// </summary>
    /// <param name="key">The primary key to check.</param>
    /// <returns><see langword="true"/> if present; otherwise, <see langword="false"/>.</returns>
    public bool ContainsKey(TKey key) => _container.ContainsKey(key);

    /// <summary>
    /// Inserts a new row into the table, assigning an auto-increment key when configured and unset.
    /// </summary>
    /// <param name="row">The row to insert.</param>
    /// <returns>The inserted row (including any assigned auto-increment key).</returns>
    public TRow Insert(TRow row) => _container.Insert(row, _undoBuffer, _changeTracker);

    /// <summary>
    /// Updates an existing row matching its primary key.
    /// </summary>
    /// <param name="row">The updated row value.</param>
    /// <returns><see langword="true"/> if the row existed and was updated; otherwise, <see langword="false"/>.</returns>
    public bool Update(in TRow row) => _container.Update(in row, _undoBuffer, _changeTracker);

    /// <summary>
    /// Inserts or updates a row by its primary key.
    /// </summary>
    /// <param name="row">The row value to upsert.</param>
    public void Upsert(in TRow row) => _container.Upsert(in row, _undoBuffer, _changeTracker);

    /// <summary>
    /// Deletes a row by its primary key.
    /// </summary>
    /// <param name="key">The primary key to delete.</param>
    /// <returns><see langword="true"/> if the row existed and was deleted; otherwise, <see langword="false"/>.</returns>
    public bool Delete(TKey key) => _container.Delete(key, _undoBuffer, _changeTracker);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length live rows into <paramref name="destination"/>.
    /// </summary>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of rows copied.</returns>
    public int CopyAllTo(Span<TRow> destination) => _container.CopyAllTo(destination);

    /// <summary>
    /// Evaluates <paramref name="predicate"/> over live rows and returns matching copies.
    /// </summary>
    /// <param name="predicate">The filter predicate.</param>
    /// <returns>A read-only list of matching rows.</returns>
    public IReadOnlyList<TRow> QueryWhere(Predicate<TRow> predicate) => _container.QueryWhere(predicate);
}
