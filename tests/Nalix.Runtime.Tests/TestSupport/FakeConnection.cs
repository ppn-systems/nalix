// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Framework.Memory.Objects;
using Nalix.Abstractions.Networking.Protocols;

namespace Nalix.Runtime.Tests.TestSupport;

internal sealed class FakeConnection : IConnection
{
    private static ulong s_nextId = 1000;

    private int _closing;

    public FakeTransport FakeTcp { get; }

    public FakeConnection()
        : this(new FakeTransport())
    {
    }

    public FakeConnection(FakeTransport tcp) => FakeTcp = tcp;

    public FakeConnection(INetworkEndpoint endpoint)
        : this(new FakeTransport()) => NetworkEndpoint = endpoint;

    public bool IsDisposed { get; private set; }

    public bool IsClosing => Volatile.Read(ref _closing) != 0;

    public bool Disconnected { get; private set; }

    public string? DisconnectReason { get; private set; }


    public ulong ConnectionId { get; } = Interlocked.Increment(ref s_nextId);

    public string? UserId { get; set; }

    public long UpTime => 10;

    public long LastPingTime => 0;

    public bool ExcludeFromIdleTimeout { get; set; }

    public IOpCodeExtractor PacketClassifier { get; set; } = new SimpleOpCodeExtractor();

    public INetworkEndpoint NetworkEndpoint { get; private set; } = new FakeEndpoint();

    public IObjectMap<AttributeKey, object> Attributes { get; } = ObjectMap<AttributeKey, object>.Rent();

    public ConcurrentDictionary<ushort, object> RateLimitCache { get; } = new();

    public Bytes32 Secret { get; set; }

    public PermissionLevel Level { get; set; }

    public CipherSuiteType Algorithm { get; set; }

    public IConnection.ITransport Transport => FakeTcp;


#pragma warning disable CS0067
    public event EventHandler<IConnectionEventArgs>? ConnectionClosed;

    public event EventHandler<IConnectionEventArgs>? MessageProcessing;

    public event EventHandler<IConnectionEventArgs>? MessageProcessed;
#pragma warning restore CS0067

    public void Disconnect(string? reason = null)
    {
        Disconnected = true;
        DisconnectReason = reason;
    }

    public void RaiseConnectionClosed() => ConnectionClosed?.Invoke(this, new FakeConnectionEventArgs(this));

    private sealed class FakeConnectionEventArgs(IConnection conn) : IConnectionEventArgs
    {
        public IConnection Connection => conn;
        public IBufferLease? Lease => null;
        public INetworkEndpoint? NetworkEndpoint => conn.NetworkEndpoint;
        public void Dispose() { }
    }

    public void Dispose()
    {
        // As a real connection does: the close is signaled and its handlers run before anything is cleaned up.
        if (Interlocked.Exchange(ref _closing, 1) == 0)
        {
            this.RaiseConnectionClosed();
            this.DestroyWithoutCloseEvent();
        }
    }

    /// <summary>Leaves the connection as disposed without telling anyone that it closed.</summary>
    public void DestroyWithoutCloseEvent()
    {
        if (!IsDisposed)
        {
            _ = Interlocked.Exchange(ref _closing, 1);
            IsDisposed = true;
            Secret = Bytes32.Zero;
            Attributes.Return();
        }
    }

    public int ErrorCount { get; private set; }

    public void IncrementErrorCount() => ErrorCount++;

    public int IdleTimeoutMs { get; set; } = ConfiguredIdleTimeoutMs;

    public void UpdateIdleTimeout(int newTimeoutMs) => IdleTimeoutMs = newTimeoutMs;

    public const int ConfiguredIdleTimeoutMs = 60_000;

    public void ResetIdleTimeout() => IdleTimeoutMs = ConfiguredIdleTimeoutMs;
}
