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
using Nalix.Network.Connections;

namespace Nalix.Network.Tests.Internal.Transport;

public sealed class SocketConnectionUnwrapTests
{
    private SocketConnection CreateConnection(out Socket originalSocket)
    {
        originalSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Mock<IConnection> ownerMock = new Mock<IConnection>();
        Mock<INetworkEndpoint> endpointMock = new Mock<INetworkEndpoint>();
        ownerMock.Setup(m => m.NetworkEndpoint).Returns(endpointMock.Object);

        SocketConnection connection = new SocketConnection();
        connection.Initialize(originalSocket, ownerMock.Object);
        return connection;
    }

    [Fact]
    public void Unwrap_WhenConnectionDisposed_KeepsSocketOpen()
    {
        // Arrange
        SocketConnection conn = CreateConnection(out Socket originalSocket);

        // Act
        Socket unwrappedSocket = conn.Unwrap();

        // Assert
        Assert.Same(originalSocket, unwrappedSocket);

        // Act - Dispose the connection
        conn.Dispose();

        // Assert - The socket should still be usable (not disposed/closed)
        // A simple way to check if a socket is disposed is to access its Handle property
        // or check if it throws ObjectDisposedException
        IntPtr handle = unwrappedSocket.Handle;
        Assert.NotEqual(IntPtr.Zero, handle);

        // Clean up our detached socket
        unwrappedSocket.Dispose();
    }

    [Fact]
    public void Send_AfterUnwrap_DoesNotWriteToDetachedSocket()
    {
        (Socket server, Socket client, Socket listener) = CreatePair();
        using (listener)
        using (client)
        using (server)
        {
            SocketConnection conn = CreateConnection(server);
            Socket detached = conn.Unwrap();

            SocketConnection.SendResult result = conn.Send(new byte[] { 0xAA, 0xBB, 0xCC }, conn.Generation);

            // The new owner of the socket writes its own bytes; they must be the first the peer sees.
            byte[] marker = [0x01, 0x02, 0x03, 0x04];
            _ = detached.Send(marker);

            Assert.Equal(SocketConnection.SendResult.SessionClosed, result);
            Assert.Equal(marker, ReadExactly(client, marker.Length));

            conn.Dispose();
        }
    }

    [Fact]
    public async Task SendAsync_AfterUnwrap_DoesNotWriteToDetachedSocket()
    {
        (Socket server, Socket client, Socket listener) = CreatePair();
        using (listener)
        using (client)
        using (server)
        {
            SocketConnection conn = CreateConnection(server);
            Socket detached = conn.Unwrap();

            SocketConnection.SendResult result = await conn.SendAsync(new byte[] { 0xAA, 0xBB, 0xCC }, conn.Generation, CancellationToken.None);

            byte[] marker = [0x01, 0x02, 0x03, 0x04];
            _ = detached.Send(marker);

            Assert.Equal(SocketConnection.SendResult.SessionClosed, result);
            Assert.Equal(marker, ReadExactly(client, marker.Length));

            conn.Dispose();
        }
    }

    private static SocketConnection CreateConnection(Socket socket)
    {
        Mock<IConnection> ownerMock = new Mock<IConnection>();
        Mock<INetworkEndpoint> endpointMock = new Mock<INetworkEndpoint>();
        ownerMock.Setup(m => m.NetworkEndpoint).Returns(endpointMock.Object);

        SocketConnection connection = new SocketConnection();
        connection.Initialize(socket, ownerMock.Object);
        return connection;
    }

    private static (Socket Server, Socket Client, Socket Listener) CreatePair()
    {
        Socket listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        Socket client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        Socket server = listener.Accept();
        return (server, client, listener);
    }

    private static byte[] ReadExactly(Socket socket, int count)
    {
        socket.ReceiveTimeout = 5000;
        byte[] buffer = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = socket.Receive(buffer, read, count - read, SocketFlags.None);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return buffer[..read];
    }
}
