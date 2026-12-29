// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Hosting.Partitions;

namespace Nalix.Database.Hosting.Execution;

/// <summary>
/// Provides connection and partition access for out-of-transaction <c>[Procedure]</c> handlers.
/// </summary>
public readonly struct ProcedureContext : IEquatable<ProcedureContext>
{
    private readonly PartitionWorker? _partition;

    /// <summary>
    /// Gets the calling network connection.
    /// </summary>
    public IConnection Connection { get; }

    /// <summary>
    /// Gets the cancellation token for the current request.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    internal ProcedureContext(
        IConnection connection,
        PartitionWorker partition,
        CancellationToken cancellationToken)
    {
        this.Connection = connection;
        _partition = partition;
        this.CancellationToken = cancellationToken;
    }

    /// <summary>
    /// Enqueues an atomic write transaction onto the partition worker after external I/O completes.
    /// </summary>
    /// <param name="command">The transactional command callback.</param>
    /// <param name="cancellationToken">Token to cancel waiting for the transaction result.</param>
    /// <returns>The committed <see cref="LogSequenceNumber"/> and binary result payload.</returns>
    public ValueTask<(LogSequenceNumber Lsn, ReadOnlyMemory<byte> Result)> ExecuteTransactionAsync(
        Func<DatabaseTransaction, ReadOnlyMemory<byte>> command,
        CancellationToken cancellationToken = default)
    {
        PartitionWorker partition = _partition ?? throw new InvalidOperationException("ProcedureContext is not initialized.");
        return partition.ExecuteTransactionAsync(command, cancellationToken);
    }

    /// <summary>
    /// Executes a read-only point-in-time query against the partition's data source.
    /// </summary>
    /// <typeparam name="TResult">The result type produced by <paramref name="reader"/>.</typeparam>
    /// <param name="reader">The read callback.</param>
    /// <returns>The value returned by <paramref name="reader"/>.</returns>
    public TResult Read<TResult>(Func<ReadOnlySnapshot, TResult> reader)
    {
        PartitionWorker partition = _partition ?? throw new InvalidOperationException("ProcedureContext is not initialized.");
        return partition.Read(reader);
    }

    /// <inheritdoc/>
    public bool Equals(ProcedureContext other)
        => ReferenceEquals(this.Connection, other.Connection)
        && ReferenceEquals(_partition, other._partition)
        && this.CancellationToken.Equals(other.CancellationToken);

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is ProcedureContext other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(this.Connection, _partition, this.CancellationToken);

    /// <summary>
    /// Determines whether two <see cref="ProcedureContext"/> values are equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if both contexts reference the same connection, partition, and cancellation token.</returns>
    public static bool operator ==(ProcedureContext left, ProcedureContext right)
        => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="ProcedureContext"/> values are not equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if the contexts differ.</returns>
    public static bool operator !=(ProcedureContext left, ProcedureContext right)
        => !left.Equals(right);
}
