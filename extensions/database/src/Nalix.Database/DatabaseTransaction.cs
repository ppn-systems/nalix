// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nalix.Codec.Serialization;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Transactions;
using Nalix.Database.Scheduling;

namespace Nalix.Database;

/// <summary>
/// Represents an active, zero-allocation atomic single-writer database transaction.
/// </summary>
public readonly struct DatabaseTransaction : IEquatable<DatabaseTransaction>
{
    private readonly TableDirectory? _tables;
    private readonly UndoLog? _undoLog;
    private readonly ChangeLog? _changeLog;
    private readonly TimeProvider? _timeProvider;
    private readonly DatabaseDataSource? _owner;
    private readonly ulong _txToken;

    internal DatabaseTransaction(
        TableDirectory tables,
        UndoLog undoLog,
        ChangeLog changeLog,
        TimeProvider timeProvider,
        DatabaseDataSource? owner = null,
        ulong txToken = 0UL)
    {
        _tables = tables;
        _undoLog = undoLog;
        _changeLog = changeLog;
        _timeProvider = timeProvider;
        _owner = owner;
        _txToken = txToken;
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
        this.ValidateScope();
        TableDirectory tables = _tables ?? throw new InvalidOperationException("DatabaseTransaction is not initialized.");
        TableId tableId = TRow.Schema.Id;
        if (!tables.TryGetValue(tableId, out ITableStorage? storage) ||
            storage is not TableStorage<TKey, TRow> typed)
        {
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this DatabaseDataSource.");
        }

        return new TableSet<TKey, TRow>(typed, _undoLog!, _changeLog!, _owner, _txToken);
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

    /// <summary>
    /// Enqueues a durable one-shot scheduled job inside this atomic transaction.
    /// </summary>
    /// <param name="jobType">The registered job handler name.</param>
    /// <param name="runAt">The scheduled UTC execution timestamp.</param>
    /// <param name="payload">Optional binary payload bytes.</param>
    /// <param name="maxRetries">Maximum consecutive retry attempts on failure.</param>
    /// <returns>The assigned job identifier.</returns>
    public ulong ScheduleOnce(
        string jobType,
        DateTimeOffset runAt,
        ReadOnlySpan<byte> payload = default,
        int maxRetries = 3)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);

        ScheduledJobRow inserted = this.Table<ulong, ScheduledJobRow>().Insert(new ScheduledJobRow
        {
            NextRunAtUnixMs = runAt.ToUnixTimeMilliseconds(),
            IntervalMs = 0L,
            JobType = jobType,
            Payload = payload.IsEmpty ? [] : payload.ToArray(),
            MaxRetries = maxRetries,
            RetryCount = 0
        });
        return inserted.Id;
    }

    /// <summary>
    /// Enqueues a durable one-shot scheduled job with a typed <see cref="LiteSerializer"/> payload inside this transaction.
    /// </summary>
    /// <typeparam name="TPayload">The payload type.</typeparam>
    /// <param name="jobType">The registered job handler name.</param>
    /// <param name="delay">Delay from current transaction time before execution.</param>
    /// <param name="payload">The typed payload.</param>
    /// <param name="maxRetries">Maximum consecutive retry attempts on failure.</param>
    /// <returns>The assigned job identifier.</returns>
    public ulong ScheduleOnce<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TPayload>(
        string jobType,
        TimeSpan delay,
        in TPayload payload,
        int maxRetries = 3)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        DateTimeOffset runAt = (_timeProvider ?? TimeProvider.System).GetUtcNow().Add(delay);
        byte[] bytes = LiteSerializer.Serialize(in payload);
        return this.ScheduleOnce(jobType, runAt, bytes, maxRetries);
    }

    /// <summary>
    /// Enqueues a durable recurring scheduled job inside this atomic transaction.
    /// </summary>
    /// <param name="jobType">The registered job handler name.</param>
    /// <param name="interval">The recurrence interval.</param>
    /// <param name="payload">Optional binary payload bytes.</param>
    /// <param name="initialDelay">Optional delay before first run (defaults to <paramref name="interval"/>).</param>
    /// <param name="maxRetries">Maximum consecutive retry attempts per occurrence.</param>
    /// <returns>The assigned job identifier.</returns>
    public ulong ScheduleRecurring(
        string jobType,
        TimeSpan interval,
        ReadOnlySpan<byte> payload = default,
        TimeSpan? initialDelay = null,
        int maxRetries = 3)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        if (initialDelay.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(initialDelay.Value, TimeSpan.Zero);
        }

        DateTimeOffset firstRun = (_timeProvider ?? TimeProvider.System).GetUtcNow().Add(initialDelay ?? interval);
        ScheduledJobRow inserted = this.Table<ulong, ScheduledJobRow>().Insert(new ScheduledJobRow
        {
            NextRunAtUnixMs = firstRun.ToUnixTimeMilliseconds(),
            IntervalMs = Math.Max(1L, (long)interval.TotalMilliseconds),
            JobType = jobType,
            Payload = payload.IsEmpty ? [] : payload.ToArray(),
            MaxRetries = maxRetries,
            RetryCount = 0
        });
        return inserted.Id;
    }

    /// <summary>
    /// Cancels and deletes a persisted scheduled job inside this transaction.
    /// </summary>
    /// <param name="jobId">The job identifier.</param>
    /// <returns><see langword="true"/> if found and deleted; otherwise, <see langword="false"/>.</returns>
    public bool CancelScheduledJob(ulong jobId)
        => this.Table<ulong, ScheduledJobRow>().Delete(jobId);

    internal void SeedIfAbsent<TRow>(in TRow row)
        where TRow : struct, ITableRow<TRow>
        => this.GetRowTyped<TRow>().SeedIfAbsent(in row, _undoLog!, _changeLog!);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IRowTableStorage<TRow> GetRowTyped<TRow>()
        where TRow : struct, ITableRow<TRow>
    {
        this.ValidateScope();
        TableDirectory tables = _tables ?? throw new InvalidOperationException("DatabaseTransaction is not initialized.");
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
        if (_owner is not null && (!_owner.IsWriteLockHeld || _owner.ActiveTxToken != _txToken))
        {
            throw new InvalidOperationException("DatabaseTransaction cannot be accessed outside its active transaction callback.");
        }

        _undoLog?.ThrowIfFailed();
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
