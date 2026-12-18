// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Linq;
using System.Threading;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Network.Listeners.Tcp;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.TcpListener;

public sealed class TcpListenerHubRegistrationTests
{
    private sealed class StubTcpListener : TcpListenerBase
    {
        public StubTcpListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12351, protocol, hub, guard)
        {
        }

        public void Process(IConnection connection) => this.ProcessConnection(connection);
    }

    [Fact]
    public void ProcessConnection_WhenProtocolStartsReceiving_ConnectionIsAlreadyInTheHub()
    {
        // OnAccept starts receiving, so a packet can be in a handler before it returns; a graceful shutdown
        // looks for in-flight packets in the hub and must be able to see this connection by then.
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        IConnection connection = Substitute.For<IConnection>();
        bool registeredWhenAccepting = false;
        protocol.When(p => p.OnAccept(connection, Arg.Any<CancellationToken>()))
                .Do(_ => registeredWhenAccepting = hub.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IConnectionHub.RegisterConnection)));
        using StubTcpListener listener = new(protocol, hub, guard);

        listener.Process(connection);

        registeredWhenAccepting.Should().BeTrue();
        hub.DidNotReceive().UnregisterConnection(connection);
        listener.Metrics.TotalAccepted.Should().Be(1);
    }

    [Fact]
    public void ProcessConnection_WhenProtocolRejectsTheConnection_TakesItBackOutOfTheHub()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        IConnection connection = Substitute.For<IConnection>();
        protocol.When(p => p.OnAccept(connection, Arg.Any<CancellationToken>()))
                .Do(_ => connection.IsDisposed.Returns(true));
        using StubTcpListener listener = new(protocol, hub, guard);

        listener.Process(connection);

        hub.Received(1).UnregisterConnection(connection);
        listener.Metrics.TotalAccepted.Should().Be(0);
    }

    [Fact]
    public void ProcessConnection_WhenProtocolThrows_TakesItBackOutOfTheHubAndDisposesIt()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        IConnection connection = Substitute.For<IConnection>();
        protocol.When(p => p.OnAccept(connection, Arg.Any<CancellationToken>()))
                .Do(_ => throw new InvalidOperationException("accept failed"));
        using StubTcpListener listener = new(protocol, hub, guard);

        listener.Process(connection);

        hub.Received(1).UnregisterConnection(connection);
        connection.Received(1).Dispose();
    }
}
