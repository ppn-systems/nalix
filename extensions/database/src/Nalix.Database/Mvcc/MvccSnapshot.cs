// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Mvcc;

/// <summary>
/// Lock-free point-in-time database snapshot backed by Copy-on-Write page pins,
/// allowing long-running analytics scans to run concurrently without blocking writers.
/// </summary>
public sealed class MvccSnapshot : IDisposable
{
    private readonly Dictionary<TableId, IMvccTableSnapshot> _tables;
    private int _disposed;

    internal MvccSnapshot(LogSequenceNumber lsn, IMvccTableSnapshot[] tables)
    {
        this.Lsn = lsn;
        _tables = new Dictionary<TableId, IMvccTableSnapshot>(tables.Length);
        for (int i = 0; i < tables.Length; i++)
        {
            _tables[tables[i].TableId] = tables[i];
        }
    }

    /// <summary>
    /// Gets the committed <see cref="LogSequenceNumber"/> captured by this snapshot.
    /// </summary>
    public LogSequenceNumber Lsn { get; }

    /// <summary>
    /// Gets the point-in-time row count for <typeparamref name="TRow"/>.
    /// </summary>
    /// <typeparam name="TRow">The table row struct type.</typeparam>
    /// <returns>The row count at <see cref="Lsn"/>.</returns>
    public int Count<TRow>()
        where TRow : struct, ITableRow<TRow>
        => this.GetTableSnapshot<TRow>().RowCount;

    /// <summary>
    /// Opens a zero-allocation forward cursor over <typeparamref name="TRow"/> at <see cref="Lsn"/>.
    /// </summary>
    /// <typeparam name="TRow">The table row struct type.</typeparam>
    /// <returns>An <see cref="MvccRowCursor{TRow}"/> iterating pinned CoW slabs.</returns>
    public MvccRowCursor<TRow> Scan<TRow>()
        where TRow : struct, ITableRow<TRow>
        => new(this.GetTableSnapshot<TRow>().Pins);

    /// <summary>
    /// Opens a zero-allocation fluent query over <typeparamref name="TRow"/> at <see cref="Lsn"/>.
    /// </summary>
    /// <typeparam name="TRow">The table row struct type.</typeparam>
    /// <returns>An <see cref="MvccTableQuery{TRow}"/>.</returns>
    public MvccTableQuery<TRow> Query<TRow>()
        where TRow : struct, ITableRow<TRow>
        => new(this.Scan<TRow>());

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (IMvccTableSnapshot table in _tables.Values)
        {
            table.Dispose();
        }

        _tables.Clear();
    }

    private MvccTableSnapshot<TRow> GetTableSnapshot<TRow>()
        where TRow : struct, ITableRow<TRow>
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_tables.TryGetValue(TRow.Schema.Id, out IMvccTableSnapshot? snap) ||
            snap is not MvccTableSnapshot<TRow> typed)
        {
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered in this MvccSnapshot.");
        }

        return typed;
    }
}
