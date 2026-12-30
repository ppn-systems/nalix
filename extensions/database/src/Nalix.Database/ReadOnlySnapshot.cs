// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database;

/// <summary>
/// Provides zero-allocation, read-only point-in-time access to registered database tables.
/// </summary>
public readonly struct ReadOnlySnapshot : IEquatable<ReadOnlySnapshot>
{
    private readonly TableDirectory? _tables;
    private readonly DatabaseDataSource? _owner;

    internal ReadOnlySnapshot(TableDirectory tables, DatabaseDataSource? owner = null)
    {
        _tables = tables;
        _owner = owner;
    }

    /// <summary>
    /// Gets a strongly typed <see cref="ReadTableSet{TKey, TRow}"/> handle for fluent read-only queries.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>A <see cref="ReadTableSet{TKey, TRow}"/> bound to this snapshot.</returns>
    public ReadTableSet<TKey, TRow> Table<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => new(this.GetTyped<TKey, TRow>(), _owner);

    /// <summary>
    /// Gets the live row count of the specified table without repeating its primary key type parameter.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>The number of live rows in the table.</returns>
    public int Count<TRow>()
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().Count;

    /// <summary>
    /// Attempts to find a row in <c>O(1)</c> using a source-generated typed index handle without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="row">When this method returns <see langword="true"/>, contains the matching row.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryFindByUniqueIndex<TRow, TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, out TRow row)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().TryFindByUniqueIndex(index, value, out row);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows matching a source-generated typed index handle without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of matching rows copied.</returns>
    public int QueryByIndex<TRow, TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, Span<TRow> destination)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().QueryByIndex(index, value, destination);

    /// <summary>
    /// Opens a zero-allocation cursor scanning all live rows in the specified table without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>A stack-only <see cref="TableRowCursor{TRow}"/> enumerator.</returns>
    public TableRowCursor<TRow> Scan<TRow>()
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().Scan();

    /// <summary>
    /// Opens a zero-allocation cursor yielding all rows matching <paramref name="value"/> in <paramref name="index"/> without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <returns>A stack-only <see cref="IndexRowCursor{TRow}"/> enumerator.</returns>
    public IndexRowCursor<TRow> QueryIndex<TRow, TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().QueryIndex(index, value);

    /// <summary>
    /// Opens a zero-allocation cursor yielding rows across an ordered key range without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The ordered column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated ordered index handle.</param>
    /// <param name="minValue">The lower bound key.</param>
    /// <param name="maxValue">The upper bound key.</param>
    /// <param name="includeMin">Whether <paramref name="minValue"/> is inclusive.</param>
    /// <param name="includeMax">Whether <paramref name="maxValue"/> is inclusive.</param>
    /// <returns>A stack-only <see cref="RangeRowCursor{TRow, TColumn}"/> enumerator.</returns>
    public RangeRowCursor<TRow, TColumn> QueryRange<TRow, TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn minValue,
        TColumn maxValue,
        bool includeMin = true,
        bool includeMax = true)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().QueryRange(index, minValue, maxValue, includeMin, includeMax);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows ordered by <paramref name="index"/> without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The ordered column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated ordered index handle.</param>
    /// <param name="destination">The destination span.</param>
    /// <param name="descending">Whether to return highest keys first.</param>
    /// <returns>The number of rows copied.</returns>
    public int QueryTop<TRow, TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        Span<TRow> destination,
        bool descending = true)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().QueryTop(index, destination, descending);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length live rows into <paramref name="destination"/> without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of rows copied.</returns>
    public int CopyAllTo<TRow>(Span<TRow> destination)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().CopyAllTo(destination);

    /// <summary>
    /// Gets the live row count of the specified table.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>The number of live rows in the table.</returns>
    public int Count<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().Count;

    /// <summary>
    /// Attempts to find a row by its primary key.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="key">The primary key to locate.</param>
    /// <param name="row">When this method returns <see langword="true"/>, contains the matching row.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryFindByKey<TKey, TRow>(TKey key, out TRow row)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().TryFindByKey(key, out row);

    /// <summary>
    /// Attempts to find a row using a unique secondary index.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The indexed column type.</typeparam>
    /// <param name="indexName">The declared unique index name.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="row">When this method returns <see langword="true"/>, contains the matching row.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryFindByUniqueIndex<TKey, TRow, TColumn>(string indexName, TColumn value, out TRow row)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().TryFindByUniqueIndex(indexName, value, out row);

    /// <summary>
    /// Attempts to find a row in <c>O(1)</c> using a source-generated typed index handle.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="row">When this method returns <see langword="true"/>, contains the matching row.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryFindByUniqueIndex<TKey, TRow, TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, out TRow row)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().TryFindByUniqueIndex(index, value, out row);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows matching a secondary index value.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The indexed column type.</typeparam>
    /// <param name="indexName">The declared index name.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of matching rows copied.</returns>
    public int QueryByIndex<TKey, TRow, TColumn>(string indexName, TColumn value, Span<TRow> destination)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().QueryByIndex(indexName, value, destination);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows matching a source-generated typed index handle.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of matching rows copied.</returns>
    public int QueryByIndex<TKey, TRow, TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, Span<TRow> destination)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().QueryByIndex(index, value, destination);

    /// <summary>
    /// Opens a zero-allocation cursor scanning all live rows in the specified table.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>A stack-only <see cref="TableRowCursor{TRow}"/> enumerator.</returns>
    public TableRowCursor<TRow> Scan<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().Scan();

    /// <summary>
    /// Opens a zero-allocation cursor yielding all rows matching <paramref name="value"/> in <paramref name="index"/>.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated index handle.</param>
    /// <param name="value">The indexed value to match.</param>
    /// <returns>A stack-only <see cref="IndexRowCursor{TRow}"/> enumerator.</returns>
    public IndexRowCursor<TRow> QueryIndex<TKey, TRow, TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().QueryIndex(index, value);

    /// <summary>
    /// Opens a zero-allocation cursor yielding rows across an ordered key range.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The ordered column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated ordered index handle.</param>
    /// <param name="minValue">The lower bound key.</param>
    /// <param name="maxValue">The upper bound key.</param>
    /// <param name="includeMin">Whether <paramref name="minValue"/> is inclusive.</param>
    /// <param name="includeMax">Whether <paramref name="maxValue"/> is inclusive.</param>
    /// <returns>A stack-only <see cref="RangeRowCursor{TRow, TColumn}"/> enumerator.</returns>
    public RangeRowCursor<TRow, TColumn> QueryRange<TKey, TRow, TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn minValue,
        TColumn maxValue,
        bool includeMin = true,
        bool includeMax = true)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().QueryRange(index, minValue, maxValue, includeMin, includeMax);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length rows ordered by <paramref name="index"/>.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <typeparam name="TColumn">The ordered column or composite tuple type.</typeparam>
    /// <param name="index">The source-generated ordered index handle.</param>
    /// <param name="destination">The destination span.</param>
    /// <param name="descending">Whether to return highest keys first.</param>
    /// <returns>The number of rows copied.</returns>
    public int QueryTop<TKey, TRow, TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        Span<TRow> destination,
        bool descending = true)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().QueryTop(index, destination, descending);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length live rows into <paramref name="destination"/>.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of rows copied.</returns>
    public int CopyAllTo<TKey, TRow>(Span<TRow> destination)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().CopyAllTo(destination);

    /// <summary>
    /// Evaluates <paramref name="predicate"/> over live rows and returns matching copies.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="predicate">The filter predicate.</param>
    /// <returns>A read-only list of matching rows.</returns>
    public IReadOnlyList<TRow> QueryWhere<TKey, TRow>(Predicate<TRow> predicate)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => this.GetTyped<TKey, TRow>().QueryWhere(predicate);

    /// <inheritdoc/>
    public bool Equals(ReadOnlySnapshot other)
        => ReferenceEquals(_tables, other._tables);

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is ReadOnlySnapshot other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
        => _tables?.GetHashCode() ?? 0;

    /// <summary>
    /// Determines whether two <see cref="ReadOnlySnapshot"/> handles are equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if both handles reference the same snapshot table map.</returns>
    public static bool operator ==(ReadOnlySnapshot left, ReadOnlySnapshot right)
        => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="ReadOnlySnapshot"/> handles are not equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if the handles differ.</returns>
    public static bool operator !=(ReadOnlySnapshot left, ReadOnlySnapshot right)
        => !left.Equals(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TableStorage<TKey, TRow> GetTyped<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        this.ValidateScope();
        TableDirectory tables = _tables ?? throw new InvalidOperationException("ReadOnlySnapshot is not initialized.");
        TableId tableId = TRow.Schema.Id;
        if (!tables.TryGetValue(tableId, out ITableStorage? storage) ||
            storage is not TableStorage<TKey, TRow> typed)
        {
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this DatabaseDataSource.");
        }

        return typed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IRowTableStorage<TRow> GetRowTyped<TRow>()
        where TRow : struct, ITableRow<TRow>
    {
        this.ValidateScope();
        TableDirectory tables = _tables ?? throw new InvalidOperationException("ReadOnlySnapshot is not initialized.");
        TableId tableId = TRow.Schema.Id;
        if (!tables.TryGetValue(tableId, out ITableStorage? storage) ||
            storage is not IRowTableStorage<TRow> typed)
        {
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this DatabaseDataSource.");
        }

        return typed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateScope()
    {
        if (_owner is not null && !_owner.IsAnyStateLockHeld)
        {
            throw new InvalidOperationException("ReadOnlySnapshot cannot be accessed outside its Read callback.");
        }
    }
}
