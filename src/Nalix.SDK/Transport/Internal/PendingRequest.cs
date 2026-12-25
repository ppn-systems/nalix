// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Extensions;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// Non-generic observer contract used by <see cref="TransportSession"/>'s internal pending-request
/// dispatch table to avoid multicast event delegate allocations on the request-response hot path.
/// </summary>
internal interface IPendingRequestObserver
{
    /// <summary>Gets the expected wire opcode for this pending request.</summary>
    ushort OpCode { get; }

    /// <summary>Gets a value indicating whether this request also wants the server's <c>SYSTEM_DIRECTIVE</c> frames.</summary>
    bool AcceptsDirective { get; }

    /// <summary>
    /// Gets which use of a pooled observer is current. A callback belongs to the use that was current when the observer
    /// registered, so whoever calls it keeps that number and hands it back, however late the call comes.
    /// </summary>
    int CurrentUse { get; }

    /// <summary>Invoked synchronously by the session when an inbound frame with matching opcode arrives.</summary>
    void OnMessageReceived([Borrowed] IBufferLease buffer, int use);

    /// <summary>Invoked synchronously by the session when the underlying transport disconnects.</summary>
    void OnDisconnected(Exception error, int use);
}

/// <summary>
/// One in-flight request-response exchange: it watches the session's inbound stream for the first
/// packet of <typeparamref name="TPkt"/> that satisfies a predicate, and completes when that packet
/// arrives, when the session drops, or when the caller's timeout expires.
/// </summary>
/// <typeparam name="TPkt">The response packet type.</typeparam>
#pragma warning disable CA1001 // PendingRequest<TPkt> is a process-lifetime pooled object whose Timer is reused across requests.
internal sealed class PendingRequest<TPkt> : IValueTaskSource<TPkt>, IPendingRequestObserver
    where TPkt : class, IPacket, IPacketStaticOpcode
{
    private const int MaxPooled = 64;

    private static readonly ConcurrentQueue<PendingRequest<TPkt>> s_pool = new();
    private static readonly TimerCallback s_timeoutCallback = static state => ((PendingRequest<TPkt>)state!).OnTimeout();
    private static readonly Action<object?> s_cancelCallback = static state => ((PendingRequest<TPkt>)state!).OnCanceled();

    private ManualResetValueTaskSourceCore<TPkt> _core;
    private readonly Timer _timeoutTimer;
    private CancellationTokenRegistration _ctRegistration;
    private CancellationToken _ct;
    private int _timeoutMs;

    private ITransportSession? _session;
    private PendingRequestTable? _directTable;
    private Func<TPkt, bool>? _predicate;
    private ushort _opcode;

    // Non-zero when the reply is matched by SequenceId. Checked on the raw header before deserializing, so a frame
    // meant for another pending request of the same opcode costs a header read instead of a full deserialization.
    private ushort _expectedSequenceId;

    // Non-zero when a FAIL directive carrying this sequence id rejects the request (opt-in fail-fast).
    private ushort _rejectSequenceId;
    private ushort _requestOpCode;

    // Set only when the session is a custom/mock ITransportSession that does not participate in TransportSession's
    // direct pending-request table.
    private EventWatch? _eventWatch;

    private int _subscribed;

    // High 32 bits: which use of this pooled instance is current (bumped on every Rent and Return).
    // Bit 0: that use is settled. Settling is a compare-and-swap from (the use the caller observed, not settled),
    // so a callback that began for a previous use (a timer queued before Return, a frame dispatched before a
    // re-Rent) can never settle the next one: a separate generation check followed by an exchange left a window
    // in which a stale timeout settled a freshly rented request.
    private long _status;

    // Environment.TickCount64 at which the current use times out; 0 when no timer is armed. A stale
    // timer callback (queued before Return, run after a re-Rent) fires before the new deadline.
    private long _deadline;

    private PendingRequest()
    {
        _core.RunContinuationsAsynchronously = true;
        _timeoutTimer = new Timer(s_timeoutCallback, this, Timeout.Infinite, Timeout.Infinite);
    }

    /// <inheritdoc/>
    public ushort OpCode => _opcode;

    /// <inheritdoc/>
    public bool AcceptsDirective => _rejectSequenceId != 0;

    /// <summary>
    /// Rents a pooled instance (or allocates one if the pool is empty) and binds it to
    /// <paramref name="session"/> and <paramref name="predicate"/> for one request.
    /// </summary>
    internal static PendingRequest<TPkt> Rent(ITransportSession session, Func<TPkt, bool> predicate, ushort expectedSequenceId = 0, ushort rejectSequenceId = 0, ushort requestOpCode = 0)
    {
        if (!s_pool.TryDequeue(out PendingRequest<TPkt>? pending))
        {
            pending = new PendingRequest<TPkt>();
        }

        pending._deadline = 0;
        Volatile.Write(ref pending._status, OpenStatus(pending.CurrentUse + 1));
        pending._session = session;
        pending._directTable = session.GetDirectPendingRequests();
        pending._predicate = predicate;
        pending._opcode = TPkt.StaticOpCode;
        pending._expectedSequenceId = expectedSequenceId;
        pending._rejectSequenceId = rejectSequenceId;
        pending._requestOpCode = requestOpCode;
        pending._subscribed = 0;
        pending._timeoutMs = 0;
        pending._ct = default;

        return pending;
    }

    /// <summary>
    /// Clears per-request state, resets the <see cref="ManualResetValueTaskSourceCore{TResult}"/>,
    /// and returns the instance to the pool for reuse.
    /// </summary>
    internal void Return(bool wasAwaited)
    {
        // Move to the next use, settled: from here no callback of the use being returned can settle anything.
        // The timer of a settled request is disarmed here and nowhere else: a callback that fires in between is refused.
        bool settled = (Interlocked.Exchange(ref _status, OpenStatus(this.CurrentUse + 1) | 1) & 1) != 0;
        Volatile.Write(ref _deadline, 0);
        this.Unsubscribe();
        _ = _timeoutTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _ctRegistration.Dispose();
        _ctRegistration = default;

        if (!wasAwaited)
        {
            if (!settled)
            {
                _session = null;
                _directTable = null;
                _predicate = null;
                _ct = default;

                if (s_pool.Count < MaxPooled)
                {
                    s_pool.Enqueue(this);
                }

                return;
            }

            ValueTaskSourceStatus status = _core.GetStatus(_core.Version);
            if (status == ValueTaskSourceStatus.Pending)
            {
                // Another thread won the settle but has not completed the source yet. Resetting and pooling now
                // would let its late SetResult/SetException complete the next rental with this use's outcome,
                // so leave this instance to that thread and the GC instead of reusing it.
                return;
            }

            if (status == ValueTaskSourceStatus.Succeeded)
            {
                TPkt unclaimed = _core.GetResult(_core.Version);
                if (unclaimed is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }

        _core.Reset();
        _session = null;
        _directTable = null;
        _predicate = null;
        _ct = default;

        if (s_pool.Count < MaxPooled)
        {
            s_pool.Enqueue(this);
        }
    }

    /// <summary>Starts watching the session's inbound stream.</summary>
    internal void Subscribe()
    {
        _subscribed = 1;
        if (_directTable is not null)
        {
            _directTable.Register(this);
        }
        else
        {
            _eventWatch = new EventWatch(this, this.CurrentUse);
            _session!.OnMessageReceived += _eventWatch.OnMessageReceived;
            _session.OnDisconnected += _eventWatch.OnDisconnected;
        }
    }

    /// <summary>Stops watching. Safe to call more than once.</summary>
    internal void Unsubscribe()
    {
        if (Interlocked.Exchange(ref _subscribed, 0) == 0)
        {
            return;
        }

        if (_directTable is not null)
        {
            _directTable.Unregister(this);
        }
        else if (_session is not null)
        {
            _session.OnMessageReceived -= _eventWatch!.OnMessageReceived;
            _session.OnDisconnected -= _eventWatch.OnDisconnected;
        }
    }

    /// <summary>
    /// Arms timeout and cancellation (when not already settled) and returns a zero-allocation
    /// <see cref="ValueTask{TPkt}"/> backed directly by this pooled instance.
    /// </summary>
    internal ValueTask<TPkt> WaitAsync(int timeoutMs, CancellationToken ct)
    {
        if (this.IsSettled)
        {
            return new ValueTask<TPkt>(this, _core.Version);
        }

        _timeoutMs = timeoutMs;
        _ct = ct;

        if (ct.CanBeCanceled)
        {
            if (ct.IsCancellationRequested)
            {
                this.OnCanceled();
                return new ValueTask<TPkt>(this, _core.Version);
            }

            _ctRegistration = ct.UnsafeRegister(s_cancelCallback, this);
        }

        if (timeoutMs > 0 && !this.IsSettled)
        {
            Volatile.Write(ref _deadline, System.Environment.TickCount64 + timeoutMs);
            _ = _timeoutTimer.Change(timeoutMs, Timeout.Infinite);
        }

        return new ValueTask<TPkt>(this, _core.Version);
    }

    /// <summary>Faults the exchange, unless it has already settled.</summary>
    internal void TrySetException(Exception error) => this.TrySetException(error, this.CurrentUse);

    private void TrySetException(Exception error, int use)
    {
        if (this.TrySettle(use))
        {
            this.Unsubscribe();
            _core.SetException(error);
        }
    }

    private void OnTimeout()
    {
        // Timer.Change(Infinite) cannot cancel a callback that is already queued, so this may run for a
        // previous use of the pooled instance (deadline not reached yet) or after the request settled
        // (deadline cleared). A callback that fires early relative to our clock (timer granularity differs
        // between platforms) must never lose the timeout, so re-arm for the remaining time instead of dropping it.
        int use = this.CurrentUse;
        long deadline = Volatile.Read(ref _deadline);
        if (deadline == 0)
        {
            return;
        }

        if (deadline > System.Environment.TickCount64)
        {
            if (!this.IsSettled)
            {
                this.ArmTimer(deadline);
            }

            return;
        }

        if (this.TrySettle(use))
        {
            int timeoutMs = _timeoutMs;
            this.Unsubscribe();
            _core.SetException(new TimeoutException($"No {typeof(TPkt).Name} received within {timeoutMs} ms."));
        }
    }

    /// <summary>
    /// Arms the timer for <paramref name="deadline"/>, and again for as long as the current use has another one: a
    /// callback that read the deadline of an earlier use may arrive here after a later use armed the timer itself.
    /// </summary>
    private void ArmTimer(long deadline)
    {
        while (deadline != 0)
        {
            _ = _timeoutTimer.Change(Math.Max(0, deadline - System.Environment.TickCount64), Timeout.Infinite);

            long armed = deadline;
            deadline = Volatile.Read(ref _deadline);
            if (deadline == armed)
            {
                return;
            }
        }
    }

    private void OnCanceled()
    {
        if (this.TrySettle(this.CurrentUse))
        {
            CancellationToken ct = _ct;
            this.Unsubscribe();
            _core.SetException(new OperationCanceledException(ct));
        }
    }

    /// <summary>Hands a frame to the current use, for callers that hold the request themselves.</summary>
    internal void OnMessageReceived([Borrowed] IBufferLease buffer) => this.OnMessageReceived(buffer, this.CurrentUse);

    /// <inheritdoc/>
    // Not inlined: the JIT would copy all of it, with its exception regions, into the dispatch loop, which is slower.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void OnMessageReceived([Borrowed] IBufferLease buffer, int use)
    {
        // The session owns the lease and disposes it after this returns; never dispose it here.
        if (buffer.Length < PacketConstants.HeaderSize)
        {
            return;
        }

        // The session invokes observers outside its lock, so this request may have been returned and re-rented since,
        // or be so while the predicate runs. Predicate first, use second: a use that is still current then vouches
        // for the predicate, and settling checks it once more.
        Func<TPkt, bool>? predicate = Volatile.Read(ref _predicate);
        if (predicate is null || use != this.CurrentUse)
        {
            return;
        }

        ref readonly PacketHeader header = ref buffer.Span.AsHeaderRef();
        if (header.OpCode != _opcode)
        {
            if (header.OpCode == Directive.StaticOpCode && _rejectSequenceId != 0)
            {
                this.TryReject(buffer, in header, use);
            }

            return;
        }

        if (_expectedSequenceId != 0 && header.SequenceId != _expectedSequenceId)
        {
            return;
        }

        try
        {
            IPacket packet = PacketRegistry.Deserialize(buffer.Span);
            packet.Header = header;

            bool delivered = false;

            try
            {
                if (packet is not TPkt typed)
                {
                    return;
                }

                bool matches;

                try
                {
                    matches = predicate(typed);
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    this.TrySetException(ex, use);
                    return;
                }

                if (!matches)
                {
                    return;
                }

                // Only the first arriving thread hands the packet to the caller; the caller then
                // owns it, which is why it is not disposed on this path.
                if (!this.TrySettle(use))
                {
                    return;
                }

                delivered = true;
                this.Unsubscribe();

                _core.SetResult(typed);
            }
            finally
            {
                if (!delivered && packet is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Requests.InboundFrameFailed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Requests.InboundFrameFailed, new DiagnosticLog("SDK.PendingRequest:OnMessageReceived", $"inbound-frame-failed type={typeof(TPkt).Name} opcode={_opcode}", ex));
            }
        }
    }

    /// <summary>
    /// Fails this request when <paramref name="buffer"/> is a FAIL directive for its sequence id (and, when the
    /// directive names an opcode, for the opcode of the request).
    /// </summary>
    private void TryReject([Borrowed] IBufferLease buffer, ref readonly PacketHeader header, int use)
    {
        if (header.SequenceId != _rejectSequenceId)
        {
            return;
        }

        try
        {
            if (RequestRefusal.Read(buffer.Span, in header, _requestOpCode) is { } refusal)
            {
                this.TrySetException(refusal, use);
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Requests.InboundFrameFailed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Requests.InboundFrameFailed, new DiagnosticLog("SDK.PendingRequest:TryReject", $"inbound-directive-failed type={typeof(TPkt).Name}", ex));
            }
        }
    }

    /// <inheritdoc/>
    public void OnDisconnected(Exception error, int use)
        => this.TrySetException(
            new NetworkException(
                $"Disconnected while waiting for {typeof(TPkt).Name}.",
                error ?? new InvalidOperationException("The transport session was disconnected.")),
            use);

    /// <inheritdoc/>
    int IPendingRequestObserver.CurrentUse => this.CurrentUse;

    private int CurrentUse => (int)(Volatile.Read(ref _status) >>> 32);

    private bool IsSettled => (Volatile.Read(ref _status) & 1) != 0;

    private static long OpenStatus(int use) => (long)((ulong)(uint)use << 32);

    /// <summary>Settles <paramref name="use"/> if it is still current and not settled yet.</summary>
    private bool TrySettle(int use)
    {
        long open = OpenStatus(use);
        return Interlocked.CompareExchange(ref _status, open | 1, open) == open;
    }

    /// <inheritdoc/>
    TPkt IValueTaskSource<TPkt>.GetResult(short token) => _core.GetResult(token);

    /// <inheritdoc/>
    ValueTaskSourceStatus IValueTaskSource<TPkt>.GetStatus(short token) => _core.GetStatus(token);

    /// <inheritdoc/>
    void IValueTaskSource<TPkt>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
        => _core.OnCompleted(continuation, state, token, flags);

    /// <summary>
    /// Watches a session's events for one use of a request. A list of handlers the session captured before they were
    /// removed still calls this object, which knows the use it was made for.
    /// </summary>
    private sealed class EventWatch(PendingRequest<TPkt> request, int use)
    {
        internal void OnMessageReceived(object? _, [Borrowed] IBufferLease buffer) => request.OnMessageReceived(buffer, use);

        internal void OnDisconnected(object? _, Exception error) => request.OnDisconnected(error, use);
    }
}
#pragma warning restore CA1001
