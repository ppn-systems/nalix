// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Environment.Extensions;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;

namespace Nalix.SDK.Transport;

/// <summary>
/// Provides the Abstractions contract for client-side transport sessions.
/// </summary>
/// <remarks>
/// Derived sessions expose a consistent lifecycle for connecting, disconnecting,
/// sending packets, and receiving transport events.
/// </remarks>
public abstract class TransportSession : IDisposable, IAsyncDisposable, ITransportSession
{
    #region Properties

    /// <summary>
    /// Gets the transport options used by the session.
    /// </summary>
    public abstract TransportOptions Options { get; }

    /// <summary>
    /// Gets the runtime state of the session (e.g. encryption keys, session tokens).
    /// </summary>
    public SessionState State { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TransportSession"/> class.
    /// </summary>
    /// <param name="state">An optional shared state instance. If null, a new instance is created.</param>
    protected TransportSession(SessionState? state = null)
    {
        this.State = state ?? new SessionState();
        this.ReconnectSupervisor = new Internal.ReconnectSupervisor(this);
    }

    /// <summary>
    /// Gets a value indicating whether the session is currently connected.
    /// </summary>
    public abstract bool IsConnected { get; }

    /// <summary>
    /// Gets or sets a hook invoked after an automatic reconnect performs a fresh handshake
    /// (i.e. session resume was not used), before the session is signalled as ready.
    /// Lets the application re-establish identity without reimplementing handshake ordering.
    /// Only used when <see cref="Options.TransportOptions.AutoReconnectEnabled"/> is set.
    /// </summary>
    public Func<CancellationToken, Task>? OnReauthenticateAsync { get; set; }

    /// <summary>
    /// Gets or sets a hook invoked after an automatic reconnect successfully resumes an existing
    /// session, before the session is signalled as ready.
    /// </summary>
    public Func<CancellationToken, Task>? OnResumedAsync { get; set; }

    private int _intentionalDisconnect;
    private long _intentionalDisconnectEpoch;
    private int _suppressDisconnectCount;
    private int _deferReadyCount;
    private int _negotiationDepth;
    private int _outboundSeq;

    private readonly Lock _keepAliveLock = new();
#pragma warning disable CA2213
    private CancellationTokenSource? _keepAliveCts;
#pragma warning restore CA2213

    private readonly Lock _pendingRequestsLock = new();
    private Internal.IPendingRequestObserver?[] _pendingRequests = new Internal.IPendingRequestObserver?[8];
    private int _pendingRequestsCount;

    /// <summary>
    /// Gets a value indicating whether this session dispatches inbound frames and disconnect
    /// notifications directly to the internal pending-request table without allocating multicast
    /// event delegates.
    /// </summary>
    internal virtual bool HasDirectPendingDispatch => false;

    internal void RegisterPendingRequest(Internal.IPendingRequestObserver observer)
    {
        lock (_pendingRequestsLock)
        {
            Internal.IPendingRequestObserver?[] slots = _pendingRequests;
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] is null)
                {
                    slots[i] = observer;
                    _ = Interlocked.Increment(ref _pendingRequestsCount);
                    return;
                }
            }

            int oldLen = slots.Length;
            Internal.IPendingRequestObserver?[] expanded = new Internal.IPendingRequestObserver?[oldLen * 2];
            Array.Copy(slots, expanded, oldLen);
            expanded[oldLen] = observer;
            _pendingRequests = expanded;
            _ = Interlocked.Increment(ref _pendingRequestsCount);
        }
    }

    internal void UnregisterPendingRequest(Internal.IPendingRequestObserver observer)
    {
        if (Volatile.Read(ref _pendingRequestsCount) == 0)
        {
            return;
        }

        lock (_pendingRequestsLock)
        {
            Internal.IPendingRequestObserver?[] slots = _pendingRequests;
            for (int i = 0; i < slots.Length; i++)
            {
                if (ReferenceEquals(slots[i], observer))
                {
                    slots[i] = null;
                    _ = Interlocked.Decrement(ref _pendingRequestsCount);
                    return;
                }
            }
        }
    }

    internal void DispatchPendingMessage([Borrowed] IBufferLease lease)
    {
        if (Volatile.Read(ref _pendingRequestsCount) == 0 || lease.Length < PacketConstants.HeaderSize)
        {
            return;
        }

        ushort opCode = lease.Span.AsHeaderRef().OpCode;

        Internal.IPendingRequestObserver? obs0 = null;
        Internal.IPendingRequestObserver? obs1 = null;
        Internal.IPendingRequestObserver? obs2 = null;
        Internal.IPendingRequestObserver? obs3 = null;
        Internal.IPendingRequestObserver[]? overflow = null;
        int matchCount = 0;

        lock (_pendingRequestsLock)
        {
            if (_pendingRequestsCount == 0)
            {
                return;
            }

            Internal.IPendingRequestObserver?[] slots = _pendingRequests;
            for (int i = 0; i < slots.Length; i++)
            {
                Internal.IPendingRequestObserver? obs = slots[i];
                if (obs is null || (obs.OpCode != opCode && !(obs.AcceptsDirective && opCode == Codec.ProtocolFrames.Directive.StaticOpCode)))
                {
                    continue;
                }

                switch (matchCount)
                {
                    case 0:
                        obs0 = obs;
                        break;
                    case 1:
                        obs1 = obs;
                        break;
                    case 2:
                        obs2 = obs;
                        break;
                    case 3:
                        obs3 = obs;
                        break;
                    default:
                        overflow ??= ArrayPool<Internal.IPendingRequestObserver>.Shared.Rent(slots.Length);
                        overflow[matchCount - 4] = obs;
                        break;
                }

                matchCount++;
            }
        }

        if (matchCount == 0)
        {
            return;
        }

        obs0!.OnMessageReceived(lease);
        if (matchCount > 1)
        {
            obs1!.OnMessageReceived(lease);
        }
        if (matchCount > 2)
        {
            obs2!.OnMessageReceived(lease);
        }
        if (matchCount > 3)
        {
            obs3!.OnMessageReceived(lease);
        }

        if (overflow is not null)
        {
            int extraCount = matchCount - 4;
            try
            {
                for (int i = 0; i < extraCount; i++)
                {
                    overflow[i].OnMessageReceived(lease);
                }
            }
            finally
            {
                Array.Clear(overflow, 0, extraCount);
                ArrayPool<Internal.IPendingRequestObserver>.Shared.Return(overflow);
            }
        }
    }

    internal void DispatchPendingDisconnect(Exception error)
    {
        if (Volatile.Read(ref _pendingRequestsCount) == 0)
        {
            return;
        }

        Internal.IPendingRequestObserver? obs0 = null;
        Internal.IPendingRequestObserver? obs1 = null;
        Internal.IPendingRequestObserver? obs2 = null;
        Internal.IPendingRequestObserver? obs3 = null;
        Internal.IPendingRequestObserver[]? overflow = null;
        int count = 0;

        lock (_pendingRequestsLock)
        {
            if (_pendingRequestsCount == 0)
            {
                return;
            }

            Internal.IPendingRequestObserver?[] slots = _pendingRequests;
            for (int i = 0; i < slots.Length; i++)
            {
                Internal.IPendingRequestObserver? obs = slots[i];
                if (obs is null)
                {
                    continue;
                }

                slots[i] = null;
                switch (count)
                {
                    case 0:
                        obs0 = obs;
                        break;
                    case 1:
                        obs1 = obs;
                        break;
                    case 2:
                        obs2 = obs;
                        break;
                    case 3:
                        obs3 = obs;
                        break;
                    default:
                        overflow ??= ArrayPool<Internal.IPendingRequestObserver>.Shared.Rent(slots.Length);
                        overflow[count - 4] = obs;
                        break;
                }

                count++;
            }

            _ = Interlocked.Exchange(ref _pendingRequestsCount, 0);
        }

        if (count == 0)
        {
            return;
        }

        obs0!.OnDisconnected(error);
        if (count > 1)
        {
            obs1!.OnDisconnected(error);
        }
        if (count > 2)
        {
            obs2!.OnDisconnected(error);
        }
        if (count > 3)
        {
            obs3!.OnDisconnected(error);
        }

        if (overflow is not null)
        {
            int extraCount = count - 4;
            try
            {
                for (int i = 0; i < extraCount; i++)
                {
                    overflow[i].OnDisconnected(error);
                }
            }
            finally
            {
                Array.Clear(overflow, 0, extraCount);
                ArrayPool<Internal.IPendingRequestObserver>.Shared.Return(overflow);
            }
        }
    }

    internal virtual bool SupportsAutoReconnect => true;

    /// <summary>
    /// Gets the reconnect supervisor for this session. Always created in the constructor so
    /// <see cref="OnDisconnected"/> is subscribed from the start and <see cref="WaitUntilReadyAsync"/>
    /// observes any in-flight reconnect even if <see cref="Options.TransportOptions.AutoReconnectEnabled"/>
    /// is toggled dynamically.
    /// </summary>
    internal Internal.ReconnectSupervisor ReconnectSupervisor { get; }

    /// <summary>
    /// Marks the next <see cref="EventHandler{Exception}"/> raise of <c>OnDisconnected</c> as
    /// application-initiated, so <see cref="ReconnectSupervisor"/> skips auto-reconnect for it.
    /// Called by concrete sessions from their public <c>DisconnectAsync()</c> entry point only —
    /// never from internal fault-handling paths.
    /// </summary>
    internal void MarkIntentionalDisconnect()
    {
        _ = Interlocked.Exchange(ref _intentionalDisconnect, 1);
        _ = Interlocked.Increment(ref _intentionalDisconnectEpoch);
        this.ReconnectSupervisor.CancelPendingReconnect();
    }

    /// <summary>
    /// Consumes (reads and clears) the intentional-disconnect flag. Used by
    /// <see cref="Internal.ReconnectSupervisor"/> to decide whether an <c>OnDisconnected</c>
    /// raise should start a reconnect loop.
    /// </summary>
    internal bool ConsumeIntentionalDisconnect() => Interlocked.Exchange(ref _intentionalDisconnect, 0) == 1;

    /// <summary>
    /// Gets a counter that advances on every application-initiated disconnect. Unlike the consumable flag,
    /// it is never cleared, so <see cref="Internal.ReconnectSupervisor"/> can tell that a disconnect was
    /// issued during its backoff even when no socket was live and <c>DisconnectAsync()</c> already consumed the flag.
    /// </summary>
    internal long IntentionalDisconnectEpoch => Volatile.Read(ref _intentionalDisconnectEpoch);

    /// <summary>
    /// Gets a value indicating whether public <see cref="OnDisconnected"/> notifications are currently
    /// suppressed during an internal transition (such as resume-to-handshake fallback).
    /// </summary>
    internal bool IsDisconnectSuppressed => Volatile.Read(ref _suppressDisconnectCount) > 0;

    internal void EnterSuppressDisconnect() => Interlocked.Increment(ref _suppressDisconnectCount);

    internal void ExitSuppressDisconnect() => Interlocked.Decrement(ref _suppressDisconnectCount);

    internal void EnterDeferReady() => Interlocked.Increment(ref _deferReadyCount);

    internal void ExitDeferReady() => Interlocked.Decrement(ref _deferReadyCount);

    internal void EnterNegotiation() => Interlocked.Increment(ref _negotiationDepth);

    internal void ExitNegotiation() => Interlocked.Decrement(ref _negotiationDepth);

    /// <summary>
    /// Signals that the session has completed its handshake or session resume and is ready for
    /// application-level traffic. Also starts/refreshes the keepalive monitor when configured.
    /// </summary>
    internal void NotifyReady()
    {
        this.StartKeepAliveIfEnabled();

        if (Volatile.Read(ref _deferReadyCount) == 0)
        {
            this.DispatchEvent(this.OnReady);
        }
    }

    /// <summary>
    /// Invokes <paramref name="action"/> via <see cref="Options.TransportOptions.Dispatcher"/> when a custom
    /// dispatcher is configured, or runs it inline otherwise.
    /// </summary>
    private protected void DispatchToThread(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (this.Options.Dispatcher is { } dispatcher and not InlineDispatcher)
        {
            dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    /// <summary>
    /// Raises an <see cref="EventHandler"/> using <see cref="Options.TransportOptions.Dispatcher"/> when configured.
    /// </summary>
    private protected void DispatchEvent(EventHandler? handler)
    {
        if (handler is null)
        {
            return;
        }

        if (this.Options.Dispatcher is { } dispatcher and not InlineDispatcher)
        {
            dispatcher.Post(() => handler.Invoke(this, EventArgs.Empty));
        }
        else
        {
            handler.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Raises an <see cref="EventHandler{TEventArgs}"/> using <see cref="Options.TransportOptions.Dispatcher"/> when configured.
    /// </summary>
    private protected void DispatchEvent<TEventArgs>(EventHandler<TEventArgs>? handler, TEventArgs args)
    {
        if (handler is null)
        {
            return;
        }

        if (this.Options.Dispatcher is { } dispatcher and not InlineDispatcher)
        {
            dispatcher.Post(() => handler.Invoke(this, args));
        }
        else
        {
            handler.Invoke(this, args);
        }
    }

    /// <summary>
    /// Raises <see cref="OnDisconnected"/> while keeping <see cref="ReconnectSupervisor"/> synchronized on the caller thread.
    /// </summary>
    private protected void RaiseDisconnected(EventHandler<Exception>? handler, Exception error)
    {
        if (this.SupportsAutoReconnect)
        {
            this.ReconnectSupervisor.HandleTransportDisconnected(error);
        }

        this.DispatchEvent(handler, error);
    }

    /// <summary>
    /// Runs every handler subscribed to an <c>OnMessageAsync</c> event for <paramref name="lease"/>, on the dispatcher.
    /// The lease stays alive until the last handler's task has finished, and a handler's failure (thrown or faulted)
    /// is reported through <paramref name="onError"/> without stopping the other handlers.
    /// </summary>
    private protected void DispatchAsyncMessage(Func<ReadOnlyMemory<byte>, Task>? handler, [Borrowed] IBufferLease lease, EventHandler<Exception>? onError)
    {
        if (handler is null)
        {
            return;
        }

        lease.Retain();
        try
        {
            this.DispatchToThread(() => this.RUN_ASYNC_MESSAGE_HANDLERS(handler, lease, onError));
        }
        catch
        {
            // The dispatcher refused the work item, so nothing will release the reference taken for it.
            lease.Dispose();
            throw;
        }
    }

    private void RUN_ASYNC_MESSAGE_HANDLERS(Func<ReadOnlyMemory<byte>, Task> handler, IBufferLease lease, EventHandler<Exception>? onError)
    {
        try
        {
            // Invoked one by one: invoking the multicast delegate returns only the last handler's task, so a slower
            // earlier handler would still be reading the buffer after it went back to the pool.
            foreach (Delegate subscriber in handler.GetInvocationList())
            {
                Task task;
                try
                {
                    task = ((Func<ReadOnlyMemory<byte>, Task>)subscriber)(lease.Memory);
                }
                catch (Exception ex) when (Nalix.Abstractions.Exceptions.ExceptionClassifier.IsNonFatal(ex))
                {
                    this.DispatchEvent(onError, ex);
                    continue;
                }

                if (task.IsCompletedSuccessfully)
                {
                    continue;
                }

                lease.Retain();
                _ = task.ContinueWith(static (completed, state) =>
                {
                    (TransportSession self, IBufferLease retained, EventHandler<Exception>? errorHandler) =
                        ((TransportSession, IBufferLease, EventHandler<Exception>?))state!;
                    try
                    {
                        if (completed.Exception?.GetBaseException() is Exception ex)
                        {
                            self.DispatchEvent(errorHandler, ex);
                        }
                    }
                    finally
                    {
                        retained.Dispose();
                    }
                }, (this, lease, onError), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        finally
        {
            lease.Dispose();
        }
    }

    /// <summary>
    /// Raises <see cref="OnMessageReceived"/>, retaining <paramref name="lease"/> across thread dispatch if needed.
    /// </summary>
    private protected void DispatchLeaseEvent(EventHandler<IBufferLease>? handler, [Borrowed] IBufferLease lease)
    {
        if (handler is null)
        {
            return;
        }

        if (this.Options.Dispatcher is { } dispatcher and not InlineDispatcher)
        {
            lease.Retain();
            try
            {
                dispatcher.Post(() =>
                {
                    try
                    {
                        handler.Invoke(this, lease);
                    }
                    finally
                    {
                        lease.Dispose();
                    }
                });
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        else
        {
            handler.Invoke(this, lease);
        }
    }

    /// <summary>
    /// Serializes <paramref name="packet"/> into a newly rented lease. If serialization throws, the lease is returned to
    /// the pool before the exception propagates, since no sender ever took ownership of it.
    /// </summary>
    /// <param name="packet">The packet to serialize.</param>
    /// <returns>A lease holding the serialized packet; the caller owns it.</returns>
    internal static BufferLease SerializeToLease(IPacket packet)
    {
        BufferLease lease = BufferLease.Rent(packet.Length);
        try
        {
            lease.CommitLength(packet.Serialize(lease.SpanFull));
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reconnects the underlying socket during a failed-resume fallback without invoking the
    /// public <see cref="DisconnectAsync"/> path or emitting spurious <see cref="OnDisconnected"/>
    /// / duplicate <see cref="OnConnected"/> events.
    /// </summary>
    internal virtual Task ReconnectForResumeFallbackAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
        => this.ConnectAsync(host, port, ct);

    internal void StartKeepAliveIfEnabled()
    {
        if (this.Options.KeepAliveIntervalMillis <= 0 || !this.IsConnected)
        {
            return;
        }

        CancellationTokenSource? previous;
        CancellationTokenSource next = new();
        lock (_keepAliveLock)
        {
            previous = _keepAliveCts;
            _keepAliveCts = next;
        }

        if (previous is not null)
        {
            try
            {
#pragma warning disable CA1849
                previous.Cancel();
#pragma warning restore CA1849
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                previous.Dispose();
            }
        }

        _ = this.KeepAliveLoopAsync(next);
    }

    internal void StopKeepAlive()
    {
        CancellationTokenSource? previous;
        lock (_keepAliveLock)
        {
            previous = _keepAliveCts;
            _keepAliveCts = null;
        }

        if (previous is not null)
        {
            try
            {
#pragma warning disable CA1849
                previous.Cancel();
#pragma warning restore CA1849
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                previous.Dispose();
            }
        }
    }

    private async Task KeepAliveLoopAsync(CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        int consecutiveMisses = 0;

        try
        {
            while (!ct.IsCancellationRequested && this.IsConnected)
            {
                int intervalMs = this.Options.KeepAliveIntervalMillis;
                if (intervalMs <= 0)
                {
                    break;
                }

                await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || !this.IsConnected)
                {
                    break;
                }

                if (Volatile.Read(ref _negotiationDepth) > 0)
                {
                    continue;
                }

                try
                {
                    int timeoutMs = Math.Max(100, this.Options.KeepAliveTimeoutMillis);
                    _ = await Extensions.PingExtensions.PingAsync(this, timeoutMs, ct).ConfigureAwait(false);
                    consecutiveMisses = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (Nalix.Abstractions.Exceptions.ExceptionClassifier.IsNonFatal(ex))
                {
                    consecutiveMisses++;
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.KeepAlive.Missed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.KeepAlive.Missed, new DiagnosticLog("SDK.TransportSession:KeepAlive", $"pong-missed misses={consecutiveMisses} threshold={Math.Max(1, this.Options.KeepAliveMissThreshold)}", ex));
                    }
                    int threshold = Math.Max(1, this.Options.KeepAliveMissThreshold);
                    if (consecutiveMisses >= threshold && !ct.IsCancellationRequested && this.IsConnected)
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.KeepAlive.Failed))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.KeepAlive.Failed, new DiagnosticLog("SDK.TransportSession:KeepAlive", $"keepalive-failed misses={consecutiveMisses}"));
                        }
                        await this.FaultFromKeepAliveAsync(
                            new Nalix.Abstractions.Exceptions.NetworkException(
                                $"Keepalive failed after {consecutiveMisses} missed PONG response(s): {ex.Message}", ex)).ConfigureAwait(false);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Tears down the active transport as an unexpected fault when keepalive probes fail,
    /// allowing <see cref="ReconnectSupervisor"/> to recover the session.
    /// </summary>
    private protected virtual Task FaultFromKeepAliveAsync(Exception ex) => Task.CompletedTask;

    /// <summary>
    /// Gets whether a SESSION_REKEY sent on this transport is guaranteed to reach the server in order (TCP, WebSocket).
    /// The server switches keys as soon as it reads the request, so once it is written the new key is in effect on both
    /// sides even if the acknowledgement is late. Over a datagram session the server ignores the request.
    /// </summary>
    internal virtual bool DeliversRekeyReliably => false;

    /// <summary>
    /// Sends <paramref name="packet"/> and then runs <paramref name="afterWrite"/>. Reliable transports override this to
    /// run <paramref name="afterWrite"/> under their send lock, so no other frame is encrypted between the packet and
    /// the key switch.
    /// </summary>
    internal virtual async Task SendThenSwitchAsync(IPacket packet, Action afterWrite, CancellationToken ct)
    {
        await this.SendAsync(packet, ct).ConfigureAwait(false);
        afterWrite();
    }

    /// <summary>
    /// Reserves the next outbound <c>SequenceId</c> from this session's counter.
    /// The value <c>0</c> (meaning "unset") is skipped when the counter wraps.
    /// </summary>
    /// <returns>A non-zero sequence id that no other caller of this session has been handed since the last wrap.</returns>
    public ushort NextSequenceId()
    {
        ushort seq;
        do
        {
            seq = unchecked((ushort)Interlocked.Increment(ref _outboundSeq));
        }
        while (seq == 0);

        return seq;
    }

    private static readonly ConditionalWeakTable<IPacket, AutoStampedSequence> s_autoStampedSequences = new();

    private sealed class AutoStampedSequence
    {
        public ushort Value;
    }

    /// <summary>
    /// Stamps <paramref name="packet"/>'s <c>Header.SequenceId</c> from <see cref="NextSequenceId"/> if it is
    /// <c>0</c>, and returns the value the packet carries afterwards. Idempotent: a packet that already carries a
    /// non-zero SequenceId is left untouched, so the returned value is the one <c>SendAsync</c> will send with.
    /// Called by concrete sessions from their <c>SendAsync(IPacket, ...)</c> override, before serialization.
    /// </summary>
    /// <param name="packet">The packet to stamp.</param>
    /// <returns>The packet's <c>SequenceId</c> after stamping.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="packet"/> is <see langword="null"/>.</exception>
    public ushort StampSequenceId(IPacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        PacketHeader header = packet.Header;
        if (header.SequenceId != 0)
        {
            return header.SequenceId;
        }

        ushort seq = this.NextSequenceId();
        header.SequenceId = seq;
        packet.Header = header;
        s_autoStampedSequences.GetOrCreateValue(packet).Value = seq;
        return seq;
    }

    /// <summary>
    /// Stamps a fresh <c>Header.SequenceId</c> when <paramref name="packet"/> has <c>SequenceId == 0</c>
    /// or still carries a value previously auto-stamped by the SDK. Explicit caller-assigned IDs are preserved.
    /// </summary>
    internal ushort StampSequenceIdForOperation(IPacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        PacketHeader header = packet.Header;
        if (header.SequenceId != 0 &&
            (!s_autoStampedSequences.TryGetValue(packet, out AutoStampedSequence? stamped) ||
             stamped.Value != header.SequenceId))
        {
            return header.SequenceId;
        }

        ushort seq = this.NextSequenceId();
        header.SequenceId = seq;
        packet.Header = header;
        s_autoStampedSequences.GetOrCreateValue(packet).Value = seq;
        return seq;
    }

    /// <summary>
    /// Awaits until the session is connected and, if a fresh handshake occurred, re-authenticated.
    /// Completes immediately if the session is already connected and no reconnect is in flight.
    /// </summary>
    /// <param name="ct">The token to observe while waiting.</param>
    /// <exception cref="TimeoutException">Auto-reconnect exhausted its configured attempts.</exception>
    public Task WaitUntilReadyAsync(CancellationToken ct = default)
        => this.SupportsAutoReconnect ? this.ReconnectSupervisor.ReadyAsync(ct) : Task.CompletedTask;

    #endregion Properties

    #region Events

    /// <summary>
    /// Occurs when the session establishes a connection.
    /// </summary>
    public abstract event EventHandler? OnConnected;

    /// <summary>
    /// Occurs when the session has completed its handshake or session resume and is ready for
    /// application-level traffic. Fired on all connection paths, including automatic reconnects.
    /// </summary>
    public event EventHandler? OnReady;

    /// <summary>
    /// Occurs when the session disconnects.
    /// </summary>
    public abstract event EventHandler<Exception>? OnDisconnected;

    /// <summary>
    /// Occurs when a message is received from the remote endpoint.
    /// The lease is owned by the transport and will be disposed after the event returns;
    /// handlers must call <see cref="IBufferLease.Retain"/> if they need to keep it.
    /// </summary>
    public abstract event EventHandler<IBufferLease>? OnMessageReceived;

    /// <summary>
    /// Occurs when a transport-level error is encountered.
    /// </summary>
    public abstract event EventHandler<Exception>? OnError;

    #endregion Events

    #region Methods

    /// <summary>
    /// Asynchronously connects to the configured remote endpoint.
    /// </summary>
    /// <param name="host">The target host name or address. If <see langword="null"/> or empty, the configured default is used.</param>
    /// <param name="port">The target port. If <see langword="null"/>, the configured default is used.</param>
    /// <param name="ct">The token to observe while connecting.</param>
    public abstract Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default);

    /// <summary>
    /// Asynchronously disconnects from the remote endpoint.
    /// </summary>
    public abstract Task DisconnectAsync();

    /// <summary>
    /// Asynchronously sends a packet to the remote endpoint.
    /// </summary>
    /// <param name="packet">The packet to send.</param>
    /// <param name="ct">The token to observe while sending.</param>
    public abstract Task SendAsync(IPacket packet, CancellationToken ct = default);

    /// <summary>
    /// Asynchronously sends raw binary data to the remote endpoint.
    /// </summary>
    /// <param name="packet">The packet to send.</param>
    /// <param name="encrypt">A value that overrides the default encryption behavior.</param>
    /// <param name="ct">The token to observe while sending.</param>
    public abstract Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default);

    /// <summary>
    /// Asynchronously sends raw binary data to the remote endpoint.
    /// </summary>
    /// <param name="payload">The payload to send.</param>
    /// <param name="encrypt">A value that overrides the default encryption behavior.</param>
    /// <param name="ct">The token to observe while sending.</param>
    public abstract Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default);

    /// <summary>
    /// Resets the sequence counters for both send and receive directions.
    /// This should be called immediately after a successful key rotation (e.g., SessionRekey).
    /// </summary>
    public abstract void ResetSequenceCounters();

    /// <summary>
    /// Releases all resources used by the session.
    /// </summary>
    public void Dispose()
    {
        this.Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases managed and unmanaged resources used by the session.
    /// </summary>
    /// <param name="disposing"><see langword="true"/> when called from <see cref="Dispose()"/>.</param>
    protected abstract void Dispose(bool disposing);

    /// <summary>
    /// Disconnects gracefully, waiting until the transport and its receive loop have shut down, then releases all
    /// resources. Unlike <see cref="Dispose()"/>, which starts the disconnect and returns, this completes only after
    /// the session is fully closed. Safe to call more than once and together with <see cref="Dispose()"/>; the
    /// disconnect is application-initiated, so it never starts an auto-reconnect.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await this.DisposeAsyncCore().ConfigureAwait(false);
        }
        catch (Exception ex) when (Nalix.Abstractions.Exceptions.ExceptionClassifier.IsNonFatal(ex))
        {
            // A disconnect that fails while closing must not prevent the resources from being released.
        }

        this.Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Performs the asynchronous part of <see cref="DisposeAsync"/>: closes the transport and waits for it to stop.
    /// The default calls <see cref="DisconnectAsync"/>.
    /// </summary>
    protected virtual ValueTask DisposeAsyncCore() => new(this.DisconnectAsync());

    #endregion Methods
}
