// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Tables;

namespace Nalix.Database;

/// <summary>
/// Provides read-only point-in-time access to registered database tables.
/// </summary>
public sealed class ReadOnlySnapshot
{
    private readonly Dictionary<TableId, ITableContainer> _tables;

    internal ReadOnlySnapshot(Dictionary<TableId, ITableContainer> tables)
        => _tables = tables;

    /// <summary>
    /// Gets the live row count of the specified table.
    /// </summary>
    public int Count<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GET_TYPED<TKey, TRow>().Count;

    /// <summary>
    /// Attempts to find a row by its primary key.
    /// </summary>
    public bool TryFindByKey<TKey, TRow>(TKey key, out TRow row)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GET_TYPED<TKey, TRow>().TryFindByKey(key, out row);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length live rows into <paramref name="destination"/>.
    /// </summary>
    public int CopyAllTo<TKey, TRow>(Span<TRow> destination)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GET_TYPED<TKey, TRow>().CopyAllTo(destination);

    /// <summary>
    /// Evaluates <paramref name="predicate"/> over live rows and returns matching copies.
    /// </summary>
    public IReadOnlyList<TRow> QueryWhere<TKey, TRow>(Predicate<TRow> predicate)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GET_TYPED<TKey, TRow>().QueryWhere(predicate);

    private TableContainer<TKey, TRow> GET_TYPED<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        TableId tableId = TRow.Schema.Id;
        if (!_tables.TryGetValue(tableId, out ITableContainer? container) ||
            container is not TableContainer<TKey, TRow> typed)
        {
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this DatabaseDataSource.");
        }

        return typed;
    }
}
