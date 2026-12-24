// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Identity;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Environment.Configuration;
using Nalix.Environment.Memory;
using Nalix.Environment.Time;
using Nalix.Framework.Identifiers;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Connections;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Internal.Time;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Options;

namespace Nalix.Network.Connections;

/// <summary>
/// Represents a network connection that manages WebSocket communication, stream
/// transformation, and event handling.
/// </summary>
public sealed partial class WebSocketConnection :
    IConnection,
    IConnectionErrorTracked,
    IConnectionTrafficMetrics,
    IConnectionPendingPackets,
    IPooledConnectContextPool,
    IPooledEventArgsOwner,
    TimingWheel.ITimeoutTrackedConnection,
    ICloseSignaledConnection
{
    #region Fields

    private static readonly ObjectPoolManager s_pool;
    private static readonly TimingWheelOptions s_timingWheelOptions;
    private static readonly ConnectionGuardOptions s_limitOptions;
    private static readonly NetworkCallbackOptions s_callbackOptions;

    private ConnectionBacking? _backing;
    private readonly TimingWheel _timingWheel;
    private volatile bool _disposed;

    #endregion Fields

    #region Constructor

    static WebSocketConnection()
    {
        s_pool = ObjectPoolManager.Shared;

        s_limitOptions = ConfigurationManager.Instance.Get<ConnectionGuardOptions>();
        s_timingWheelOptions = ConfigurationManager.Instance.Get<TimingWheelOptions>();
        s_callbackOptions = ConfigurationManager.Instance.Get<NetworkCallbackOptions>();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="WebSocketConnection"/> class.
    /// </summary>
    /// <param name="webSocket">The underlying WebSocket instance.</param>
    /// <param name="remoteEndPoint">The remote endpoint of the client.</param>
    /// <param name="packetClassifier">The opcode extractor for classifying incoming packets.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="webSocket"/> is null.</exception>
    public WebSocketConnection(WebSocket webSocket, IOpCodeExtractor packetClassifier, EndPoint remoteEndPoint)
        : this(webSocket, packetClassifier, remoteEndPoint, timingWheel: null)
    {
    }

    internal WebSocketConnection(WebSocket webSocket, IOpCodeExtractor packetClassifier, EndPoint remoteEndPoint, TimingWheel? timingWheel, Internal.Transport.CoalescingWriteStream? writeBatcher = null)
    {
        ArgumentNullException.ThrowIfNull(webSocket);
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        ArgumentNullException.ThrowIfNull(packetClassifier);

        _disposed = false;
        _timingWheel = timingWheel ?? InstanceManager.Instance.GetOrCreateInstance<TimingWheel>();

        _backing = s_pool.Get<ConnectionBacking>();
        _backing.Initialize();

        this.Secret = Bytes32.Zero;
        this.PacketClassifier = packetClassifier;
        this.IdleTimeoutMs = s_timingWheelOptions.IdleTimeoutMs;
        this.ConnectionId = Snowflake.NewId(SnowflakeType.Session).ToUInt64();
        this.NetworkEndpoint = SocketEndpoint.FromEndPoint(remoteEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0));

        // Transport owns WebSocket — ownership transfer
        this.InitializeTransport(webSocket, writeBatcher);

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace, new DiagnosticLog("NW.WebSocketConnection:UnknownMethod", $"created remote-endpoint={this.NetworkEndpoint} connection-id={this.ConnectionId:X16}"));
        }
    }

    #endregion Constructor

    #region Properties

    /// <inheritdoc/>
    public bool IsDisposed => _disposed || Volatile.Read(ref _backing) is null;

    /// <summary>
    /// Gets a value indicating whether close signaling has begun or the connection backing has already been released.
    /// </summary>
    internal bool IsCloseSignaled => ConnectionBacking.IsCloseSignaled(Volatile.Read(ref _backing));

    bool ICloseSignaledConnection.IsCloseSignaled => this.IsCloseSignaled;


    /// <inheritdoc/>
    public bool ExcludeFromIdleTimeout { get; set; }

    /// <inheritdoc/>
    public ulong ConnectionId { get; }

    /// <inheritdoc/>
    public string? UserId { get; set; }

    /// <inheritdoc/>
    public IOpCodeExtractor PacketClassifier { get; }

    /// <inheritdoc/>
    public IConnection.ITransport Transport => Volatile.Read(ref _backing) is not null ? this : throw new ObjectDisposedException(nameof(WebSocketConnection));

    /// <inheritdoc/>
    public INetworkEndpoint NetworkEndpoint { get; }

    /// <inheritdoc />
    public IObjectMap<AttributeKey, object> Attributes
    {
        get
        {
            ConnectionBacking backing = Volatile.Read(ref _backing) ?? throw new ObjectDisposedException(nameof(WebSocketConnection));
            return ConnectionAttributeMaps.GetOrCreate(ref backing.Attributes);
        }
    }

    /// <inheritdoc />
    public ConcurrentDictionary<ushort, object> RateLimitCache
    {
        get
        {
            ConnectionBacking backing = Volatile.Read(ref _backing) ?? throw new ObjectDisposedException(nameof(WebSocketConnection));
            return backing.RateLimitCache ??= new();
        }
    }

    /// <inheritdoc/>
    public int ErrorCount => Volatile.Read(ref _backing)?.ErrorCount ?? 0;

    /// <summary>
    /// Gets the connection uptime in milliseconds (how long the connection has been active).
    /// </summary>
    public long UpTime { get => (long)Clock.UnixTime().TotalMilliseconds - field; } = (long)Clock.UnixTime().TotalMilliseconds;

    /// <inheritdoc/>
    public long BytesSent => Volatile.Read(ref _backing)?.BytesSent ?? 0;

    /// <inheritdoc/>
    public long BytesReceived => Volatile.Read(ref _backing)?.BytesReceived ?? 0;

    /// <inheritdoc/>
    public long PacketsDropped => Volatile.Read(ref _backing)?.PacketsDropped ?? 0;

    /// <summary>
    /// Returns the number of packets currently pending in the async callback pipeline.
    /// </summary>
    public int PendingPackets => Volatile.Read(ref _backing)?.PendingProcessCallbacks ?? 0;

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncrementBytesSent(int bytes) => Volatile.Read(ref _backing)?.AddBytesSent(bytes);

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncrementBytesReceived(int bytes) => Volatile.Read(ref _backing)?.AddBytesReceived(bytes);

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncrementPacketsDropped() => Volatile.Read(ref _backing)?.AddDroppedPacket();

    /// <summary>
    /// Gets or sets the timestamp (in milliseconds) of the last received ping.
    /// </summary>
    public long LastPingTime
    {
        get => Interlocked.Read(ref field);
        set => Interlocked.Exchange(ref field, value);
    } = Clock.UnixMillisecondsNow();

    /// <inheritdoc/>
    public PermissionLevel Level { get; set; } = PermissionLevel.NONE;

    /// <inheritdoc/>
    public CipherSuiteType Algorithm { get; set; } = CipherSuiteType.Chacha20Poly1305;

    /// <inheritdoc/>
    public Bytes32 Secret { get; set; }

    /// <inheritdoc />
    public int IdleTimeoutMs { get; set; }

    /// <inheritdoc/>
    public int TimeoutVersion { get; set; }

    /// <inheritdoc/>
    public bool IsRegisteredInWheel { get; set; }

    /// <summary>
    /// Tracks the current timeout task in the TimingWheel.
    /// Used for manual reference breaking during Dispose to allow instant GC.
    /// </summary>
    TimingWheel.TimeoutTask? TimingWheel.ITimeoutTrackedConnection.TimeoutTask { get; set; }

    /// <inheritdoc />
    long TimingWheel.ITimeoutTrackedConnection.AcceptedAtMs { get; set; }

    /// <inheritdoc />
    bool TimingWheel.ITimeoutTrackedConnection.AppliesHandshakeTimeout => true;

    #endregion Properties

    #region Events

    /// <inheritdoc/>
    public event EventHandler<IConnectionEventArgs> ConnectionClosed
    {
        add
        {
            ConnectionBacking? backing = Volatile.Read(ref _backing);
            _ = backing?.ConnectionClosed += value;
        }
        remove
        {
            ConnectionBacking? backing = Volatile.Read(ref _backing);
            _ = backing?.ConnectionClosed -= value;
        }
    }

    /// <inheritdoc/>
    public event EventHandler<IConnectionEventArgs> MessageProcessed
    {
        add
        {
            ConnectionBacking? backing = Volatile.Read(ref _backing);
            _ = backing?.MessageProcessed += value;
        }
        remove
        {
            ConnectionBacking? backing = Volatile.Read(ref _backing);
            _ = backing?.MessageProcessed -= value;
        }
    }

    /// <inheritdoc/>
    public event EventHandler<IConnectionEventArgs> MessageProcessing
    {
        add
        {
            ConnectionBacking? backing = Volatile.Read(ref _backing);
            _ = backing?.MessageProcessing += value;
        }
        remove
        {
            ConnectionBacking? backing = Volatile.Read(ref _backing);
            _ = backing?.MessageProcessing -= value;
        }
    }

    #endregion Events

    #region Internal Helpers

    /// <summary>
    /// Makes <paramref name="protocol"/> count the messages and errors of this connection, when it is a
    /// <see cref="Protocols.Protocol"/>. Called by the listener before it subscribes the protocol's handlers.
    /// </summary>
    internal void AttachProtocol(IProtocol protocol) => Volatile.Read(ref _backing)?.Owner = protocol as Protocols.Protocol;

    internal void AddBytesSent(long count) => Volatile.Read(ref _backing)?.AddBytesSent(count);

    internal void AddBytesReceived(long count) => Volatile.Read(ref _backing)?.AddBytesReceived(count);

    internal void UpdateLastPingTime() => this.LastPingTime = Clock.UnixMillisecondsNow();

    /// <summary>Test seam: invoked at the start of the post-send notification, on the thread that completed the send.</summary>
    internal static Action<WebSocketConnection>? s_postProcessHook;

    internal void TriggerPostProcessEvent()
    {
        s_postProcessHook?.Invoke(this);

        // Only pay for event args + a thread-pool hop when someone listens to MessageProcessed.
        EventHandler<IConnectionEventArgs>? processed = Volatile.Read(ref _backing)?.MessageProcessed;
        if (processed is not null)
        {
            ConnectionEventDispatch.DispatchMessageProcessed(processed, MessageProcessedBridge, this, this.AcquireEventArgs());
        }
    }

    internal void TriggerProcessEvent(BufferLease lease)
    {
        ConnectionBacking? backing = Volatile.Read(ref _backing);
        if (backing == null)
        {
            lease.Dispose();
            return;
        }

        // Fast path: see Connection.OnFrameReceived — a non-blocking frame processor runs on the
        // receive loop directly instead of via a thread-pool work item.
        if (Internal.Transport.AsyncCallback.CanRunInline(backing.MessageProcessing))
        {
            ConnectionEventArgs inlineArgs = this.AcquireEventArgs();
            inlineArgs.Initialize(lease, this);
            Internal.Transport.AsyncCallback.InvokeInline(MessageProcessingBridge, this, inlineArgs);
            return;
        }

        if (!backing.TryReservePendingPacket(s_callbackOptions.MaxPerConnectionPendingPackets))
        {
            this.IncrementPacketsDropped();

            ConnectionEventDispatch.RejectOverflow(backing, this, lease, s_callbackOptions.OverflowPolicy);
            lease.Dispose();

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
            {
                DiagnosticsEvents.Write(
                    DiagnosticsEvents.Internal.Warning,
                    new DiagnosticLog("NW.WebSocketConnection:TriggerProcessEvent", $"receive throttle triggered remote-endpoint={this.NetworkEndpoint}"));
            }

            return;
        }

        ConnectionEventArgs args = this.AcquireEventArgs();
        args.Initialize(lease, this);

        if (!Internal.Transport.AsyncCallback.Invoke(MessageProcessingBridge, this, args, CallbackLane.Process, releasePendingPacketOnCompletion: true))
        {
            ((IPooledConnectContextPool)this).ReleasePendingPacket();
            IBufferLease refused = args.ExchangeLease(null)!;
            args.Dispose();
            this.IncrementPacketsDropped();
            Internal.Transport.AsyncCallback.NotifyFrameRejected(backing.MessageProcessing, this, refused.Span);
            refused.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void MessageProcessingBridge(object? sender, IConnectionEventArgs e)
        => ConnectionEventDispatch.RaiseMessageProcessing(sender is WebSocketConnection self ? Volatile.Read(ref self._backing) : null, sender, e);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void MessageProcessedBridge(object? sender, IConnectionEventArgs e)
        => ConnectionEventDispatch.RaiseMessageProcessed(sender is WebSocketConnection self ? Volatile.Read(ref self._backing) : null, sender, e);

    #endregion Internal Helpers

    #region Methods

    /// <inheritdoc/>
    public void Disconnect(string? reason = null)
    {
        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Debug, new DiagnosticLog("NW.WebSocketConnection:Disconnect", reason ?? "Unknown"));
        }

        if (_disposed)
        {
            return;
        }

        // Do NOT set CloseSignaled here — Dispose() uses that same flag to decide
        // whether to fire ConnectionClosed. Setting it first would make Dispose()
        // silently skip the event, so ConnectionHub never unregisters this connection.
        // Dispose() is already idempotent via DisposeState, so just delegate to it.
        this.Dispose();
    }

    /// <inheritdoc/>
    public void IncrementErrorCount()
    {
        ConnectionBacking? backing = Volatile.Read(ref _backing);
        if (backing == null)
        {
            return;
        }

        if (backing.RecordErrorAndCheckLimit(Clock.MonoTicksNow(), s_limitOptions))
        {
            this.Disconnect("Exceeded maximum error threshold.");
        }
    }

    /// <inheritdoc />
    public void UpdateIdleTimeout(int newTimeoutMs) => ConnectionIdleTimeout.Update(this, _timingWheel, newTimeoutMs);

    /// <inheritdoc />
    void IConnection.ResetIdleTimeout() => this.UpdateIdleTimeout(s_timingWheelOptions.IdleTimeoutMs);

    #endregion Methods

    #region Dispose Pattern

    /// <inheritdoc/>
    public void Dispose()
    {
        ConnectionBacking? backing = Volatile.Read(ref _backing);
        if (backing == null)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref backing.DisposeState, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (Interlocked.Exchange(ref backing.CloseSignaled, 1) == 0 && backing.ConnectionClosed is { } closed)
            {
                ConnectionEventArgs args = this.AcquireEventArgs();
                args.Initialize(this);
                try
                {
                    ConnectionEventDispatch.RaiseConnectionClosed(closed, this, args, "NW.WebSocketConnection:Dispose", "Close event error");
                }
                finally
                {
                    args.Dispose();
                }
            }

            // Break timing wheel reference AFTER close handlers have run
            // so TimingWheel.Unregister can retrieve and remove the TimeoutTask from the bucket.
            ConnectionIdleTimeout.BreakWheelReference(this);
        }
        finally
        {
            ConnectionBacking? b = Interlocked.Exchange(ref _backing, null);
            if (b != null)
            {
                Volatile.Write(ref b.DisposeState, 2);
                _disposed = true;

                this.Secret = Bytes32.Zero;

                try { b.Attributes?.Return(); b.Attributes = null; }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }

                // Closes the WebSocket and stops the receive loop.
                try
                {
                    this.DisposeTransport();
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }

                // Return backing to pool
                s_pool.Return(b);
            }
        }

        GC.SuppressFinalize(this);
    }

    #endregion Dispose Pattern

    #region Internal Pooling

    internal ConnectionEventArgs AcquireEventArgs() => ConnectionBacking.AcquireEventArgs(Volatile.Read(ref _backing), this);

    void IPooledEventArgsOwner.ReturnEventArgs(ConnectionEventArgs args) => ConnectionBacking.ReturnEventArgs(Volatile.Read(ref _backing), args);

    PooledConnectEventContext IPooledConnectContextPool.AcquireContext() => ConnectionBacking.AcquireContext(Volatile.Read(ref _backing), this);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void IPooledConnectContextPool.ReleasePendingPacket() => Volatile.Read(ref _backing)?.ReleasePendingPacket();

    void IPooledConnectContextPool.ReturnContext(PooledConnectEventContext context)
        => ConnectionBacking.ReturnContext(Volatile.Read(ref _backing), context);

    #endregion Internal Pooling
}
