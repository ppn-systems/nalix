// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Concurrency;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database;

/// <summary>
/// Entity Framework-style table property facade exposed on a <see cref="DatabaseContext"/> subclass
/// for direct single-table reads and atomic writes.
/// </summary>
/// <typeparam name="TKey">The primary key type.</typeparam>
/// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
public readonly struct DatabaseTable<TKey, TRow> : IEquatable<DatabaseTable<TKey, TRow>>
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
    where TRow : struct, IKeyedTableRow<TRow, TKey>
{
    private readonly DatabaseContext? _context;
    private readonly DatabaseDataSource? _dataSource;
    private readonly DatabasePartition? _partition;
    private readonly TableStorage<TKey, TRow>? _storage;

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseTable{TKey, TRow}"/> struct.
    /// </summary>
    /// <param name="dataSource">The backing database data source.</param>
    /// <param name="partition">The optional partition serializer for asynchronous writes.</param>
    public DatabaseTable(DatabaseDataSource dataSource, DatabasePartition? partition = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _context = null;
        _dataSource = dataSource;
        _partition = partition;
        _storage = dataSource.TryResolveTableStorage<TKey, TRow>();
    }

    internal DatabaseTable(DatabaseContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _dataSource = context.DataSource;
        _partition = null;
        _storage = context.DataSource.TryResolveTableStorage<TKey, TRow>();
    }

    /// <summary>Gets a value indicating whether this table handle is bound to a <see cref="DatabaseDataSource"/>.</summary>
    public bool IsInitialized => _dataSource is not null;

    /// <summary>Gets the number of live rows currently in this table.</summary>
    public int Count
        => _storage is not null
            ? this.EnsureDataSource().Read(_storage, static (_, st) => st.Count)
            : this.EnsureDataSource().Read(static snap => snap.Count<TKey, TRow>());

    /// <summary>Determines whether the table contains at least one row.</summary>
    public bool Any() => this.Count > 0;

    /// <summary>Determines whether a row with the specified primary key exists.</summary>
    public bool ContainsKey(TKey key)
        => _storage is not null
            ? this.EnsureDataSource().Read((_storage, key), static (_, state) => state._storage.ContainsKey(state.key))
            : this.EnsureDataSource().Read(key, static (snap, k) => snap.Table<TKey, TRow>().ContainsKey(k));

    /// <summary>Attempts to find a row by its primary key.</summary>
    public bool TryFind(TKey key, out TRow row)
    {
        if (_storage is not null)
        {
            (bool foundCached, TRow cachedVal) = this.EnsureDataSource().Read((_storage, key), static (_, state) =>
            {
                bool ok = state._storage.TryFindByKey(state.key, out TRow r);
                return (ok, r);
            });

            row = cachedVal;
            return foundCached;
        }

        (bool found, TRow value) = this.EnsureDataSource().Read(key, static (snap, k) =>
        {
            bool ok = snap.TryFindByKey<TKey, TRow>(k, out TRow r);
            return (ok, r);
        });

        row = value;
        return found;
    }

    /// <summary>Returns the row matching <paramref name="key"/>, or <c>default</c> if not found.</summary>
    public TRow FindOrDefault(TKey key)
        => this.EnsureDataSource().Read(key, static (snap, k) => snap.Table<TKey, TRow>().FindOrDefault(k));

    /// <summary>Attempts to find a row in <c>O(1)</c> using a source-generated typed unique index handle.</summary>
    public bool TryFindByIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, out TRow row)
    {
        (bool found, TRow value) result = this.EnsureDataSource().Read((index, value), static (snap, state) =>
        {
            bool ok = snap.TryFindByUniqueIndex<TKey, TRow, TColumn>(state.index, state.value, out TRow r);
            return (ok, r);
        });

        row = result.value;
        return result.found;
    }

    /// <summary>Inserts a new row in an atomic transaction.</summary>
    public TRow Add(TRow row)
        => this.EnsureDataSource().ExecuteTransaction(row, static (tx, r) => tx.Table<TKey, TRow>().Insert(r), out _);

    /// <summary>Updates an existing row in an atomic transaction.</summary>
    public bool Update(in TRow row)
        => this.EnsureDataSource().ExecuteTransaction(row, static (tx, r) => tx.Table<TKey, TRow>().Update(in r), out _);

    /// <summary>Inserts or updates a row in an atomic transaction.</summary>
    public LogSequenceNumber Upsert(in TRow row)
        => this.EnsureDataSource().ExecuteTransaction(row, static (tx, r) => tx.Table<TKey, TRow>().Upsert(in r));

    /// <summary>Deletes a row by its primary key in an atomic transaction.</summary>
    public bool Remove(TKey key)
        => this.EnsureDataSource().ExecuteTransaction(key, static (tx, k) => tx.Table<TKey, TRow>().Delete(k), out _);

    /// <summary>Inserts a new row asynchronously through the attached <see cref="DatabasePartition"/> when available.</summary>
    public async ValueTask<TRow> AddAsync(TRow row, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = this.EnsureDataSource();
        if (this.CurrentPartition is { } partition)
        {
            (_, TRow inserted) = await partition.ExecuteAsync(
                row,
                static (tx, r) => tx.Table<TKey, TRow>().Insert(r),
                cancellationToken).ConfigureAwait(false);
            return inserted;
        }

        return this.Add(row);
    }

    /// <summary>Updates an existing row asynchronously through the attached <see cref="DatabasePartition"/> when available.</summary>
    public async ValueTask<bool> UpdateAsync(TRow row, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = this.EnsureDataSource();
        if (this.CurrentPartition is { } partition)
        {
            (_, bool updated) = await partition.ExecuteAsync(
                row,
                static (tx, r) => tx.Table<TKey, TRow>().Update(in r),
                cancellationToken).ConfigureAwait(false);
            return updated;
        }

        return this.Update(in row);
    }

    /// <summary>Inserts or updates a row asynchronously through the attached <see cref="DatabasePartition"/> when available.</summary>
    public ValueTask<LogSequenceNumber> UpsertAsync(TRow row, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = this.EnsureDataSource();
        return this.CurrentPartition is { } partition
            ? partition.ExecuteAsync(row, static (tx, r) => tx.Table<TKey, TRow>().Upsert(in r), cancellationToken)
            : ValueTask.FromResult(this.Upsert(in row));
    }

    /// <summary>Deletes a row by its primary key asynchronously through the attached <see cref="DatabasePartition"/> when available.</summary>
    public async ValueTask<bool> RemoveAsync(TKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = this.EnsureDataSource();
        if (this.CurrentPartition is { } partition)
        {
            (_, bool deleted) = await partition.ExecuteAsync(
                key,
                static (tx, k) => tx.Table<TKey, TRow>().Delete(k),
                cancellationToken).ConfigureAwait(false);
            return deleted;
        }

        return this.Remove(key);
    }

    /// <inheritdoc/>
    public bool Equals(DatabaseTable<TKey, TRow> other)
        => ReferenceEquals(_context, other._context)
        && ReferenceEquals(_dataSource, other._dataSource)
        && ReferenceEquals(_partition, other._partition);

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is DatabaseTable<TKey, TRow> other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(_context, _dataSource, _partition);

    /// <summary>Determines whether two <see cref="DatabaseTable{TKey, TRow}"/> handles are equal.</summary>
    public static bool operator ==(DatabaseTable<TKey, TRow> left, DatabaseTable<TKey, TRow> right)
        => left.Equals(right);

    /// <summary>Determines whether two <see cref="DatabaseTable{TKey, TRow}"/> handles are not equal.</summary>
    public static bool operator !=(DatabaseTable<TKey, TRow> left, DatabaseTable<TKey, TRow> right)
        => !left.Equals(right);

    private DatabasePartition? CurrentPartition
        => _context is not null ? _context.Partition : _partition;

    private DatabaseDataSource EnsureDataSource()
    {
        _context?.ThrowIfDisposed();
        return _dataSource ?? throw new InvalidOperationException("DatabaseTable is not initialized.");
    }
}
