// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Queries;

namespace Nalix.Database;

/// <summary>
/// Provides strongly typed, zero-allocation EF-style read queries against a registered table inside a <see cref="ReadOnlySnapshot"/>.
/// </summary>
/// <typeparam name="TKey">The primary key type.</typeparam>
/// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
public readonly struct ReadTableSet<TKey, TRow> : IEquatable<ReadTableSet<TKey, TRow>>
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
    where TRow : struct, IKeyedTableRow<TRow, TKey>
{
    private readonly TableStorage<TKey, TRow>? _storage;
    private readonly DatabaseDataSource? _owner;

    internal ReadTableSet(TableStorage<TKey, TRow> storage, DatabaseDataSource? owner = null)
    {
        _storage = storage;
        _owner = owner;
    }

    /// <summary>Gets the live row count currently in the table.</summary>
    public int Count => this.EnsureStorage().Count;

    /// <summary>Determines whether the table contains at least one row.</summary>
    public bool Any() => this.EnsureStorage().Count > 0;

    /// <summary>Determines whether a row with the specified primary key exists.</summary>
    public bool ContainsKey(TKey key) => this.EnsureStorage().ContainsKey(key);

    /// <summary>Attempts to find a row by its primary key.</summary>
    public bool TryFindByKey(TKey key, out TRow row)
        => this.EnsureStorage().TryFindByKey(key, out row);

    /// <summary>Returns the row matching <paramref name="key"/>, or <c>default</c> if not found.</summary>
    public TRow FindOrDefault(TKey key)
        => this.EnsureStorage().TryFindByKey(key, out TRow row) ? row : default;

    /// <summary>Attempts to find a row in <c>O(1)</c> using a source-generated typed unique index handle.</summary>
    public bool TryFindByUniqueIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, out TRow row)
        => this.EnsureStorage().TryFindByUniqueIndex(index, value, out row);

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

    /// <summary>Copies up to <paramref name="destination"/> length rows ordered by <paramref name="index"/>.</summary>
    public int QueryTop<TColumn>(TableIndexHandle<TRow, TColumn> index, Span<TRow> destination, bool descending = true)
        => this.EnsureStorage().QueryTop(index, destination, descending);

    /// <inheritdoc/>
    public bool Equals(ReadTableSet<TKey, TRow> other) => ReferenceEquals(_storage, other._storage);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is ReadTableSet<TKey, TRow> other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _storage?.GetHashCode() ?? 0;

    /// <summary>Determines whether two <see cref="ReadTableSet{TKey, TRow}"/> handles are equal.</summary>
    public static bool operator ==(ReadTableSet<TKey, TRow> left, ReadTableSet<TKey, TRow> right) => left.Equals(right);

    /// <summary>Determines whether two <see cref="ReadTableSet{TKey, TRow}"/> handles are not equal.</summary>
    public static bool operator !=(ReadTableSet<TKey, TRow> left, ReadTableSet<TKey, TRow> right) => !left.Equals(right);

    private TableStorage<TKey, TRow> EnsureStorage()
    {
        if (_owner is not null && !_owner.IsAnyStateLockHeld)
        {
            throw new InvalidOperationException("ReadTableSet cannot be accessed outside its ReadOnlySnapshot callback.");
        }

        return _storage ?? throw new InvalidOperationException("ReadTableSet is not initialized.");
    }
}
