// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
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

public sealed class ConnectionRegistryConcurrencyTests
{
    [Fact]
    public async Task TryAdd_WhileTheLastConnectionOnTheSameAddressIsRemoved_KeepsTheNewConnectionInTheEndpointIndex()
    {
        ConnectionRegistry registry = new(4, 4);
        INetworkEndpoint endpoint = SocketEndpoint.FromIpAddress(IPAddress.Parse("198.51.100.20"));
        FakeConnection churn = new(endpoint);
        FakeConnection[] arrivals = new FakeConnection[20_000];
        for (int i = 0; i < arrivals.Length; i++)
        {
            arrivals[i] = new FakeConnection(endpoint);
        }

        using CancellationTokenSource stop = new();
        using Barrier start = new(2);

        // One peer keeps connecting and disconnecting, emptying the address's index bucket each time.
        Task churner = Task.Run(() =>
        {
            start.SignalAndWait();
            while (!stop.IsCancellationRequested)
            {
                _ = registry.TryAdd(churn.ConnectionId, churn);
                _ = registry.TryRemove(churn.ConnectionId, out _);
            }
        });

        int missing = 0;
        Task arriver = Task.Run(() =>
        {
            start.SignalAndWait();
            foreach (FakeConnection arrival in arrivals)
            {
                _ = registry.TryAdd(arrival.ConnectionId, arrival);

                // A live, registered connection must always be listed under its address.
                if (Array.IndexOf(registry.CaptureConnectionSnapshot(endpoint), arrival) < 0)
                {
                    missing++;
                }

                _ = registry.TryRemove(arrival.ConnectionId, out _);
            }
        });

        await arriver;
        await stop.CancelAsync();
        await churner;

        missing.Should().Be(0);
        registry.Count.Should().Be(0);
        registry.CaptureConnectionSnapshot(endpoint).Should().BeEmpty();
    }

    private sealed class FakeConnection(INetworkEndpoint endpoint) : IConnection
    {
        public ulong ConnectionId { get; } = Snowflake.NewId(SnowflakeType.Session).ToUInt64();
        public string? UserId { get; set; }
        public INetworkEndpoint NetworkEndpoint { get; } = endpoint;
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
