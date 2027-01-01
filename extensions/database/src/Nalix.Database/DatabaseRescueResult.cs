// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database;

/// <summary>
/// The outcome of <see cref="DatabaseDataSourceBuilder.OpenRescue()"/>: a read-only view of everything that was still
/// readable in a damaged store, and a report of what was lost. Disposing never writes to the store.
/// </summary>
public sealed class DatabaseRescueResult : IDisposable
{
    internal DatabaseRescueResult(DatabaseDataSource dataSource, DatabaseRescueReport report)
    {
        this.DataSource = dataSource;
        this.Report = report;
    }

    /// <summary>
    /// Gets the read-only data source holding the recovered rows. Use <see cref="DatabaseDataSource.Read(Action{ReadOnlySnapshot})"/>
    /// to copy them into a new store; every write, snapshot or checkpoint operation throws.
    /// </summary>
    public DatabaseDataSource DataSource { get; }

    /// <summary>
    /// Gets the report describing what was used and what was lost.
    /// </summary>
    public DatabaseRescueReport Report { get; }

    /// <inheritdoc/>
    public void Dispose() => this.DataSource.Dispose();
}