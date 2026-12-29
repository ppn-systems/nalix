// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Options;

namespace Nalix.Database;

/// <summary>
/// Represents a configured, thread-safe in-memory database engine instance managing pages, indexes,
/// transactions, and Write-Ahead Log (WAL) durability.
/// </summary>
public sealed class DatabaseDataSource : IDisposable, IAsyncDisposable
{
    private int _disposed;

    /// <summary>
    /// Gets the validated configuration options for this data source.
    /// </summary>
    public DatabaseOptions Options { get; }

    /// <summary>
    /// Gets a value indicating whether this data source has been disposed.
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal DatabaseDataSource(DatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.Options = options;
    }

    /// <inheritdoc/>
    public void Dispose() => _ = Interlocked.Exchange(ref _disposed, 1);

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        this.Dispose();
        return ValueTask.CompletedTask;
    }
}
