// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Tables;
using Nalix.Database.Transactions;

namespace Nalix.Database;

/// <summary>
/// Represents an active, atomic single-writer database transaction.
/// </summary>
public sealed class DatabaseTransaction
{
    private readonly Dictionary<TableId, ITableContainer> _tables;
    private readonly UndoBuffer _undoBuffer;
    private readonly ChangeTracker _changeTracker;

    internal DatabaseTransaction(
        Dictionary<TableId, ITableContainer> tables,
        UndoBuffer undoBuffer,
        ChangeTracker changeTracker)
    {
        _tables = tables;
        _undoBuffer = undoBuffer;
        _changeTracker = changeTracker;
    }

    /// <summary>
    /// Gets a strongly typed <see cref="TableSet{TKey, TRow}"/> handle for the specified table type.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>A <see cref="TableSet{TKey, TRow}"/> bound to this transaction.</returns>
    public TableSet<TKey, TRow> Table<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        TableId tableId = TRow.Schema.Id;
        if (!_tables.TryGetValue(tableId, out ITableContainer? container) ||
            container is not TableContainer<TKey, TRow> typed)
        {
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this DatabaseDataSource.");
        }

        return new TableSet<TKey, TRow>(typed, _undoBuffer, _changeTracker);
    }
}
