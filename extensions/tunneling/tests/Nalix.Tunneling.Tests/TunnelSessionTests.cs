// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net.Sockets;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using NSubstitute;

namespace Nalix.Tunneling.Tests;

public sealed class TunnelSessionTests
{
    [Fact]
    public async Task StartTunnel_WhenProviderUnwrapFails_ClosesUnwrappedConsumerSocket()
    {
        // Unwrap detaches the socket from its connection, so disposing the consumer connection no longer closes it.
        using Socket consumerSocket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        IConnection consumer = CreateConnection(_ => consumerSocket);
        IConnection provider = CreateConnection(_ => throw new ObjectDisposedException("Connection"));
        TunnelSession session = new(consumer, new TunnelOptions());

        _ = Assert.Throws<ObjectDisposedException>(() => session.StartTunnel(provider));
        await session.DisposeAsync();

        Assert.True(consumerSocket.SafeHandle.IsClosed);
    }

    private static IConnection CreateConnection(Func<NSubstitute.Core.CallInfo, Socket> unwrap)
    {
        IConnection connection = Substitute.For<IConnection>();
        IConnection.ISocketTransport transport = Substitute.For<IConnection.ISocketTransport>();
        _ = transport.Unwrap().Returns(unwrap);
        _ = connection.Transport.Returns(transport);
        return connection;
    }
}
