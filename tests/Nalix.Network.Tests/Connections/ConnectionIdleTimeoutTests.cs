// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Time;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Connections;

[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionIdleTimeoutTests
{
    [Fact]
    public void ResetIdleTimeout_AfterUpdate_RestoresConfiguredIdleTimeout()
    {
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Connection connection = new(socket, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0));
        int configured = connection.IdleTimeoutMs;

        connection.UpdateIdleTimeout(5000);
        ((IConnection)connection).ResetIdleTimeout();

        connection.IdleTimeoutMs.Should().Be(configured);
    }

    [Fact]
    public void UpdateIdleTimeout_WhenNotRegisteredInWheel_DoesNotRegister()
    {
        using TimingWheel wheel = new();
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Connection connection = new(socket, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0), wheel);

        int updated = connection.IdleTimeoutMs + 1000;
        connection.UpdateIdleTimeout(updated);

        connection.IdleTimeoutMs.Should().Be(updated);
        connection.IsRegisteredInWheel.Should().BeFalse("a listener with idle timeouts disabled never registered the connection");
        wheel.GetStatistics().RegisteredCount.Should().Be(0);
    }

    [Fact]
    public void UpdateIdleTimeout_AfterDispose_DoesNotRegisterAgain()
    {
        using TimingWheel wheel = new();
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Connection connection = new(socket, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0), wheel);
        wheel.Register(connection);

        connection.Dispose();
        connection.UpdateIdleTimeout(connection.IdleTimeoutMs + 1000);

        connection.IsRegisteredInWheel.Should().BeFalse("a closed connection must not be put back into the wheel");
        wheel.GetStatistics().RegisteredCount.Should().Be(0);
    }

    [Fact]
    public void UpdateIdleTimeout_WhenRegisteredInWheel_ReschedulesConnection()
    {
        using TimingWheel wheel = new();
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Connection connection = new(socket, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0), wheel);
        wheel.Register(connection);
        int version = connection.TimeoutVersion;

        connection.UpdateIdleTimeout(connection.IdleTimeoutMs + 1000);

        connection.IsRegisteredInWheel.Should().BeTrue();
        ((TimingWheel.ITimeoutTrackedConnection)connection).TimeoutTask.Should().NotBeNull();
        connection.TimeoutVersion.Should().BeGreaterThan(version, "the old timeout entry is invalidated when the connection is rescheduled");
        wheel.GetStatistics().RegisteredCount.Should().Be(1);

        wheel.Unregister(connection);
    }
}
