// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Net;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Identity;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Framework.Identifiers;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Connections;
using Nalix.Network.Internal.Transport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Connections;

public sealed class ConnectionRegistryEndpointIndexTests
{
    [Fact]
    public void TryRemove_WhenTheConnectionsAddressChangedAfterAdd_RemovesItFromTheIndexOfItsOriginalAddress()
    {
        ConnectionRegistry registry = new(4, 4);
        INetworkEndpoint original = SocketEndpoint.FromIpAddress(IPAddress.Parse("198.51.100.1"));
        MovableConnection migrated = new(original);
        MovableConnection neighbour = new(original);

        registry.TryAdd(migrated.ConnectionId, migrated).Should().BeTrue();
        registry.TryAdd(neighbour.ConnectionId, neighbour).Should().BeTrue();

        // A datagram session follows its client to a new address (NAT rebinding) after it was registered.
        migrated.NetworkEndpoint = SocketEndpoint.FromIpAddress(IPAddress.Parse("198.51.100.2"));

        registry.TryRemove(migrated.ConnectionId, out IConnection? removed).Should().BeTrue();
        removed.Should().BeSameAs(migrated);

        // The removed connection must not stay listed (and referenced) under the address it was indexed by.
        registry.CaptureConnectionSnapshot(original).Should().ContainSingle().Which.Should().BeSameAs(neighbour);

        registry.TryRemove(neighbour.ConnectionId, out _).Should().BeTrue();
        registry.Count.Should().Be(0);
        registry.CaptureConnectionSnapshot(original).Should().BeEmpty();
    }

    [Fact]
    public void TryRemove_WhenTheAddressDidNotChange_RemovesItFromTheIndex()
    {
        ConnectionRegistry registry = new(4, 4);
        INetworkEndpoint endpoint = SocketEndpoint.FromIpAddress(IPAddress.Parse("198.51.100.7"));
        MovableConnection first = new(endpoint);
        MovableConnection second = new(endpoint);

        registry.TryAdd(first.ConnectionId, first).Should().BeTrue();
        registry.TryAdd(second.ConnectionId, second).Should().BeTrue();
        registry.CaptureConnectionSnapshot(endpoint).Should().HaveCount(2);

        registry.TryRemove(first.ConnectionId, out _).Should().BeTrue();
        registry.CaptureConnectionSnapshot(endpoint).Should().ContainSingle().Which.Should().BeSameAs(second);
    }

    private sealed class MovableConnection(INetworkEndpoint endpoint) : IConnection
    {
        public ulong ConnectionId { get; } = Snowflake.NewId(SnowflakeType.Session).ToUInt64();
        public string? UserId { get; set; }
        public INetworkEndpoint NetworkEndpoint { get; set; } = endpoint;
        public IOpCodeExtractor PacketClassifier => null!;
        public long UpTime => 0;
        public long LastPingTime { get; set; }
        public bool ExcludeFromIdleTimeout { get; set; }
        public IObjectMap<AttributeKey, object> Attributes { get; } = ObjectMap<AttributeKey, object>.Rent();
        public ConcurrentDictionary<ushort, object> RateLimitCache { get; } = new();
        public int ErrorCount => 0;
        public PermissionLevel Level { get; set; } = PermissionLevel.NONE;
        public CipherSuiteType Algorithm { get; set; }
        public Bytes32 Secret { get; set; }
        public long BytesSent => 0;
        public long BytesReceived => 0;
        public long PacketsDropped => 0;
        public bool IsDisposed => false;
        public IConnection.ITransport Transport => throw new NotSupportedException();

        public event EventHandler<IConnectionEventArgs>? ConnectionClosed { add { } remove { } }
        public event EventHandler<IConnectionEventArgs>? MessageProcessed { add { } remove { } }
        public event EventHandler<IConnectionEventArgs>? MessageProcessing { add { } remove { } }

        public void Disconnect(string? reason = null) { }
        public void Dispose() { }
        public void IncrementErrorCount() { }
        public void UpdateIdleTimeout(int newTimeoutMs) { }
    }
}
