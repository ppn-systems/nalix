// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nalix.Codec.Serialization;
using Nalix.Database.Concurrency;
using Nalix.Database.Internal.Collections;

namespace Nalix.Database.Scheduling;

/// <summary>
/// Durable database-backed job scheduler persisting one-shot and recurring jobs in <see cref="ScheduledJobRow"/>
/// with automatic retry backoff and optional <c>ITaskManager</c> partition execution.
/// </summary>
public sealed class DatabaseScheduler
{
    private readonly DatabaseDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, ScheduledJobHandler> _handlers = new(StringComparer.Ordinal);

    internal DatabaseScheduler(DatabaseDataSource dataSource, TimeProvider timeProvider)
    {
        _dataSource = dataSource;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Gets the number of scheduled jobs currently persisted in <see cref="ScheduledJobRow"/>.
    /// </summary>
    public int PendingCount
        => _dataSource.Read(static snap => snap.Count<ulong, ScheduledJobRow>());

    /// <summary>
    /// Registers a handler callback for <paramref name="jobType"/>.
    /// </summary>
    /// <param name="jobType">The logical job type name.</param>
    /// <param name="handler">The handler callback.</param>
    [OverloadResolutionPriority(1)]
    public void RegisterHandler(string jobType, ScheduledJobHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentNullException.ThrowIfNull(handler);
        _handlers[jobType] = handler;
    }

    /// <summary>
    /// Registers a strongly typed handler decoding payloads serialized via <see cref="LiteSerializer"/>.
    /// </summary>
    /// <typeparam name="TPayload">The payload type.</typeparam>
    /// <param name="jobType">The logical job type name.</param>
    /// <param name="handler">The strongly typed handler callback.</param>
    public void RegisterHandler<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TPayload>(
        string jobType,
        Action<DatabaseTransaction, TPayload> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentNullException.ThrowIfNull(handler);

        _handlers[jobType] = (tx, job) =>
        {
            if (typeof(TPayload) == typeof(ScheduledJobRow))
            {
                handler(tx, Unsafe.As<ScheduledJobRow, TPayload>(ref job));
                return;
            }

            TPayload? payload = LiteSerializer.Deserialize<TPayload>(job.Payload, out _);
            if (!typeof(TPayload).IsValueType && payload is null)
            {
                throw new InvalidOperationException(
                    $"Failed to deserialize scheduled job payload of type '{typeof(TPayload).FullName}' for job '{job.JobType}' (Id={job.Id}).");
            }

            handler(tx, payload!);
        };
    }

    /// <summary>
    /// Unregisters the handler for <paramref name="jobType"/>.
    /// </summary>
    /// <param name="jobType">The logical job type name.</param>
    /// <returns><see langword="true"/> if removed; otherwise, <see langword="false"/>.</returns>
    public bool UnregisterHandler(string jobType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        return _handlers.TryRemove(jobType, out _);
    }

    /// <summary>
    /// Attempts to retrieve a persisted job by <paramref name="jobId"/>.
    /// </summary>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="job">Receives the job row if found.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryGetJob(ulong jobId, out ScheduledJobRow job)
    {
        (bool found, ScheduledJobRow row) = _dataSource.Read(jobId, static (snap, id) =>
        {
            bool ok = snap.TryFindByKey<ulong, ScheduledJobRow>(id, out ScheduledJobRow r);
            return (ok, r);
        });

        job = row;
        return found;
    }

    /// <summary>
    /// Schedules a durable one-shot job to run at <paramref name="runAt"/>.
    /// </summary>
    /// <param name="jobType">The logical job type name.</param>
    /// <param name="runAt">The scheduled execution time.</param>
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

        byte[] copy = payload.IsEmpty ? [] : payload.ToArray();
        long runAtMs = runAt.ToUnixTimeMilliseconds();
        return _dataSource.ExecuteTransaction(
            (jobType, runAtMs, copy, maxRetries),
            static (tx, s) => tx.ScheduleOnce(s.jobType, DateTimeOffset.FromUnixTimeMilliseconds(s.runAtMs), s.copy, s.maxRetries),
            out _);
    }

    /// <summary>
    /// Schedules a durable one-shot job after <paramref name="delay"/>.
    /// </summary>
    /// <param name="jobType">The logical job type name.</param>
    /// <param name="delay">Delay before execution.</param>
    /// <param name="payload">Optional binary payload bytes.</param>
    /// <param name="maxRetries">Maximum consecutive retry attempts on failure.</param>
    /// <returns>The assigned job identifier.</returns>
    public ulong ScheduleOnce(
        string jobType,
        TimeSpan delay,
        ReadOnlySpan<byte> payload = default,
        int maxRetries = 3)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return this.ScheduleOnce(jobType, _timeProvider.GetUtcNow().Add(delay), payload, maxRetries);
    }

    /// <summary>
    /// Schedules a durable one-shot job with a typed <see cref="LiteSerializer"/> payload.
    /// </summary>
    /// <typeparam name="TPayload">The payload type.</typeparam>
    /// <param name="jobType">The logical job type name.</param>
    /// <param name="delay">Delay before execution.</param>
    /// <param name="payload">The typed payload.</param>
    /// <param name="maxRetries">Maximum consecutive retry attempts on failure.</param>
    /// <returns>The assigned job identifier.</returns>
    public ulong ScheduleOnce<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TPayload>(
        string jobType,
        TimeSpan delay,
        in TPayload payload,
        int maxRetries = 3)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);

        byte[] bytes = LiteSerializer.Serialize(in payload);
        return this.ScheduleOnce(jobType, _timeProvider.GetUtcNow().Add(delay), bytes, maxRetries);
    }

    /// <summary>
    /// Schedules a durable recurring job executing every <paramref name="interval"/>.
    /// </summary>
    /// <param name="jobType">The logical job type name.</param>
    /// <param name="interval">The recurrence interval.</param>
    /// <param name="payload">Optional binary payload bytes.</param>
    /// <param name="initialDelay">Optional delay before the first execution (defaults to <paramref name="interval"/>).</param>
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

        byte[] copy = payload.IsEmpty ? [] : payload.ToArray();
        return _dataSource.ExecuteTransaction(
            (jobType, interval, copy, initialDelay, maxRetries),
            static (tx, s) => tx.ScheduleRecurring(s.jobType, s.interval, s.copy, s.initialDelay, s.maxRetries),
            out _);
    }

    /// <summary>
    /// Schedules a durable recurring job with a typed <see cref="LiteSerializer"/> payload.
    /// </summary>
    /// <typeparam name="TPayload">The payload type.</typeparam>
    /// <param name="jobType">The logical job type name.</param>
    /// <param name="interval">The recurrence interval.</param>
    /// <param name="payload">The typed payload.</param>
    /// <param name="initialDelay">Optional delay before the first execution.</param>
    /// <param name="maxRetries">Maximum consecutive retry attempts per occurrence.</param>
    /// <returns>The assigned job identifier.</returns>
    public ulong ScheduleRecurring<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TPayload>(
        string jobType,
        TimeSpan interval,
        in TPayload payload,
        TimeSpan? initialDelay = null,
        int maxRetries = 3)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);

        byte[] bytes = LiteSerializer.Serialize(in payload);
        return this.ScheduleRecurring(jobType, interval, bytes, initialDelay, maxRetries);
    }

    /// <summary>
    /// Cancels and deletes a persisted job by <paramref name="jobId"/>.
    /// </summary>
    /// <param name="jobId">The job identifier.</param>
    /// <returns><see langword="true"/> if found and deleted; otherwise, <see langword="false"/>.</returns>
    public bool Cancel(ulong jobId)
        => _dataSource.ExecuteTransaction(jobId, static (tx, id) => tx.CancelScheduledJob(id), out _);

    /// <summary>
    /// Executes up to <paramref name="maxJobs"/> due jobs synchronously against the underlying <see cref="DatabaseDataSource"/>.
    /// </summary>
    /// <param name="maxJobs">Maximum number of due jobs to dispatch in this pass.</param>
    /// <returns>The number of jobs dispatched (including failed jobs handled with retry/backoff).</returns>
    public int DispatchDueJobs(int maxJobs = 64)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxJobs, 1);

        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        PooledValueBuffer<ScheduledJobRow> due = this.CollectDueJobs(nowMs, maxJobs);
        try
        {
            int dispatched = 0;
            for (int i = 0; i < due.Count; i++)
            {
                ScheduledJobRow job = due.Span[i];
                if (_handlers.TryGetValue(job.JobType, out ScheduledJobHandler? handler))
                {
                    this.ExecuteSingleDueJob(job.Id, handler, nowMs);
                    dispatched++;
                }
            }

            return dispatched;
        }
        finally
        {
            due.Dispose();
        }
    }

    /// <summary>
    /// Executes up to <paramref name="maxJobs"/> due jobs serialized through <paramref name="partition"/>.
    /// </summary>
    /// <param name="partition">The target <see cref="DatabasePartition"/>.</param>
    /// <param name="maxJobs">Maximum number of due jobs to dispatch in this pass.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The number of jobs dispatched.</returns>
    public async ValueTask<int> DispatchDueJobsAsync(
        DatabasePartition partition,
        int maxJobs = 64,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxJobs, 1);
        cancellationToken.ThrowIfCancellationRequested();

        long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        PooledValueBuffer<ScheduledJobRow> due = this.CollectDueJobs(nowMs, maxJobs);
        int count = due.Count;
        if (count == 0)
        {
            due.Dispose();
            return 0;
        }

        ulong[] jobIds = new ulong[count];
        string[] jobTypes = new string[count];
        try
        {
            for (int i = 0; i < count; i++)
            {
                jobIds[i] = due.Span[i].Id;
                jobTypes[i] = due.Span[i].JobType;
            }
        }
        finally
        {
            due.Dispose();
        }

        int dispatched = 0;
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_handlers.TryGetValue(jobTypes[i], out ScheduledJobHandler? handler))
            {
                continue;
            }

            await this.ExecuteSingleDueJobAsync(partition, jobIds[i], handler, nowMs, cancellationToken).ConfigureAwait(false);
            dispatched++;
        }

        return dispatched;
    }

    private PooledValueBuffer<ScheduledJobRow> CollectDueJobs(long nowMs, int maxJobs)
        => _dataSource.Read((nowMs, maxJobs, _handlers), static (snap, s) =>
        {
            PooledValueBuffer<ScheduledJobRow> list = new(0);
            foreach (ScheduledJobRow row in snap.QueryRange<ulong, ScheduledJobRow, long>(
                ScheduledJobRow.IndexByNextRunAtUnixMs,
                long.MinValue,
                s.nowMs,
                includeMin: true,
                includeMax: true))
            {
                if (!string.IsNullOrEmpty(row.JobType) && s._handlers.ContainsKey(row.JobType))
                {
                    list.Add(in row);
                    if (list.Count >= s.maxJobs)
                    {
                        break;
                    }
                }
            }

            return list;
        });

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Failed scheduled jobs roll back user writes and record retry backoff.")]
    private void ExecuteSingleDueJob(ulong jobId, ScheduledJobHandler handler, long nowMs)
    {
        try
        {
            _ = _dataSource.ExecuteTransaction((jobId, handler, nowMs), static (tx, s) =>
                RunDueJobTransaction(tx, s.jobId, s.handler, s.nowMs));
        }
        catch
        {
            _ = _dataSource.ExecuteTransaction((jobId, nowMs), static (tx, s) =>
                RecordJobFailure(tx, s.jobId, s.nowMs));
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Failed scheduled jobs roll back user writes and record retry backoff.")]
    private async ValueTask ExecuteSingleDueJobAsync(
        DatabasePartition partition,
        ulong jobId,
        ScheduledJobHandler handler,
        long nowMs,
        CancellationToken ct)
    {
        try
        {
            _ = await partition.ExecuteAsync(
                (jobId, handler, nowMs),
                static (tx, s) => RunDueJobTransaction(tx, s.jobId, s.handler, s.nowMs),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            try
            {
                _ = await partition.ExecuteAsync(
                    (jobId, nowMs),
                    static (tx, s) => RecordJobFailure(tx, s.jobId, s.nowMs),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception failureEx) when (failureEx is ObjectDisposedException or OperationCanceledException)
            {
                // Partition or data source is shutting down.
            }
        }
    }

    private static void RunDueJobTransaction(
        DatabaseTransaction tx,
        ulong jobId,
        ScheduledJobHandler handler,
        long nowMs)
    {
        TableSet<ulong, ScheduledJobRow> table = tx.Table<ulong, ScheduledJobRow>();
        if (!table.TryFindByKey(jobId, out ScheduledJobRow current) || current.NextRunAtUnixMs > nowMs)
        {
            return;
        }

        long previousNextRunAt = current.NextRunAtUnixMs;
        handler(tx, current);

        if (!table.TryFindByKey(jobId, out ScheduledJobRow updated))
        {
            return;
        }

        if (updated.NextRunAtUnixMs != previousNextRunAt)
        {
            updated.RetryCount = 0;
            _ = table.Update(in updated);
        }
        else if (updated.IntervalMs <= 0L)
        {
            _ = table.Delete(jobId);
        }
        else
        {
            long baseNext = Math.Max(nowMs, updated.NextRunAtUnixMs);
            updated.NextRunAtUnixMs = SaturatingAdd(baseNext, updated.IntervalMs);
            updated.RetryCount = 0;
            _ = table.Update(in updated);
        }
    }

    private static void RecordJobFailure(DatabaseTransaction tx, ulong jobId, long nowMs)
    {
        TableSet<ulong, ScheduledJobRow> table = tx.Table<ulong, ScheduledJobRow>();
        if (!table.TryFindByKey(jobId, out ScheduledJobRow current))
        {
            return;
        }

        if (current.RetryCount < int.MaxValue)
        {
            current.RetryCount++;
        }

        if (current.RetryCount <= current.MaxRetries)
        {
            int shift = Math.Clamp(current.RetryCount - 1, 0, 8);
            long backoffMs = Math.Min(60_000L, 250L << shift);
            current.NextRunAtUnixMs = SaturatingAdd(nowMs, backoffMs);
            _ = table.Update(in current);
        }
        else if (current.IntervalMs > 0L)
        {
            current.RetryCount = 0;
            current.NextRunAtUnixMs = SaturatingAdd(nowMs, current.IntervalMs);
            _ = table.Update(in current);
        }
        else
        {
            _ = table.Delete(jobId);
        }
    }

    private static long SaturatingAdd(long a, long b)
    {
        if (b > 0L && a > long.MaxValue - b)
        {
            return long.MaxValue;
        }

        if (b < 0L && a < long.MinValue - b)
        {
            return long.MinValue;
        }

        return a + b;
    }
}
