// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Transactions;

namespace Nalix.Database;

/// <summary>
/// Represents an active, zero-allocation atomic single-writer database transaction.
/// </summary>
public readonly struct DatabaseTransaction : IEquatable<DatabaseTransaction>
{
    private readonly TableDirectory? _tables;
    private readonly UndoLog? _undoLog;
    private readonly ChangeLog? _changeLog;

    internal DatabaseTransaction(
        TableDirectory tables,
        UndoLog undoLog,
        ChangeLog changeLog)
    {
        _tables = tables;
        _undoLog = undoLog;
        _changeLog = changeLog;
    }

    /// <summary>
    /// Gets a strongly typed <see cref="TableSet{TKey, TRow}"/> handle for the specified table type.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>A <see cref="TableSet{TKey, TRow}"/> bound to this transaction.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TableSet<TKey, TRow> Table<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        TableDirectory tables = _tables ?? throw new InvalidOperationException("DatabaseTransaction is not initialized.");
        TableId tableId = TRow.Schema.Id;
        if (!tables.TryGetValue(tableId, out ITableStorage? storage) ||
            storage is not TableStorage<TKey, TRow> typed)
        {
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this DatabaseDataSource.");
        }

        return new TableSet<TKey, TRow>(typed, _undoLog!, _changeLog!);
    }

    /// <summary>
    /// Inserts <paramref name="row"/> into its table without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="row">The row to insert.</param>
    /// <returns>The inserted row (including any assigned auto-increment key).</returns>
    public TRow Insert<TRow>(TRow row)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().InsertRow(row, _undoLog!, _changeLog!);

    /// <summary>
    /// Updates <paramref name="row"/> in its table without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="row">The updated row value.</param>
    /// <returns><see langword="true"/> if the row existed and was updated; otherwise, <see langword="false"/>.</returns>
    public bool Update<TRow>(in TRow row)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().UpdateRow(in row, _undoLog!, _changeLog!);

    /// <summary>
    /// Inserts or updates <paramref name="row"/> in its table without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="row">The row value to upsert.</param>
    public void Upsert<TRow>(in TRow row)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().UpsertRow(in row, _undoLog!, _changeLog!);

    /// <summary>
    /// Deletes the row matching <paramref name="row"/>'s primary key without repeating <c>TKey</c>.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="row">A row carrying the primary key to delete.</param>
    /// <returns><see langword="true"/> if the row existed and was deleted; otherwise, <see langword="false"/>.</returns>
    public bool Delete<TRow>(in TRow row)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().DeleteRow(in row, _undoLog!, _changeLog!);

    internal void SeedIfAbsent<TRow>(in TRow row)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().SeedIfAbsent(in row, _undoLog!, _changeLog!);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IRowTableStorage<TRow> GetRowTyped<TRow>()
        where TRow : struct, ITableRow<TRow>
    {
        TableDirectory tables = _tables ?? throw new InvalidOperationException("DatabaseTransaction is not initialized.");
        TableId tableId = TRow.Schema.Id;
        if (!tables.TryGetValue(tableId, out ITableStorage? storage) ||
            storage is not IRowTableStorage<TRow> typed)
        {
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this DatabaseDataSource.");
        }

        return typed;
    }

    /// <inheritdoc/>
    public bool Equals(DatabaseTransaction other)
        => ReferenceEquals(_tables, other._tables)
        && ReferenceEquals(_undoLog, other._undoLog)
        && ReferenceEquals(_changeLog, other._changeLog);

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is DatabaseTransaction other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(_tables, _undoLog, _changeLog);

    /// <summary>
    /// Determines whether two <see cref="DatabaseTransaction"/> handles are equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if both handles reference the same transaction.</returns>
    public static bool operator ==(DatabaseTransaction left, DatabaseTransaction right)
        => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="DatabaseTransaction"/> handles are not equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if the handles differ.</returns>
    public static bool operator !=(DatabaseTransaction left, DatabaseTransaction right)
        => !left.Equals(right);
}
