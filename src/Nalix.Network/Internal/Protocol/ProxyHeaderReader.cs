// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Memory;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Network.Internal.Tcp;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Listeners.Tcp;
using Nalix.Network.Options;

namespace Nalix.Network.Internal.Protocol;

/// <summary>
/// Decides on an accepted socket whose Proxy Protocol header is complete.
/// </summary>
/// <param name="socket">The accepted socket.</param>
/// <param name="source">The proxied client, or an endpoint without a port for a header that names none (LOCAL/UNKNOWN).</param>
/// <param name="headerBytesConsumed">Length of the header at the start of <paramref name="receiveBuffer"/>.</param>
/// <param name="receiveBuffer">Every byte received so far. Valid only during the call.</param>
/// <param name="bytesReceived">Number of valid bytes in <paramref name="receiveBuffer"/>.</param>
/// <returns>
/// <see cref="AcceptConnectionResult.Accepted"/> or <see cref="AcceptConnectionResult.Pending"/> when the handler took
/// the socket over; for any other result the caller closes it.
/// </returns>
internal delegate AcceptResult ProxiedSocketHandler(
    Socket socket, SocketEndpoint source, int headerBytesConsumed, byte[]? receiveBuffer, int bytesReceived);

/// <summary>
/// Reads the Proxy Protocol V1/V2 header of accepted sockets and closes the ones that send an invalid header or none
/// in time. Owns every socket from <see cref="BeginRead"/> until its <see cref="ProxiedSocketHandler"/> takes it over.
/// </summary>
internal sealed class ProxyHeaderReader
{
    #region Fields

    /// <summary>
    /// Number of bytes read for a Proxy Protocol header before its version is known.
    /// Covers any V1 header and V2 headers without large TLVs.
    /// </summary>
    private const int InitialReadBytes = 232;

    /// <summary>
    /// Upper bound on the total size of a V2 header (fixed part plus addresses and TLVs);
    /// longer headers are rejected.
    /// </summary>
    private const int MaxV2HeaderBytes = 4096;

    /// <summary>
    /// Synchronizes access to the intrusive list that tracks in-flight Proxy Protocol handshakes.
    /// </summary>
    private readonly Lock _lock = new();

    /// <summary>
    /// First pending Proxy Protocol handshake in insertion order.
    /// </summary>
    private ProxyHeaderContext? _head;

    /// <summary>
    /// Last pending Proxy Protocol handshake in insertion order.
    /// </summary>
    private ProxyHeaderContext? _tail;

    /// <summary>
    /// Recurring timeout sweeper handle for pending Proxy Protocol handshakes.
    /// </summary>
    private IRecurringHandle? _sweepHandle;

    /// <summary>
    /// Reuses receive event arguments for Proxy Protocol header reads to avoid allocating
    /// a new <see cref="SocketAsyncEventArgs"/> per accepted socket.
    /// </summary>
    private readonly ConcurrentStack<SocketAsyncEventArgs> _receiveArgsPool = new();

    private readonly ushort _port;
    private readonly ObjectPoolManager _pool;
    private readonly ProxyProtocolOptions _options;
    private readonly TcpListenerBase.LMetrics _metrics;
    private readonly Action<IConnection> _dispatch;
    private readonly ProxiedSocketHandler _acceptProxied;

    /// <summary>
    /// Set by <see cref="StopSweep"/> until the next <see cref="StartSweep"/>; guarded by <see cref="_lock"/>.
    /// </summary>
    private bool _stopped;

    /// <summary>
    /// Sockets counted by <see cref="TryReservePending"/> whose handshake is still in the list.
    /// </summary>
    private int _pending;

    #endregion Fields

    #region Constructors

    /// <summary>
    /// Creates a reader that hands each socket with a complete header to <paramref name="acceptProxied"/>.
    /// </summary>
    /// <param name="port">Port of the owning listener, used to name the timeout sweep.</param>
    /// <param name="options">Proxy Protocol limits; read on every use, not copied.</param>
    /// <param name="pool">Pool the handshake states come from.</param>
    /// <param name="metrics">Counters of the owning listener.</param>
    /// <param name="acceptProxied">Decides on a socket whose header is complete.</param>
    /// <param name="dispatch">Receives the connection of an accepted socket, after its handshake state is released.</param>
    public ProxyHeaderReader(
        ushort port,
        ProxyProtocolOptions options,
        ObjectPoolManager pool,
        TcpListenerBase.LMetrics metrics,
        ProxiedSocketHandler acceptProxied,
        Action<IConnection> dispatch)
    {
        _port = port;
        _options = options;
        _pool = pool;
        _metrics = metrics;
        _acceptProxied = acceptProxied;
        _dispatch = dispatch;
    }

    #endregion Constructors

    #region Pending Limit

    /// <summary>
    /// Number of sockets still waiting for a complete header.
    /// </summary>
    public int PendingCount => Volatile.Read(ref _pending);

    /// <summary>
    /// Counts one more waiting socket, or returns <see langword="false"/> when
    /// <see cref="ProxyProtocolOptions.MaxPendingProxyConnections"/> are waiting already. The count is given back when
    /// the handshake passed to <see cref="BeginRead"/> leaves the pending list.
    /// </summary>
    public bool TryReservePending()
    {
        if (Interlocked.Increment(ref _pending) > _options.MaxPendingProxyConnections)
        {
            _ = Interlocked.Decrement(ref _pending);
            return false;
        }

        return true;
    }

    #endregion Pending Limit

    #region Lifecycle

    /// <summary>
    /// Starts the recurring worker that closes Proxy Protocol handshakes which exceed
    /// <see cref="ProxyProtocolOptions.HeaderTimeoutMs"/>.
    /// </summary>
    /// <param name="ct">
    /// Cancellation token reserved for listener shutdown coordination.
    /// </param>
    /// <remarks>
    /// The scheduled task is non-reentrant so only one sweep can inspect the pending
    /// handshake list at a time.
    /// </remarks>
    public void StartSweep(CancellationToken ct)
    {
        lock (_lock)
        {
            _stopped = false;
        }

        _sweepHandle = InstanceManager.Instance.GetOrCreateInstance<TaskManager>().ScheduleRecurring(
            name: $"{TaskNaming.Tags.Tcp}.{TaskNaming.Tags.Proxy}.Sweep.{_port}",
            interval: TimeSpan.FromMilliseconds(500),
            work: _ => { this.SweepTimeouts(ct); return ValueTask.CompletedTask; },
            options: new RecurringOptions
            {
                Tag = TaskNaming.Tags.Net,
                NonReentrant = true,
                ExecutionTimeout = TimeSpan.FromMilliseconds(_options.HeaderTimeoutMs)
            }
        );
    }

    /// <summary>
    /// Stops the Proxy Protocol timeout sweeper and closes all sockets still waiting for
    /// a complete proxy header.
    /// </summary>
    /// <remarks>
    /// Socket cleanup is performed while holding the handshake-list lock so shutdown sees
    /// a stable list and prevents timeout traversal from observing detached nodes.
    /// </remarks>
    public void StopSweep()
    {
        _sweepHandle?.Dispose();
        _sweepHandle = null;

        lock (_lock)
        {
            ProxyHeaderContext? node = _head;
            while (node is not null)
            {
                ProxyHeaderContext? next = node.Next;
                TcpListenerBase.SafeCloseSocket(node.Socket!);
                node = next;
            }
            _head = null;
            _tail = null;
            _stopped = true;
        }
    }

    /// <summary>
    /// Scans pending Proxy Protocol handshakes and closes sockets whose header read has
    /// exceeded the configured timeout.
    /// </summary>
    /// <remarks>
    /// The list is maintained in insertion order, so the sweep stops at the first node
    /// that has not timed out. This keeps each sweep proportional to the number of expired
    /// handshakes rather than the total number of pending sockets.
    /// </remarks>
    private void SweepTimeouts(CancellationToken cancellation)
    {
        long now = Stopwatch.GetTimestamp();
        long timeoutTicks = _options.HeaderTimeoutMs * (Stopwatch.Frequency / 1000L);

        lock (_lock)
        {
            ProxyHeaderContext? node = _head;

            while (node is not null)
            {
                if (cancellation.IsCancellationRequested)
                {
                    break;
                }

                ProxyHeaderContext? next = node.Next;

                if (now - node.HandshakeStartTimeTicks < timeoutTicks)
                {
                    // List is ordered by insertion time. If this one hasn't timed out, the rest haven't either.
                    break;
                }

                // Timeout reached
                this.Detach(node);
                TcpListenerBase.SafeCloseSocket(node.Socket!);
                // SafeCloseSocket will trigger OnReadCompleted with error/0 bytes if a receive is pending
                // So we don't clean up the state here, let OnReadCompleted handle it.

                node = next;
            }
        }
    }

    #endregion Lifecycle

    #region Proxy Protocol Handshake

    /// <summary>
    /// Handles completion of a Proxy Protocol header read and either continues reading,
    /// rejects the socket, or promotes it to a fully initialized connection.
    /// </summary>
    /// <param name="sender">
    /// The source that completed the receive operation. May be <see langword="null"/>.
    /// </param>
    /// <param name="args">
    /// Receive event arguments containing a <see cref="ProxyHeaderContext"/> in
    /// <see cref="SocketAsyncEventArgs.UserToken"/>. Must not be <see langword="null"/>.
    /// </param>
    /// <remarks>
    /// Once a valid proxy header is parsed the socket leaves the pending list and goes to the
    /// <see cref="ProxiedSocketHandler"/>, whose result decides whether it is closed here.
    /// </remarks>
    internal void OnReadCompleted(object? sender, SocketAsyncEventArgs args)
    {
        ProxyHeaderContext state = (ProxyHeaderContext)args.UserToken!;

        if (args.SocketError != SocketError.Success || args.BytesTransferred == 0)
        {
            lock (_lock)
            {
                this.Detach(state);
            }
            _metrics.RECORD_PROXY_ERROR();
            this.Release(state, args, success: false);
            return;
        }

        state.BytesReceived += args.BytesTransferred;
        ReadOnlySpan<byte> buffer = state.Buffer.AsSpan(0, state.BytesReceived);

        // Use zero-alloc overload: returns SocketEndpoint (stack struct) instead of IPEndPoint.
        // On the reject path, no IPAddress/IPEndPoint heap allocation occurs.
        if (!ProxyProtocolParser.TryParse(buffer, out SocketEndpoint parsedEndpoint, out int consumed))
        {
            // A complete header that failed to parse stays invalid whatever follows it: drop it now instead of
            // waiting for the read limit or the header timeout.
            int readLimit = ProxyProtocolParser.IsHeaderIncomplete(buffer) ? InitialReadBytes : 0;

            // V2 headers carry their own length (addresses plus TLVs), which may exceed the initial read.
            if (readLimit != 0 && ProxyProtocolParser.TryGetV2HeaderLength(buffer, out int v2HeaderLength))
            {
                readLimit = v2HeaderLength > MaxV2HeaderBytes ? 0 : Math.Max(readLimit, v2HeaderLength);
            }

            if (state.BytesReceived >= readLimit)
            {
                lock (_lock)
                {
                    this.Detach(state);
                }

                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace,
                        new DiagnosticLog("NW.TcpListenerBase:OnProxyReadCompleted", $"invalid-proxy-header-drop state-socket-remote-end-point={state.Socket?.RemoteEndPoint}"));
                }

                _metrics.RECORD_PROXY_ERROR();
                this.Release(state, args, success: false);
                return;
            }

            if (state.Buffer!.Length < readLimit)
            {
                byte[] larger = BufferLease.ByteArrayPool.Rent(readLimit);
                state.Buffer.AsSpan(0, state.BytesReceived).CopyTo(larger);
                BufferLease.ByteArrayPool.Return(state.Buffer);
                state.Buffer = larger;
            }

            args.SetBuffer(state.Buffer, state.BytesReceived, readLimit - state.BytesReceived);

            try
            {
                if (!state.Socket!.ReceiveAsync(args))
                {
                    this.OnReadCompleted(sender, args);
                }
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                lock (_lock)
                {
                    this.Detach(state);
                }

                _metrics.RECORD_PROXY_ERROR();
                this.Release(state, args, success: false);
            }
            return;
        }

        lock (_lock)
        {
            this.Detach(state);
        }

        AcceptResult result = _acceptProxied(state.Socket!, parsedEndpoint, consumed, state.Buffer, state.BytesReceived);

        this.Release(state, args, success: result.Result == AcceptConnectionResult.Accepted || result.Result == AcceptConnectionResult.Pending);

        if (result.Result == AcceptConnectionResult.Accepted && result.Connection != null)
        {
            _dispatch(result.Connection);
        }
    }

    /// <summary>
    /// Begins reading a Proxy Protocol V1 or V2 header from an accepted TCP socket.
    /// </summary>
    /// <param name="socket">
    /// The accepted socket whose remote endpoint may be replaced by the proxy header.
    /// Must not be <see langword="null"/>.
    /// </param>
    /// <remarks>
    /// This method rents a <see cref="ProxyHeaderContext"/>, rents a small buffer from
    /// <see cref="BufferLease.ByteArrayPool"/>, registers the state for timeout sweeping, and starts
    /// the first asynchronous receive. If the receive completes synchronously, processing
    /// continues inline through <see cref="OnReadCompleted"/>.
    /// </remarks>
    public void BeginRead(Socket socket)
    {
        ProxyHeaderContext state = _pool.Get<ProxyHeaderContext>();
        state.Socket = socket;
        state.HandshakeStartTimeTicks = Stopwatch.GetTimestamp();
        state.Buffer = BufferLease.ByteArrayPool.Rent(256);
        state.BytesReceived = 0;

#pragma warning disable CA2000
        if (!_receiveArgsPool.TryPop(out SocketAsyncEventArgs? args))
        {
            args = new SocketAsyncEventArgs();
            args.Completed += this.OnReadCompleted;
        }
#pragma warning restore CA2000

        args.UserToken = state;
        args.SetBuffer(state.Buffer, 0, InitialReadBytes);

        bool stopped;
        lock (_lock)
        {
            this.Enqueue(state);

            // An accept worker may get here after StopSweep went over the list. Nothing would time this socket out or
            // close it any more, so close it now, as StopSweep closed the others.
            stopped = _stopped;
            if (stopped)
            {
                this.Detach(state);
            }
        }

        if (stopped)
        {
            _metrics.RECORD_PROXY_ERROR();
            this.Release(state, args, success: false);
            return;
        }

        bool pending = false;
        try
        {
            pending = socket.ReceiveAsync(args);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            lock (_lock)
            {
                this.Detach(state);
            }

            _metrics.RECORD_PROXY_ERROR();
            this.Release(state, args, success: false);
            return;
        }

        if (!pending)
        {
            this.OnReadCompleted(socket, args);
        }
    }

    /// <summary>
    /// Removes a Proxy Protocol handshake state from the timeout-tracking list.
    /// </summary>
    /// <param name="state">
    /// The handshake state to detach. Must not be <see langword="null"/>.
    /// </param>
    /// <remarks>
    /// The operation is idempotent through <see cref="ProxyHeaderContext.RemovedFromList"/>.
    /// Callers must hold <see cref="_lock"/> before invoking this method.
    /// </remarks>
    private void Detach(ProxyHeaderContext state)
    {
        if (state.RemovedFromList)
        {
            return;
        }

        state.RemovedFromList = true;
        _ = Interlocked.Decrement(ref _pending);

        if (state.Prev != null)
        {
            state.Prev.Next = state.Next;
        }
        else if (_head == state)
        {
            _head = state.Next;
        }

        if (state.Next != null)
        {
            state.Next.Prev = state.Prev;
        }
        else if (_tail == state)
        {
            _tail = state.Prev;
        }

        state.Next = null;
        state.Prev = null;
    }

    /// <summary>
    /// Appends a Proxy Protocol handshake state to the timeout-tracking list.
    /// </summary>
    /// <param name="state">
    /// The handshake state to append. Must not be <see langword="null"/>.
    /// </param>
    /// <remarks>
    /// Callers must hold <see cref="_lock"/> before invoking this method.
    /// </remarks>
    private void Enqueue(ProxyHeaderContext state)
    {
        state.Next = null;
        state.Prev = _tail;

        if (_tail != null)
        {
            _tail.Next = state;
        }
        else
        {
            _head = state;
        }

        _tail = state;
    }

    /// <summary>
    /// Releases all resources associated with a Proxy Protocol handshake.
    /// </summary>
    /// <param name="state">
    /// The handshake state to return to the pool. Must not be <see langword="null"/>.
    /// </param>
    /// <param name="args">
    /// The receive event arguments to recycle for future handshakes.
    /// Must not be <see langword="null"/>.
    /// </param>
    /// <param name="success">
    /// <see langword="true"/> when the socket was successfully promoted to a connection;
    /// <see langword="false"/> when the socket must be closed as part of cleanup.
    /// </param>
    /// <remarks>
    /// The rented header buffer is returned to <see cref="BufferLease.ByteArrayPool"/>, the receive
    /// arguments are pushed back into the local pool, and failed handshakes close the
    /// socket before the state object is returned to the shared object pool.
    /// </remarks>
    private void Release(ProxyHeaderContext state, SocketAsyncEventArgs args, bool success)
    {
        if (state.Buffer is { } buf)
        {
            BufferLease.ByteArrayPool.Return(buf);
            state.Buffer = null;
        }

        args.UserToken = null;
        _receiveArgsPool.Push(args);

        if (!success && state.Socket != null)
        {
            TcpListenerBase.SafeCloseSocket(state.Socket);
        }

        _pool.Return(state);
    }

    #endregion Proxy Protocol Handshake
}
