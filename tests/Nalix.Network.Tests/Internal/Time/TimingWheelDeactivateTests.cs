// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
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
using Xunit;

namespace Nalix.Network.Tests.Internal.Time;

[Collection(TestCollections.NetworkConfig)]
public sealed class TimingWheelDeactivateTests
{
    [Fact]
    public void Deactivate_WithAnOpenRegisteredConnection_ReleasesItsWheelRegistration()
    {
        WithFastWheel(() =>
        {
            using TimingWheel wheel = new();
            wheel.Activate();

            TrackedConnection open = new() { IdleTimeoutMs = 60_000 };
            wheel.Register(open);
            open.IsRegisteredInWheel.Should().BeTrue();

            // The listener stops; the connection itself stays open.
            wheel.Deactivate();

            open.IsRegisteredInWheel.Should().BeFalse("the drained task no longer tracks it, so it must be registrable again");
            open.TimeoutTask.Should().BeNull("its task went back to the pool and may be handed to another connection");
            open.ClosedSubscribers.Should().Be(0);
            wheel.GetStatistics().RegisteredCount.Should().Be(0);
        });
    }

    [Fact]
    public void Register_AfterDeactivateAndActivate_TimesOutAConnectionThatWasOpenAcrossTheRestart()
    {
        WithFastWheel(() =>
        {
            using TimingWheel wheel = new();
            wheel.Activate();

            TrackedConnection survivor = new() { IdleTimeoutMs = 60_000 };
            wheel.Register(survivor);
            wheel.Deactivate();

            wheel.Activate();
            survivor.IdleTimeoutMs = 200;
            survivor.LastPingTime = Clock.UnixMillisecondsNow();
            wheel.Register(survivor);

            SpinWait.SpinUntil(() => survivor.Disconnected, 5_000).Should().BeTrue(
                "registering it again after the restart must put it back under idle-timeout monitoring");
            wheel.Deactivate();
        });
    }

    [Fact]
    public void Unregister_OfAConnectionFromBeforeDeactivate_DoesNotRemoveAnotherConnectionsTask()
    {
        WithFastWheel(() =>
        {
            using TimingWheel wheel = new();
            wheel.Activate();

            TrackedConnection before = new() { IdleTimeoutMs = 60_000 };
            wheel.Register(before);
            wheel.Deactivate();

            wheel.Activate();
            TrackedConnection after = new() { IdleTimeoutMs = 200 };
            wheel.Register(after);

            // The connection from before the restart closes now; it must not touch the new connection's task.
            before.Disconnect();
            wheel.Unregister(before);

            SpinWait.SpinUntil(() => after.Disconnected, 5_000).Should().BeTrue(
                "the connection registered after the restart must still be timed out");
            wheel.Deactivate();
        });
    }

    private static void WithFastWheel(Action body)
    {
        TimingWheelOptions opts = ConfigurationManager.Instance.Get<TimingWheelOptions>();
        int origTick = opts.TickDuration;
        int origIdle = opts.IdleTimeoutMs;
        int origHandshake = opts.HandshakeTimeoutMs;

        opts.TickDuration = 50;
        opts.IdleTimeoutMs = 200;
        opts.HandshakeTimeoutMs = 0;
        try
        {
            body();
        }
        finally
        {
            opts.TickDuration = origTick;
            opts.IdleTimeoutMs = origIdle;
            opts.HandshakeTimeoutMs = origHandshake;
        }
    }

    private sealed class TrackedConnection : TimingWheel.ITimeoutTrackedConnection
    {
        public bool Disconnected { get; private set; }
        public int ClosedSubscribers => this.ConnectionClosed?.GetInvocationList().Length ?? 0;
        public int IdleTimeoutMs { get; set; } = 200;
        public int TimeoutVersion { get; set; }
        public bool IsRegisteredInWheel { get; set; }
        public TimingWheel.TimeoutTask? TimeoutTask { get; set; }
        public long AcceptedAtMs { get; set; } = Clock.UnixMillisecondsNow();
        public bool AppliesHandshakeTimeout => false;
        public bool IsDisposed => false;
        public ulong ConnectionId { get; } = Snowflake.NewId(SnowflakeType.Session).ToUInt64();
        public string? UserId { get; set; }
        public INetworkEndpoint NetworkEndpoint { get; } = SocketEndpoint.FromIpAddress(IPAddress.Loopback);
        public IOpCodeExtractor PacketClassifier => null!;
        public long UpTime => 0;
        public long LastPingTime { get; set; } = Clock.UnixMillisecondsNow();
        public bool ExcludeFromIdleTimeout { get; set; }
        public IObjectMap<AttributeKey, object> Attributes { get; } = ObjectMap<AttributeKey, object>.Rent();
        public ConcurrentDictionary<ushort, object> RateLimitCache { get; } = new();
        public int ErrorCount => 0;
        public PermissionLevel Level { get; set; } = PermissionLevel.ESTABLISHED;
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
            this.Disconnected = true;
            this.ConnectionClosed?.Invoke(this, null!);
        }

        public void Dispose() { }
        public void IncrementErrorCount() { }
        public void UpdateIdleTimeout(int newTimeoutMs) => this.IdleTimeoutMs = newTimeoutMs;
    }
}
