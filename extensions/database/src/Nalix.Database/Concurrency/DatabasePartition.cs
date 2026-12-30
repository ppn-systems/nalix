// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Nalix.Abstractions;
using Nalix.Abstractions.Concurrency;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Mvcc;
using Nalix.Database.Options;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Pools;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Concurrency;

/// <summary>
/// Single-writer bounded partition managed by Nalix's <see cref="ITaskManager"/>,
/// serializing write transactions without lock contention and driving optional recurring WAL flush and checkpoint jobs.
/// </summary>
public sealed partial class DatabasePartition : IReportable, IAsyncDisposable, IDisposable
{
    private static int s_nextInstanceId;

    private readonly int _instanceId;
    private readonly DatabaseDataSource _dataSource;
    private readonly ITaskManager _taskManager;
    private readonly ObjectPool _workPool = new();
    private readonly Channel<IPartitionWorkNode> _channel;
    private readonly IWorkerHandle _workerHandle;
    private readonly IRecurringHandle? _walFlushHandle;
    private readonly IRecurringHandle? _checkpointHandle;
    private readonly IRecurringHandle? _schedulerHandle;
    private readonly TaskCompletionSource _workerExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _workerState;
    private int _disposed;

    /// <summary>
    /// Gets the underlying <see cref="ITaskManager"/> worker handle running this partition loop.
    /// </summary>
    public IWorkerHandle WorkerHandle => _workerHandle;

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabasePartition"/> class.
    /// </summary>
    /// <param name="dataSource">The underlying database data source.</param>
    /// <param name="taskManager">
    /// Optional <see cref="ITaskManager"/> coordinating the partition worker and recurring jobs.
    /// Defaults to <c>InstanceManager.Instance.GetOrCreateInstance&lt;TaskManager&gt;()</c>.
    /// </param>
    public DatabasePartition(DatabaseDataSource dataSource, ITaskManager? taskManager = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        _instanceId = Interlocked.Increment(ref s_nextInstanceId);
        _dataSource = dataSource;
        _taskManager = taskManager ?? InstanceManager.Instance.GetOrCreateInstance<TaskManager>();

        _channel = Channel.CreateBounded<IPartitionWorkNode>(new BoundedChannelOptions(dataSource.Options.PartitionQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _workerHandle = _taskManager.ScheduleWorker(
            name: string.Format(CultureInfo.InvariantCulture, "db.partition.{0:X8}", _instanceId),
            group: "db/partition",
            work: this.RunLoopAsync,
            options: new WorkerOptions
            {
                Tag = TaskNaming.Tags.Worker,
                RetainFor = TimeSpan.Zero
            });

        if (dataSource.Options.SyncMode == WalSyncMode.Buffered && dataSource.Options.WalFlushIntervalMs > 0)
        {
            _walFlushHandle = _taskManager.ScheduleRecurring(
                name: string.Format(CultureInfo.InvariantCulture, "db.wal.flush.{0:X8}", _instanceId),
                interval: TimeSpan.FromMilliseconds(dataSource.Options.WalFlushIntervalMs),
                work: ct =>
                {
                    _dataSource.FlushWal();
                    return ValueTask.CompletedTask;
                },
                options: new RecurringOptions
                {
                    NonReentrant = true,
                    Tag = TaskNaming.Tags.Sync
                });
        }

        if (dataSource.Options.AutoCheckpointIntervalSeconds > 0)
        {
            _checkpointHandle = _taskManager.ScheduleRecurring(
                name: string.Format(CultureInfo.InvariantCulture, "db.checkpoint.{0:X8}", _instanceId),
                interval: TimeSpan.FromSeconds(dataSource.Options.AutoCheckpointIntervalSeconds),
                work: ct =>
                {
                    _ = _dataSource.CreateSnapshot(pruneWalSegments: true);
                    return ValueTask.CompletedTask;
                },
                options: new RecurringOptions
                {
                    NonReentrant = true,
                    Tag = TaskNaming.Tags.Cleanup
                });
        }

        if (dataSource.Options.SchedulerTickIntervalMs > 0)
        {
            _schedulerHandle = _taskManager.ScheduleRecurring(
                name: string.Format(CultureInfo.InvariantCulture, "db.scheduler.{0:X8}", _instanceId),
                interval: TimeSpan.FromMilliseconds(dataSource.Options.SchedulerTickIntervalMs),
                work: async ct => _ = await _dataSource.Scheduler
                    .DispatchDueJobsAsync(this, maxJobs: 32, cancellationToken: ct)
                    .ConfigureAwait(false),
                options: new RecurringOptions
                {
                    NonReentrant = true,
                    Tag = TaskNaming.Tags.Worker
                });
        }
    }

    /// <summary>
    /// Enqueues a write transaction on the partition loop and awaits its committed <see cref="LogSequenceNumber"/>.
    /// </summary>
    /// <param name="command">The transactional command callback.</param>
    /// <param name="cancellationToken">Optional cancellation token for queueing.</param>
    /// <returns>The committed <see cref="LogSequenceNumber"/>.</returns>
    public ValueTask<LogSequenceNumber> ExecuteAsync(
        Action<DatabaseTransaction> command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        ActionWorkNode node = _workPool.Get<ActionWorkNode>();
        node.Initialize(command, _workPool);
        ValueTask<LogSequenceNumber> vt = node.Task;

        return _channel.Writer.TryWrite(node)
            ? vt
            : AwaitEnqueueAndResultAsync(_channel.Writer, node, vt, cancellationToken);
    }

    /// <summary>
    /// Enqueues a stateful write transaction on the partition loop with zero steady-state heap allocation.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="command"/>.</param>
    /// <param name="command">The transactional command callback.</param>
    /// <param name="cancellationToken">Optional cancellation token for queueing.</param>
    /// <returns>The committed <see cref="LogSequenceNumber"/>.</returns>
    public ValueTask<LogSequenceNumber> ExecuteAsync<TState>(
        TState state,
        Action<DatabaseTransaction, TState> command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        StateWorkNode<TState> node = _workPool.Get<StateWorkNode<TState>>();
        node.Initialize(state, command, _workPool);
        ValueTask<LogSequenceNumber> vt = node.Task;

        return _channel.Writer.TryWrite(node)
            ? vt
            : AwaitEnqueueAndResultAsync(_channel.Writer, node, vt, cancellationToken);
    }

    /// <summary>
    /// Enqueues a stateful write transaction returning both a typed result and the committed <see cref="LogSequenceNumber"/>.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type produced by <paramref name="command"/>.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="command"/>.</param>
    /// <param name="command">The transactional command callback.</param>
    /// <param name="cancellationToken">Optional cancellation token for queueing.</param>
    /// <returns>The committed <see cref="LogSequenceNumber"/> and result value.</returns>
    public ValueTask<(LogSequenceNumber Lsn, TResult Result)> ExecuteAsync<TState, TResult>(
        TState state,
        Func<DatabaseTransaction, TState, TResult> command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        ResultWorkNode<TState, TResult> node = _workPool.Get<ResultWorkNode<TState, TResult>>();
        node.Initialize(state, command, _workPool);
        ValueTask<(LogSequenceNumber Lsn, TResult Result)> vt = node.Task;

        return _channel.Writer.TryWrite(node)
            ? vt
            : AwaitEnqueueAndResultAsync(_channel.Writer, node, vt, cancellationToken);
    }

    /// <summary>
    /// Executes a read-only point-in-time query against the underlying data source.
    /// </summary>
    /// <typeparam name="TResult">The result type produced by <paramref name="reader"/>.</typeparam>
    /// <param name="reader">The read callback.</param>
    /// <returns>The value returned by <paramref name="reader"/>.</returns>
    public TResult Read<TResult>(Func<ReadOnlySnapshot, TResult> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return _dataSource.Read(reader);
    }

    /// <summary>
    /// Executes a read-only point-in-time query with caller state and zero closure allocation.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type produced by <paramref name="reader"/>.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="reader"/>.</param>
    /// <param name="reader">The read callback.</param>
    /// <returns>The value returned by <paramref name="reader"/>.</returns>
    public TResult Read<TState, TResult>(TState state, Func<ReadOnlySnapshot, TState, TResult> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return _dataSource.Read(state, reader);
    }

    /// <summary>
    /// Captures a lock-free Copy-on-Write <see cref="MvccSnapshot"/> at the current committed LSN.
    /// </summary>
    /// <returns>An owned <see cref="MvccSnapshot"/> that must be disposed when finished.</returns>
    public MvccSnapshot CaptureMvccSnapshot()
        => _dataSource.CaptureMvccSnapshot();

    /// <summary>
    /// Seeks directly via WAL <c>.idx</c> offset indexes and streams committed WAL frames strictly after <paramref name="afterLsn"/>.
    /// </summary>
    /// <param name="afterLsn">The exclusive lower-bound log sequence number.</param>
    /// <param name="callback">Callback invoked for each committed WAL frame.</param>
    /// <returns>The number of committed WAL frames replayed.</returns>
    public int ReplayCommitsFrom(LogSequenceNumber afterLsn, WalCommitReplayCallback callback)
        => _dataSource.ReplayCommitsFrom(afterLsn, callback);

    /// <inheritdoc/>
    public string GenerateReport()
        => string.Format(
            CultureInfo.InvariantCulture,
            "DatabasePartition: worker={0}, transactions={1}, running={2}, queued={3}",
            _workerHandle.Name,
            _workerHandle.Progress,
            _workerHandle.IsRunning,
            _channel.Reader.Count);

    /// <inheritdoc/>
    public void WriteReportData(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject();
        writer.WriteString("workerName", _workerHandle.Name);
        writer.WriteNumber("totalTransactions", _workerHandle.Progress);
        writer.WriteBoolean("isRunning", _workerHandle.IsRunning);
        writer.WriteNumber("queuedItems", _channel.Reader.Count);
        writer.WriteEndObject();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _walFlushHandle?.Dispose();
        _checkpointHandle?.Dispose();
        _schedulerHandle?.Dispose();
        _ = _channel.Writer.TryComplete();
        this.FailQueuedIfNotStarted();
        _workerExited.Task.GetAwaiter().GetResult();
        _workerHandle.Dispose();
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _walFlushHandle?.Dispose();
        _checkpointHandle?.Dispose();
        _schedulerHandle?.Dispose();
        _ = _channel.Writer.TryComplete();
        this.FailQueuedIfNotStarted();
        await _workerExited.Task.ConfigureAwait(false);
        _workerHandle.Dispose();
    }

    private void FailQueuedIfNotStarted()
    {
        if (Interlocked.CompareExchange(ref _workerState, 2, 0) == 0)
        {
            ObjectDisposedException disposedEx = new(nameof(DatabasePartition));
            while (_channel.Reader.TryRead(out IPartitionWorkNode? remaining))
            {
                remaining.PublishFlushFailure(disposedEx);
            }

            _ = _workerExited.TrySetResult();
        }
    }

    private static async ValueTask<TOut> AwaitEnqueueAndResultAsync<TOut>(
        ChannelWriter<IPartitionWorkNode> writer,
        IPartitionWorkNode node,
        ValueTask<TOut> completion,
        CancellationToken ct)
    {
        try
        {
            await writer.WriteAsync(node, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex)
        {
            node.ReturnAborted();
            throw new ObjectDisposedException(nameof(DatabasePartition), ex);
        }
        catch
        {
            node.ReturnAborted();
            throw;
        }

        return await completion.ConfigureAwait(false);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Batch execution failures must be forwarded to all queued work nodes.")]
    private async ValueTask RunLoopAsync(IWorkerContext workerContext, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _workerState, 1, 0) != 0)
        {
            return;
        }

        int maxBatch = Math.Max(1, _dataSource.Options.MaxGroupCommitBatchSize);
        IPartitionWorkNode[] batch = new IPartitionWorkNode[maxBatch];

        try
        {
            while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                int count = 0;
                while (count < maxBatch && _channel.Reader.TryRead(out IPartitionWorkNode? node))
                {
                    batch[count++] = node;
                }

                if (count == 1)
                {
                    batch[0].ExecuteAndComplete(_dataSource);
                    batch[0] = null!;
                    workerContext.Advance(1);
                    workerContext.Beat();
                }
                else if (count > 1)
                {
                    try
                    {
                        _dataSource.ExecutePartitionBatch(batch.AsSpan(0, count));
                    }
                    catch (Exception ex)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            batch[i].PublishFlushFailure(ex);
                        }
                    }
                    finally
                    {
                        Array.Clear(batch, 0, count);
                    }

                    workerContext.Advance(count);
                    workerContext.Beat();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown via TaskManager cancellation.
        }
        finally
        {
            _ = _channel.Writer.TryComplete();
            while (_channel.Reader.TryRead(out IPartitionWorkNode? remaining))
            {
                if (!cancellationToken.IsCancellationRequested && !_dataSource.IsDisposed)
                {
                    remaining.ExecuteAndComplete(_dataSource);
                }
                else
                {
                    remaining.PublishFlushFailure(cancellationToken.IsCancellationRequested
                        ? new OperationCanceledException(cancellationToken)
                        : new ObjectDisposedException(nameof(DatabasePartition)));
                }
            }

            _ = _workerExited.TrySetResult();
        }
    }
}
