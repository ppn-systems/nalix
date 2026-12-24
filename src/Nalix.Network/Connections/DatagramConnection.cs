// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Identity;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Environment.Configuration;
using Nalix.Environment.Memory;
using Nalix.Environment.Options;
using Nalix.Environment.Time;
using Nalix.Framework.Identifiers;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Connections;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Listeners.Datagram;
using Nalix.Network.Options;

namespace Nalix.Network.Connections;

/// <summary>
/// A datagram session (Nalix Datagram Protocol over UDP) exposed as an <see cref="IConnection"/>, so handlers,
/// dispatch, permissions and the connection hub work unchanged. It is created by <see cref="DatagramListener"/>
/// when the first datagram of a ticket authenticates; identity, permission level and secret are copied from the
/// stream connection when the ticket was issued.
/// </summary>
/// <remarks>
/// <para>
/// The session has its own keys and lifetime: closing or rekeying the stream connection does not affect it, and
/// the identity and permission level copied at ticket time do not follow later changes on the stream connection.
/// To remove a user from both transports (a kick or a ban), also disconnect the datagram sessions whose
/// <see cref="StreamConnectionId"/> is the stream connection's <see cref="IConnection.ConnectionId"/>.
/// </para>
/// <para>Idle timeout is enforced by the protocol engine, not by the timing wheel.</para>
/// </remarks>
public sealed partial class DatagramConnection :
    IConnection,
    IConnectionErrorTracked,
    IConnectionTrafficMetrics,
    IConnectionPendingPackets,
    IPooledConnectContextPool,
    IPooledEventArgsOwner,
    ICloseSignaledConnection
{
    #region Fields

    private static readonly ObjectPoolManager s_pool = ObjectPoolManager.Shared;
    private static readonly ConnectionGuardOptions s_limitOptions = ConfigurationManager.Instance.Get<ConnectionGuardOptions>();
    private static readonly NetworkCallbackOptions s_callbackOptions = ConfigurationManager.Instance.Get<NetworkCallbackOptions>();

    private ConnectionBacking? _backing;
    private volatile bool _disposed;

    #endregion Fields

    #region Constructor

    internal DatagramConnection(
        DatagramListener listener, ulong datagramConnectionId, IDatagramProtection protection,
        DatagramEngineOptions engineOptions, IOpCodeExtractor packetClassifier, in DatagramIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentNullException.ThrowIfNull(protection);
        ArgumentNullException.ThrowIfNull(packetClassifier);

        _backing = s_pool.Get<ConnectionBacking>();
        _backing.Initialize();

        this.PacketClassifier = packetClassifier;
        this.ConnectionId = Snowflake.NewId(SnowflakeType.Session).ToUInt64();
        this.DatagramConnectionId = datagramConnectionId;
        this.UserId = identity.UserId;
        this.Level = identity.Level;
        this.Algorithm = identity.Algorithm;
        this.Secret = identity.Secret;
        this.StreamConnectionId = identity.StreamConnectionId;
        this.ExcludeFromIdleTimeout = true;
        this.NetworkEndpoint = Internal.Transport.SocketEndpoint.FromEndPoint(new IPEndPoint(IPAddress.Any, 0));

        this.InitializeTransport(listener, protection, engineOptions);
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

    /// <summary>
    /// Gets the identifier of the datagram session on the wire (from the ticket). It differs from
    /// <see cref="ConnectionId"/>, which identifies the connection in the hub.
    /// </summary>
    public ulong DatagramConnectionId { get; }

    /// <summary>
    /// Gets the <see cref="IConnection.ConnectionId"/> of the stream connection (TCP or WebSocket) that requested
    /// the ticket of this session. The session does not end with that connection.
    /// </summary>
    public ulong StreamConnectionId { get; }

    /// <inheritdoc/>
    public string? UserId { get; set; }

    /// <inheritdoc/>
    public IOpCodeExtractor PacketClassifier { get; }

    /// <inheritdoc/>
    public IConnection.ITransport Transport => Volatile.Read(ref _backing) is not null ? this : throw new ObjectDisposedException(nameof(DatagramConnection));

    /// <inheritdoc/>
    /// <remarks>The address of the first authenticated datagram.</remarks>
    public INetworkEndpoint NetworkEndpoint { get; private set; }

    /// <inheritdoc/>
    public IObjectMap<AttributeKey, object> Attributes
    {
        get
        {
            ConnectionBacking backing = Volatile.Read(ref _backing) ?? throw new ObjectDisposedException(nameof(DatagramConnection));
            return ConnectionAttributeMaps.GetOrCreate(ref backing.Attributes);
        }
    }

    /// <summary>
    /// Gets the per-connection rate limit cache.
    /// </summary>
    public ConcurrentDictionary<ushort, object> RateLimitCache
    {
        get
        {
            ConnectionBacking backing = Volatile.Read(ref _backing) ?? throw new ObjectDisposedException(nameof(DatagramConnection));
            return backing.RateLimitCache ??= new();
        }
    }

    /// <inheritdoc/>
    public int ErrorCount => Volatile.Read(ref _backing)?.ErrorCount ?? 0;

    /// <inheritdoc/>
    public long UpTime { get => (long)Clock.UnixTime().TotalMilliseconds - field; } = (long)Clock.UnixTime().TotalMilliseconds;

    /// <inheritdoc/>
    public long BytesSent => Volatile.Read(ref _backing)?.BytesSent ?? 0;

    /// <inheritdoc/>
    public long BytesReceived => Volatile.Read(ref _backing)?.BytesReceived ?? 0;

    /// <inheritdoc/>
    public long PacketsDropped => Volatile.Read(ref _backing)?.PacketsDropped ?? 0;

    /// <inheritdoc/>
    public int PendingPackets => Volatile.Read(ref _backing)?.PendingProcessCallbacks ?? 0;

    /// <inheritdoc/>
    public long LastPingTime
    {
        get => Interlocked.Read(ref field);
        private set => Interlocked.Exchange(ref field, value);
    } = Clock.UnixMillisecondsNow();

    /// <inheritdoc/>
    public PermissionLevel Level { get; set; }

    /// <inheritdoc/>
    public CipherSuiteType Algorithm { get; set; }

    /// <inheritdoc/>
    public Bytes32 Secret { get; set; }

    #endregion Properties

    #region Events

    /// <inheritdoc/>
    public event EventHandler<IConnectionEventArgs> ConnectionClosed
    {
        add => _ = Volatile.Read(ref _backing)?.ConnectionClosed += value;
        remove => _ = Volatile.Read(ref _backing)?.ConnectionClosed -= value;
    }

    /// <inheritdoc/>
    public event EventHandler<IConnectionEventArgs> MessageProcessed
    {
        add => _ = Volatile.Read(ref _backing)?.MessageProcessed += value;
        remove => _ = Volatile.Read(ref _backing)?.MessageProcessed -= value;
    }

    /// <inheritdoc/>
    public event EventHandler<IConnectionEventArgs> MessageProcessing
    {
        add => _ = Volatile.Read(ref _backing)?.MessageProcessing += value;
        remove => _ = Volatile.Read(ref _backing)?.MessageProcessing -= value;
    }

    #endregion Events

    #region Metrics

    /// <summary>
    /// Makes <paramref name="protocol"/> count the messages and errors of this connection, when it is a
    /// <see cref="Protocols.Protocol"/>. Called by the listener before it subscribes the protocol's handlers.
    /// </summary>
    internal void AttachProtocol(IProtocol protocol) => Volatile.Read(ref _backing)?.Owner = protocol as Protocols.Protocol;

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncrementBytesSent(int bytes) => Volatile.Read(ref _backing)?.AddBytesSent(bytes);

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncrementBytesReceived(int bytes) => Volatile.Read(ref _backing)?.AddBytesReceived(bytes);

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncrementPacketsDropped() => Volatile.Read(ref _backing)?.AddDroppedPacket();

    #endregion Metrics

    #region Methods

    /// <inheritdoc/>
    public void Disconnect(string? reason = null)
    {
        if (_disposed)
        {
            return;
        }

        this.CloseEngine(reason);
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

    /// <inheritdoc/>
    /// <remarks>The idle timeout of a datagram session is negotiated in the ticket; this call has no effect.</remarks>
    public void UpdateIdleTimeout(int newTimeoutMs) => ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newTimeoutMs);

    /// <inheritdoc/>
    public override string ToString()
        => $"DatagramConnection (Id={this.ConnectionId:X16}, Endpoint={this.NetworkEndpoint}, Disposed={_disposed})";

    #endregion Methods

    #region Dispose

    /// <inheritdoc/>
    public void Dispose()
    {
        ConnectionBacking? backing = Volatile.Read(ref _backing);
        if (backing == null || Interlocked.CompareExchange(ref backing.DisposeState, 1, 0) != 0)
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
                    ConnectionEventDispatch.RaiseConnectionClosed(closed, this, args, "NW.DatagramConnection:Dispose", "Close event error");
                }
                finally
                {
                    args.Dispose();
                }
            }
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

                this.DisposeTransport();
                s_pool.Return(b);
            }
        }
    }

    #endregion Dispose

    #region Event Dispatch

    private void TriggerProcessEvent(BufferLease lease)
    {
        ConnectionBacking? backing = Volatile.Read(ref _backing);
        if (backing == null)
        {
            lease.Dispose();
            return;
        }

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
            return;
        }

        ConnectionEventArgs args = this.AcquireEventArgs();
        args.Initialize(lease, this);

        if (!Internal.Transport.AsyncCallback.Invoke(MessageProcessingBridge, this, args, Internal.Transport.CallbackLane.Process, releasePendingPacketOnCompletion: true))
        {
            ((IPooledConnectContextPool)this).ReleasePendingPacket();
            IBufferLease refused = args.ExchangeLease(null)!;
            args.Dispose();

            // Dropped as on a full per-connection budget, and as the stream connections count it.
            this.IncrementPacketsDropped();
            Internal.Transport.AsyncCallback.NotifyFrameRejected(backing.MessageProcessing, this, refused.Span);
            refused.Dispose();
        }
    }

    private static void MessageProcessingBridge(object? sender, IConnectionEventArgs e)
        => ConnectionEventDispatch.RaiseMessageProcessing(sender is DatagramConnection self ? Volatile.Read(ref self._backing) : null, sender, e);

    /// <summary>Raises <see cref="MessageProcessed"/> after a send, like the other connection types.</summary>
    private void TriggerPostProcessEvent()
    {
        EventHandler<IConnectionEventArgs>? processed = Volatile.Read(ref _backing)?.MessageProcessed;
        if (processed is not null)
        {
            ConnectionEventDispatch.DispatchMessageProcessed(processed, MessageProcessedBridge, this, this.AcquireEventArgs());
        }
    }

    private static void MessageProcessedBridge(object? sender, IConnectionEventArgs e)
        => ConnectionEventDispatch.RaiseMessageProcessed(sender is DatagramConnection self ? Volatile.Read(ref self._backing) : null, sender, e);

    #endregion Event Dispatch

    #region Pooling

    internal ConnectionEventArgs AcquireEventArgs() => ConnectionBacking.AcquireEventArgs(Volatile.Read(ref _backing), this);

    void IPooledEventArgsOwner.ReturnEventArgs(ConnectionEventArgs args) => ConnectionBacking.ReturnEventArgs(Volatile.Read(ref _backing), args);

    PooledConnectEventContext IPooledConnectContextPool.AcquireContext() => ConnectionBacking.AcquireContext(Volatile.Read(ref _backing), this);

    void IPooledConnectContextPool.ReleasePendingPacket() => Volatile.Read(ref _backing)?.ReleasePendingPacket();

    void IPooledConnectContextPool.ReturnContext(PooledConnectEventContext context)
        => ConnectionBacking.ReturnContext(Volatile.Read(ref _backing), context);

    #endregion Pooling
}

/// <summary>
/// What a datagram session inherits from the stream connection when its ticket is issued.
/// </summary>
internal readonly record struct DatagramIdentity(string? UserId, PermissionLevel Level, CipherSuiteType Algorithm, Bytes32 Secret, ulong StreamConnectionId);
