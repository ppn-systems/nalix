// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Hosting.Partitions;

/// <summary>
/// Single-writer bounded partition loop serializing write transactions against a <see cref="DatabaseDataSource"/>
/// without lock contention.
/// </summary>
public sealed class PartitionWorker : IAsyncDisposable, IDisposable
{
    private readonly record struct WorkItem(
        Func<DatabaseTransaction, ReadOnlyMemory<byte>>? SimpleCommand,
        Func<DatabaseTransaction, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>? ParameterizedCommand,
        ReadOnlyMemory<byte> Payload,
        TaskCompletionSource<(LogSequenceNumber Lsn, ReadOnlyMemory<byte> Result)> Completion);

    private readonly DatabaseDataSource _dataSource;
    private readonly Channel<WorkItem> _channel;
    private readonly Task _loopTask;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="PartitionWorker"/> class.
    /// </summary>
    /// <param name="dataSource">The underlying database data source.</param>
    /// <param name="queueCapacity">Maximum pending write commands before backpressure applies.</param>
    public PartitionWorker(DatabaseDataSource dataSource, int queueCapacity = 4096)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentOutOfRangeException.ThrowIfLessThan(queueCapacity, 1);

        _dataSource = dataSource;
        _channel = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _loopTask = Task.Factory.StartNew(
            this.RUN_LOOP_ASYNC,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// Enqueues a write transaction on the partition's single-writer loop and awaits its commit.
    /// </summary>
    /// <param name="command">The transactional command callback.</param>
    /// <param name="cancellationToken">Token to cancel waiting for the transaction result.</param>
    /// <returns>The committed <see cref="LogSequenceNumber"/> and binary result payload.</returns>
    public async ValueTask<(LogSequenceNumber Lsn, ReadOnlyMemory<byte> Result)> ExecuteTransactionAsync(
        Func<DatabaseTransaction, ReadOnlyMemory<byte>> command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        TaskCompletionSource<(LogSequenceNumber, ReadOnlyMemory<byte>)> tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        await _channel.Writer.WriteAsync(new WorkItem(command, null, ReadOnlyMemory<byte>.Empty, tcs), cancellationToken).ConfigureAwait(false);
        return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Enqueues a parameterized command handler and argument payload onto the partition's single-writer loop without closure allocation.
    /// </summary>
    /// <param name="command">The command callback receiving the active transaction and argument payload.</param>
    /// <param name="payload">The binary command payload.</param>
    /// <param name="cancellationToken">Token to cancel waiting for the transaction result.</param>
    /// <returns>The committed <see cref="LogSequenceNumber"/> and binary result payload.</returns>
    public async ValueTask<(LogSequenceNumber Lsn, ReadOnlyMemory<byte> Result)> ExecuteCommandAsync(
        Func<DatabaseTransaction, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> command,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        TaskCompletionSource<(LogSequenceNumber, ReadOnlyMemory<byte>)> tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        await _channel.Writer.WriteAsync(new WorkItem(null, command, payload, tcs), cancellationToken).ConfigureAwait(false);
        return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes a read-only point-in-time query against the data source.
    /// </summary>
    /// <typeparam name="TResult">The result type produced by <paramref name="reader"/>.</typeparam>
    /// <param name="reader">The read callback.</param>
    /// <returns>The value returned by <paramref name="reader"/>.</returns>
    public TResult Read<TResult>(Func<ReadOnlySnapshot, TResult> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return _dataSource.Read(reader);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ = _channel.Writer.TryComplete();
        _loopTask.GetAwaiter().GetResult();
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ = _channel.Writer.TryComplete();
        await _loopTask.ConfigureAwait(false);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Partition worker must forward any command exception to the caller's TaskCompletionSource without crashing the single-writer loop.")]
    private async Task RUN_LOOP_ASYNC()
    {
        await foreach (WorkItem item in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (item.ParameterizedCommand is not null)
                {
                    ReadOnlyMemory<byte> result = _dataSource.ExecuteTransaction(
                        (Command: item.ParameterizedCommand, item.Payload),
                        static (tx, state) => state.Command(tx, state.Payload),
                        out LogSequenceNumber lsn);
                    _ = item.Completion.TrySetResult((lsn, result));
                }
                else
                {
                    ReadOnlyMemory<byte> result = _dataSource.ExecuteTransaction(item.SimpleCommand!, out LogSequenceNumber lsn);
                    _ = item.Completion.TrySetResult((lsn, result));
                }
            }
            catch (Exception ex)
            {
                _ = item.Completion.TrySetException(ex);
            }
        }
    }
}
