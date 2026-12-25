// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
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
        _events = new Internal.SessionEventDispatcher(this);
        this.KeepAlive = new Internal.KeepAliveMonitor(this);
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
    private object? _faultedSocket;
    private readonly Internal.SessionEventDispatcher _events;

    /// <summary>
    /// Gets a value indicating whether this session dispatches inbound frames and disconnect
    /// notifications directly to the internal pending-request table without allocating multicast
    /// event delegates.
    /// </summary>
    internal virtual bool HasDirectPendingDispatch => false;

    /// <summary>
    /// Gets the requests waiting for a reply on this session. Only fed by sessions whose
    /// <see cref="HasDirectPendingDispatch"/> is <see langword="true"/>.
    /// </summary>
    internal Internal.PendingRequestTable PendingRequests { get; } = new();

    internal void DispatchPendingMessage([Borrowed] IBufferLease lease) => this.PendingRequests.DispatchMessage(lease);

    internal void DispatchPendingDisconnect(Exception error) => this.PendingRequests.DispatchDisconnect(error);

    internal virtual bool SupportsAutoReconnect => true;

    private ConnectEndpoint? _lastConnectEndpoint;

    /// <summary>
    /// Gets the host the session last connected to, so auto-reconnect dials it again; <see langword="null"/>
    /// before the first connect, which leaves the configured endpoint in force.
    /// </summary>
    internal string? LastConnectHost => Volatile.Read(ref _lastConnectEndpoint)?.Host;

    /// <summary>
    /// Gets the port the session last connected to; see <see cref="LastConnectHost"/>.
    /// </summary>
    internal ushort? LastConnectPort => Volatile.Read(ref _lastConnectEndpoint)?.Port;

    /// <summary>
    /// Records the endpoint of a connect attempt. A session connected with an explicit host and port must
    /// reconnect to that endpoint, not to the one in its options.
    /// </summary>
    internal void RememberConnectEndpoint(string host, ushort port)
        => Volatile.Write(ref _lastConnectEndpoint, new ConnectEndpoint(host, port));

    private sealed record ConnectEndpoint(string Host, ushort Port);

    /// <summary>
    /// Gets the reconnect supervisor for this session. Always created in the constructor so
    /// <see cref="OnDisconnected"/> is subscribed from the start and <see cref="WaitUntilReadyAsync"/>
    /// observes any in-flight reconnect even if <see cref="Options.TransportOptions.AutoReconnectEnabled"/>
    /// is toggled dynamically.
    /// </summary>
    internal Internal.ReconnectSupervisor ReconnectSupervisor { get; }

    /// <summary>
    /// Gets the monitor that pings the server while the session is connected and faults it when replies stop.
    /// </summary>
    internal Internal.KeepAliveMonitor KeepAlive { get; }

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

    /// <summary>Gets whether a handshake or resume is in progress, during which keep-alive probes are held back.</summary>
    internal bool IsNegotiating => Volatile.Read(ref _negotiationDepth) > 0;

    internal void EnterNegotiation() => Interlocked.Increment(ref _negotiationDepth);

    internal void ExitNegotiation() => Interlocked.Decrement(ref _negotiationDepth);

    /// <summary>
    /// Signals that the session has completed its handshake or session resume and is ready for
    /// application-level traffic. Also starts/refreshes the keepalive monitor when configured.
    /// </summary>
    internal void NotifyReady()
    {
        this.KeepAlive.StartIfEnabled();

        if (Volatile.Read(ref _deferReadyCount) == 0)
        {
            this.DispatchEvent(this.OnReady);
        }
    }

    /// <summary>
    /// Raises an <see cref="EventHandler"/> using <see cref="Options.TransportOptions.Dispatcher"/> when configured.
    /// </summary>
    private protected void DispatchEvent(EventHandler? handler) => _events.Raise(handler);

    /// <summary>
    /// Raises an <see cref="EventHandler{TEventArgs}"/> using <see cref="Options.TransportOptions.Dispatcher"/> when configured.
    /// </summary>
    private protected void DispatchEvent<TEventArgs>(EventHandler<TEventArgs>? handler, TEventArgs args) => _events.Raise(handler, args);

    /// <inheritdoc cref="Internal.SessionEventDispatcher.RaiseWithLease"/>
    private protected void DispatchLeaseEvent(EventHandler<IBufferLease>? handler, [Borrowed] IBufferLease lease)
        => _events.RaiseWithLease(handler, lease);

    /// <inheritdoc cref="Internal.SessionEventDispatcher.RunAsyncHandlers"/>
    private protected void DispatchAsyncMessage(Func<ReadOnlyMemory<byte>, Task>? handler, [Borrowed] IBufferLease lease, EventHandler<Exception>? onError)
        => _events.RunAsyncHandlers(handler, lease, onError);

    /// <summary>
    /// Raises <see cref="OnDisconnected"/> while keeping <see cref="ReconnectSupervisor"/> synchronized on the caller thread.
    /// </summary>
    /// <returns>What <see cref="ReportError"/> returns for it.</returns>
    private protected Exception? RaiseDisconnected(EventHandler<Exception>? handler, Exception error, Exception? thrown = null)
    {
        if (this.SupportsAutoReconnect)
        {
            this.ReconnectSupervisor.HandleTransportDisconnected(error);
        }

        return this.ReportError(handler, error, thrown);
    }

    /// <summary>
    /// Raises <see cref="OnError"/> and gives back what a handler threw, so that the caller first ends the connection
    /// and then lets the exception go on with <see cref="Rethrow"/>.
    /// </summary>
    /// <param name="handler">The subscribers of the event.</param>
    /// <param name="error">The error to report; nothing happens when it is <see langword="null"/>.</param>
    /// <param name="thrown">What a handler threw earlier in the same work; the first exception is the one that goes on.</param>
    private protected Exception? ReportError(EventHandler<Exception>? handler, Exception? error, Exception? thrown = null)
    {
        if (error is null)
        {
            return thrown;
        }

        try
        {
            this.DispatchEvent(handler, error);
            return thrown;
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            return thrown ?? ex;
        }
    }

    /// <summary>Throws <paramref name="thrown"/> with its own stack trace; does nothing when it is <see langword="null"/>.</summary>
    private protected static void Rethrow(Exception? thrown)
    {
        if (thrown is not null)
        {
            ExceptionDispatchInfo.Throw(thrown);
        }
    }

    /// <summary>
    /// Decides whether <paramref name="error"/> is reported and ends the connection it was met on. Only the first error
    /// of the current connection is: the reader and a writer meet the same broken connection at the same time.
    /// </summary>
    /// <param name="origin">The socket the error was met on, or <see langword="null"/> when it is not known.</param>
    /// <param name="current">The socket of the current connection.</param>
    /// <param name="error">The error.</param>
    /// <param name="source">The name the diagnostic event carries.</param>
    /// <remarks>
    /// After <see langword="true"/> nobody else ends the connection, so the caller has to, whatever a handler of the report does.
    /// It does not go through the public <see cref="DisconnectAsync"/>, which marks the disconnect as intended by the
    /// application and would suppress the auto-reconnect.
    /// </remarks>
    private protected bool TakeFault(object? origin, object? current, Exception error, string source)
    {
        if (origin is not null
            && (!ReferenceEquals(current, origin) || ReferenceEquals(Interlocked.Exchange(ref _faultedSocket, origin), origin)))
        {
            return false;
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.TransportError))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Session.TransportError, new DiagnosticLog(source, "transport-error", error));
        }

        return true;
    }

    /// <summary>
    /// Serializes <paramref name="packet"/> into a newly rented lease, with <see cref="BufferLease.TransportHeadroom"/>
    /// bytes free in front for a stream transport's length prefix. If serialization throws, the lease is returned to
    /// the pool before the exception propagates, since no sender ever took ownership of it.
    /// </summary>
    /// <param name="packet">The packet to serialize.</param>
    /// <returns>A lease holding the serialized packet; the caller owns it.</returns>
    internal static BufferLease SerializeToLease(IPacket packet)
    {
        BufferLease lease = BufferLease.Rent(packet.Length, zeroOnDispose: false, BufferLease.TransportHeadroom);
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

    /// <summary>
    /// Tears down the active transport as an unexpected fault when keepalive probes fail,
    /// allowing <see cref="ReconnectSupervisor"/> to recover the session.
    /// </summary>
    internal virtual Task FaultFromKeepAliveAsync(Exception ex) => Task.CompletedTask;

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
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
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
