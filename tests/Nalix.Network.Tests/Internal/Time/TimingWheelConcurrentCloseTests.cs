// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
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
using Nalix.Environment.Configuration;
using Nalix.Environment.Time;
using Nalix.Framework.Identifiers;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Time;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Time;

/// <summary>
/// Verifies that a connection closing while the wheel is checking it cannot stop the wheel for every other
/// connection. A closed <c>Connection</c> throws <see cref="ObjectDisposedException"/> from its attributes.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class TimingWheelConcurrentCloseTests
{
    private const int TickMs = 100;
    private const int HandshakeMs = 1000;

    [Fact]
    public async Task RunLoop_WhenAConnectionClosesWhileItsDeadlineIsChecked_KeepsEnforcingOtherDeadlines()
    {
        TimingWheelOptions options = ConfigurationManager.Instance.Get<TimingWheelOptions>();
        int oldTick = options.TickDuration, oldHandshake = options.HandshakeTimeoutMs;
        options.TickDuration = TickMs;
        options.HandshakeTimeoutMs = HandshakeMs;
        try
        {
            using TimingWheel wheel = new();
            TrackedConnection closing = new(closeWhenChecked: true);
            TrackedConnection healthy = new(closeWhenChecked: false);
            wheel.Activate();
            try
            {
                wheel.Register(closing);
                await Task.Delay(3 * TickMs);
                wheel.Register(healthy);

                long deadline = Clock.UnixMillisecondsNow() + 6_000;
                while (!healthy.Disconnected && Clock.UnixMillisecondsNow() < deadline)
                {
                    await Task.Delay(25);
                }

                closing.Disconnected.Should().BeTrue();
                healthy.Disconnected.Should().BeTrue("the wheel must keep running after another connection closed under it");
                wheel.GetStatistics().RegisteredCount.Should().Be(0);
            }
            finally
            {
                wheel.Deactivate();
            }
        }
        finally
        {
            options.TickDuration = oldTick;
            options.HandshakeTimeoutMs = oldHandshake;
        }
    }

    private sealed class CloseArgs(IConnection connection) : IConnectionEventArgs
    {
        public IConnection Connection { get; } = connection;
        public IBufferLease? Lease => null;
        public INetworkEndpoint? NetworkEndpoint => null;
        public void Dispose() { }
    }

    /// <summary>
    /// A pre-authentication connection. With <c>closeWhenChecked</c>, it closes (raising
    /// <see cref="ConnectionClosed"/>) the first time the wheel reads its idle state, as a peer that disconnects
    /// while its bucket is being processed would; afterwards its attributes throw, like a disposed connection.
    /// </summary>
    private sealed class TrackedConnection(bool closeWhenChecked) : TimingWheel.ITimeoutTrackedConnection
    {
        private readonly long _lastPing = Clock.UnixMillisecondsNow();
        private readonly IObjectMap<AttributeKey, object> _attributes = ObjectMap<AttributeKey, object>.Rent();
        private int _closed;

        public bool Disconnected => Volatile.Read(ref _closed) != 0;

        public int IdleTimeoutMs { get; set; } = 60_000;
        public int TimeoutVersion { get; set; }
        public bool IsRegisteredInWheel { get; set; }
        public TimingWheel.TimeoutTask? TimeoutTask { get; set; }
        public long ReceivingSinceMs { get; } = Clock.UnixMillisecondsNow();
        public bool AppliesHandshakeTimeout => true;

        public bool IsDisposed => this.Disconnected;
        public ulong ConnectionId { get; } = Snowflake.NewId(SnowflakeType.Session).ToUInt64();
        public string? UserId { get; set; }
        public INetworkEndpoint NetworkEndpoint { get; } = SocketEndpoint.FromIpAddress(IPAddress.Loopback);
        public IOpCodeExtractor PacketClassifier => null!;
        public long UpTime => 0;

        // Read by the wheel loop only, right before the handshake deadline check.
        public long LastPingTime
        {
            get
            {
                if (closeWhenChecked)
                {
                    this.Disconnect();
                }

                return _lastPing;
            }
        }

        public bool ExcludeFromIdleTimeout { get; set; }

        public IObjectMap<AttributeKey, object> Attributes
            => this.Disconnected ? throw new ObjectDisposedException(nameof(TrackedConnection)) : _attributes;

        public ConcurrentDictionary<ushort, object> RateLimitCache { get; } = new();
        public int ErrorCount => 0;
        public PermissionLevel Level { get; set; } = PermissionLevel.NONE;
        public CipherSuiteType Algorithm { get; set; }
        public Bytes32 Secret { get; set; }
        public long BytesSent => 0;
        public long BytesReceived => 0;
        public long PacketsDropped => 0;
        public IConnection.ITransport Transport => throw new NotSupportedException();

        public event EventHandler<IConnectionEventArgs>? ConnectionClosed;
        public event EventHandler<IConnectionEventArgs>? MessageProcessed { add { } remove { } }
        public event EventHandler<IConnectionEventArgs>? MessageProcessing { add { } remove { } }

        public void Disconnect(string? reason = null)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                ConnectionClosed?.Invoke(this, new CloseArgs(this));
            }
        }

        public void Dispose() => this.Disconnect();
        public void IncrementErrorCount() { }
        public void UpdateIdleTimeout(int newTimeoutMs) { }
    }
}
