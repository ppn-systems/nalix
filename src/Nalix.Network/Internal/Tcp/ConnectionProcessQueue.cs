// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Identity;
using Nalix.Abstractions.Networking;
using Nalix.Framework.Injection;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Network.Listeners.Tcp;
using Nalix.Network.Options;

namespace Nalix.Network.Internal.Tcp;

/// <summary>
/// Bounded queue between the accept workers of a listener and the single worker that hands accepted connections to the
/// protocol. Owns each queued connection until the worker takes it.
/// </summary>
internal sealed class ConnectionProcessQueue
{
    #region Fields

    // Thread BelowNormal is separate so that drain channel — is separate from ThreadPool.
    // WHY separate thread: This thread runs continuously; using ThreadPool will occupy the thread pool
    // and compete with more important async callback I/O.
    private Channel<IConnection>? _channel;
    private IWorkerHandle? _worker;

    private readonly ushort _port;
    private readonly NetworkSocketOptions _options;
    private readonly Action<IConnection> _process;
    private readonly TcpListenerBase.LMetrics _metrics;

    #endregion Fields

    #region Constructors

    /// <summary>
    /// Creates a stopped queue whose worker calls <paramref name="process"/> for each connection.
    /// </summary>
    /// <param name="port">Port of the owning listener, used to name the worker.</param>
    /// <param name="options">Capacity, drain timeout and affinity; read on every use, not copied.</param>
    /// <param name="metrics">Counters of the owning listener.</param>
    /// <param name="process">Accepts one connection on the worker.</param>
    public ConnectionProcessQueue(ushort port, NetworkSocketOptions options, TcpListenerBase.LMetrics metrics, Action<IConnection> process)
    {
        _port = port;
        _options = options;
        _metrics = metrics;
        _process = process;
    }

    #endregion Constructors

    #region Properties

    /// <summary>
    /// Number of connections waiting for the worker.
    /// </summary>
    public int Count => _channel?.Reader.CanCount == true ? _channel.Reader.Count : 0;

    /// <summary>
    /// Whether the queue holds as many connections as it may; always <see langword="false"/> before <see cref="Start"/>.
    /// </summary>
    public bool IsFull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            Channel<IConnection>? ch = _channel;
            return ch != null && ch.Reader.CanCount && ch.Reader.Count >= _options.ProcessChannelCapacity;
        }
    }

    /// <summary>
    /// Whether no worker is still being started: it is running, or there is none.
    /// </summary>
    public bool IsWorkerReady => _worker?.IsRunning ?? true;

    #endregion Properties

    #region Lifecycle

    /// <summary>
    /// Creates the channel and starts the consumer worker.
    /// Call once during listener startup inside <c>Activate</c>.
    /// </summary>
    /// <param name="cancellationToken"></param>
    public void Start(CancellationToken cancellationToken)
    {
        _channel = Channel.CreateBounded<IConnection>(
            new BoundedChannelOptions(_options.ProcessChannelCapacity)
            {
                SingleReader = true,   // only the consumer worker reads
                SingleWriter = false,  // many accept-loop workers write

                // Wait + TryWrite gives a non-blocking failure when the channel is full.
                // This lets us drop and close the new connection explicitly below.
                FullMode = BoundedChannelFullMode.Wait,

                // AllowSynchronousContinuations = false -> continuation is always scheduled
                // Go to ThreadPool instead of running inline on the writer's thread.
                // WHY: Avoid stack overflow and unexpected re-entrancy on producer thread.
                AllowSynchronousContinuations = false,
            });

        _worker = InstanceManager.Instance.GetOrCreateInstance<TaskManager>().ScheduleWorker(
            name: $"{TaskNaming.Tags.Tcp}.{TaskNaming.Tags.Accept}.{TaskNaming.Tags.Dispatch}.{_port}",
            group: $"{TaskNaming.Tags.Net}/{TaskNaming.Tags.Tcp}/{_port}",
            work: this.ProcessLoopAsync,
            options: new WorkerOptions
            {
                // SEC-DDOS: Dedicated thread BelowNormal priority -> OS scheduler prioritizes Normal-priority ThreadPool threads.
                // This ensures I/O callbacks always win CPU time over new connection accepting during saturation.
                RetainFor = TimeSpan.Zero,
                Tag = TaskNaming.Tags.Net,
                IdType = SnowflakeType.System,
                CancellationToken = cancellationToken,
                OSPriority = ThreadPriority.BelowNormal,
                ProcessorAffinity = _options.DispatchProcessorAffinity >= 0 ? _options.DispatchProcessorAffinity : null,
            });
    }

    /// <summary>
    /// Completes the channel and waits for the consumer worker to exit.
    /// Call during listener shutdown inside <c>Deactivate</c>.
    /// </summary>
    public void Stop()
    {
        // TryComplete() -> marks the channel as "closed" (will not accept any new items).
        // The consumer worker will drain the remaining items and then exit the loop.
        _ = (_channel?.Writer.TryComplete());

        IWorkerHandle? worker = Interlocked.Exchange(ref _worker, null);

        if (worker != null)
        {
            worker.Dispose();

            int elapsed = 0;
            int timeout = _options.ProcessChannelDrainTimeout;
            while (worker.IsRunning && elapsed < timeout)
            {
                Thread.Sleep(10);
                elapsed += 10;
            }
        }
    }

    /// <summary>
    /// Stops the worker and drops the channel, so a later <see cref="Enqueue"/> disposes its connection.
    /// </summary>
    public void Close()
    {
        this.Stop();
        _worker?.Dispose();
        _worker = null;
        _channel = null;
    }

    #endregion Lifecycle

    #region Producer — called from AcceptConnectionsAsync

    /// <summary>
    /// Takes ownership of <paramref name="connection"/> and queues it for the worker. It is disconnected when the queue
    /// is full or stopped, and disposed when there is no queue.
    /// </summary>
    /// <param name="connection"></param>
    public void Enqueue(IConnection connection)
    {
        Channel<IConnection>? channel = _channel;
        if (channel is null)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning,
                    new DiagnosticLog("NW.TcpListenerBase:Internal", $"process-channel-unavailable remote-endpoint={connection?.NetworkEndpoint.ToString() ?? "<null>"}"));
            }

            ArgumentNullException.ThrowIfNull(connection);
            connection.Dispose();
            return;
        }

        if (channel.Writer.TryWrite(connection))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace,
                    new DiagnosticLog("NW.TcpListenerBase:Internal", $"queued remote-endpoint={connection?.NetworkEndpoint.ToString() ?? "<null>"}"));
            }

            return;
        }

        // Channel full (FullMode = Wait + TryWrite) -> drop new connection.
        // WHY drop new instead of drop old:
        // - The old connection in the channel has been accepted and may be legitimate user.
        // - The new connection (dropped) could be part of a DDoS burst -> drop is correct.
        // - Backpressure signal: If the channel is consistently full, increase ProcessChannelCapacity or
        //   optimize ProcessConnection for faster execution.
        _metrics.RECORD_QUEUE_FULL_REJECTION();

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning,
                new DiagnosticLog("NW.TcpListenerBase:Internal", $"channel-full remote-endpoint={connection?.NetworkEndpoint.ToString() ?? "<null>"}"));
        }

        ArgumentNullException.ThrowIfNull(connection);
        connection.Disconnect();
    }

    #endregion Producer — called from AcceptConnectionsAsync

    #region Consumer — BelowNormal background thread

    private async ValueTask ProcessLoopAsync(IWorkerContext ctx, CancellationToken cancellationToken)
    {
        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace,
                new DiagnosticLog("NW.TcpListenerBase:Internal", $"worker-started port={_port}"));
        }

        Channel<IConnection>? channel = _channel;
        if (channel is null)
        {
            return;
        }

        ChannelReader<IConnection> reader = channel.Reader;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ctx.Beat();

                // ── Fast path: drain all items available immediately ──────────────
                // TryRead() is not async -> does not consume overhead async state machine.
#pragma warning disable CA2000 // Channel yields an owned connection; ownership is transferred to InvokeProcess/ProcessConnection.
                while (reader.TryRead(out IConnection? connection))
                {
                    if (connection is null)
                    {
                        continue;
                    }

                    this.InvokeProcess(connection);
                    ctx.Advance(1);
                }
#pragma warning restore CA2000

                // ── Slow path: wait for the next item (async) ─────────────────────────
                // Genuinely async — wait for data without blocking.
                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.LoopFaulted))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.LoopFaulted,
                    new DiagnosticLog("NW.TcpListenerBase:Internal", $"unhandled-error port={_port}", ex));
            }
        }
        finally
        {
            // Drain the remaining items
            while (reader.TryRead(out IConnection? connection))
            {
                if (connection is null)
                {
                    continue;
                }

                this.InvokeProcess(connection);
            }

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace,
                    new DiagnosticLog("NW.TcpListenerBase:Internal", $"worker-exited port={_port}"));
            }
        }
    }

    /// <summary>
    /// Calls the process callback directly on the consumer worker —
    /// no additional ThreadPool hop needed.
    /// </summary>
    /// <param name="connection"></param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InvokeProcess(IConnection connection)
    {
        try
        {
            // ProcessConnection -> OnAccept -> BeginReceive (completed in microseconds).
            // Receive loop actually runs async on ThreadPool -> no block consumer thread.
            // WHY calls directly instead of ThreadPool.Queue:
            // - Save 1 ThreadPool hop -> reduce latency.
            // - Dedicated worker thread BelowNormal -> does not compete with I/O callbacks.
            _process(connection);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            _metrics.RECORD_ERROR();

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.LoopFaulted))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.LoopFaulted,
                    new DiagnosticLog("NW.TcpListenerBase:Internal", $"error remote-endpoint={connection.NetworkEndpoint.ToString() ?? "<null>"}", ex));
            }

            connection.Disconnect();
        }
    }

    #endregion Consumer — BelowNormal background thread
}
