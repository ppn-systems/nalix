// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;
using Nalix.Abstractions.Networking;
using Nalix.Network.Internal.Transport;

namespace Nalix.Network.Tests.Internal.Transport;

public sealed class SocketConnectionFramingTests
{
    private SocketConnection CreateConnection()
    {
        Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Mock<IConnection> ownerMock = new Mock<IConnection>();
        Mock<INetworkEndpoint> endpointMock = new Mock<INetworkEndpoint>();
        ownerMock.Setup(m => m.NetworkEndpoint).Returns(endpointMock.Object);

        SocketConnection connection = new SocketConnection();
        connection.Initialize(socket, ownerMock.Object);
        return connection;
    }

    [Fact]
    public void SetFraming_WhenNotStarted_DoesNotThrow()
    {
        using SocketConnection conn = CreateConnection();

        // Arrange & Act - Should not throw
        conn.SetFraming(TransportFraming.VarIntLengthPrefixed);
    }

    [Fact]
    public void SetFraming_WhenAlreadyLocked_ThrowsInvalidOperationException()
    {
        using SocketConnection conn = CreateConnection();

        conn.SetFraming(TransportFraming.VarIntLengthPrefixed);

        // Calling it again should throw
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => conn.SetFraming(TransportFraming.UInt16LengthPrefixed));
        Assert.Contains("Framing can only be configured once before receive", ex.Message);
    }

    [Fact]
    public void SetFraming_AfterBeginReceive_ThrowsInvalidOperationException()
    {
        using SocketConnection conn = CreateConnection();

        // Start receive loop
        conn.BeginReceive(CancellationToken.None);

        // Setting framing after started should throw
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => conn.SetFraming(TransportFraming.VarIntLengthPrefixed));
        Assert.Contains("Framing can only be configured once before receive", ex.Message);
    }
}
