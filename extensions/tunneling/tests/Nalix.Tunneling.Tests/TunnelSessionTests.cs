// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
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

    [Fact]
    public async Task StartTunnel_WhenProviderHasNotSpokenYet_PipesConsumerBytesAfterTheStolenOnes()
    {
        // A request split over two writes: the provider side answers only once it has the whole request.
        (Socket consumerPeer, Socket consumerSocket) = await ConnectPairAsync();
        (Socket providerPeer, Socket providerSocket) = await ConnectPairAsync();
        using (consumerPeer)
        using (consumerSocket)
        using (providerPeer)
        using (providerSocket)
        {
            IConnection consumer = CreateConnectionWithReceiveLoop(consumerSocket);
            IConnection provider = CreateConnectionWithReceiveLoop(providerSocket);
            TunnelSession session = new(consumer, new TunnelOptions());

            session.StartTunnel(provider);

            // The consumer's receive loop takes the first write, then the tunnel forwards it as stolen data.
            _ = await consumerPeer.SendAsync(Encoding.ASCII.GetBytes("first-"), SocketFlags.None);
            Assert.Equal("first-", await ReceiveTextAsync(providerPeer, "first-".Length));

            _ = await consumerPeer.SendAsync(Encoding.ASCII.GetBytes("second"), SocketFlags.None);
            Assert.Equal("second", await ReceiveTextAsync(providerPeer, "second".Length));

            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task StartTunnel_WhenConsumerHasNotSpokenYet_PipesProviderBytesAfterTheStolenOnes()
    {
        // A server-speaks-first protocol: the provider sends a banner in two writes before the consumer says anything.
        (Socket consumerPeer, Socket consumerSocket) = await ConnectPairAsync();
        (Socket providerPeer, Socket providerSocket) = await ConnectPairAsync();
        using (consumerPeer)
        using (consumerSocket)
        using (providerPeer)
        using (providerSocket)
        {
            IConnection consumer = CreateConnectionWithReceiveLoop(consumerSocket);
            IConnection provider = CreateConnectionWithReceiveLoop(providerSocket);
            TunnelSession session = new(consumer, new TunnelOptions());

            session.StartTunnel(provider);

            _ = await providerPeer.SendAsync(Encoding.ASCII.GetBytes("hello-"), SocketFlags.None);
            Assert.Equal("hello-", await ReceiveTextAsync(consumerPeer, "hello-".Length));

            _ = await providerPeer.SendAsync(Encoding.ASCII.GetBytes("world"), SocketFlags.None);
            Assert.Equal("world", await ReceiveTextAsync(consumerPeer, "world".Length));

            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task DisposeAsync_WhenNeitherSideHasSpoken_ClosesBothSocketsAndCompletes()
    {
        (Socket consumerPeer, Socket consumerSocket) = await ConnectPairAsync();
        (Socket providerPeer, Socket providerSocket) = await ConnectPairAsync();
        using (consumerPeer)
        using (consumerSocket)
        using (providerPeer)
        using (providerSocket)
        {
            IConnection consumer = CreateConnectionWithReceiveLoop(consumerSocket);
            IConnection provider = CreateConnectionWithReceiveLoop(providerSocket);
            TunnelSession session = new(consumer, new TunnelOptions());

            session.StartTunnel(provider);

            Exception? ex = await Record.ExceptionAsync(() => session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Null(ex);
            Assert.True(consumerSocket.SafeHandle.IsClosed, "the consumer socket was left open");
            Assert.True(providerSocket.SafeHandle.IsClosed, "the provider socket was left open");
        }
    }

    [Fact]
    public async Task StartTunnel_WhenDisposedWhileUnwrapping_ClosesBothSockets()
    {
        (Socket consumerPeer, Socket consumerSocket) = await ConnectPairAsync();
        (Socket providerPeer, Socket providerSocket) = await ConnectPairAsync();
        using (consumerPeer)
        using (consumerSocket)
        using (providerPeer)
        using (providerSocket)
        {
            IConnection consumer = CreateConnectionWithReceiveLoop(consumerSocket);
            IConnection provider = CreateConnectionWithReceiveLoop(providerSocket);
            TunnelSession session = new(consumer, new TunnelOptions());

            // The session is disposed (for example because the consumer closed) after StartTunnel passed its
            // disposed check but before the pipe started.
            IConnection.ISocketTransport providerTransport = (IConnection.ISocketTransport)provider.Transport;
            _ = providerTransport.Unwrap().Returns(_ =>
            {
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return providerSocket;
            });

            session.StartTunnel(provider);

            Assert.True(await WaitUntilAsync(() => consumerSocket.SafeHandle.IsClosed && providerSocket.SafeHandle.IsClosed),
                "a socket was left open after the session was disposed");
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            try
            {
                await Task.Delay(20, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return condition();
            }
        }

        return true;
    }

    // Stands in for a Nalix connection whose socket was just unwrapped: its receive loop still has one receive pending,
    // which ends the loop when the peer sends (those bytes become the stolen data) or the socket is closed.
    private static IConnection CreateConnectionWithReceiveLoop(Socket socket)
    {
        StrongBox<byte[]?> stolen = new();
        Task receiveLoop = Task.Run(async () =>
        {
            byte[] buffer = new byte[1024];
            try
            {
                int received = await socket.ReceiveAsync(buffer, SocketFlags.None);
                if (received > 0)
                {
                    stolen.Value = buffer[..received];
                }
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });

        IConnection connection = Substitute.For<IConnection>();
        IConnection.ISocketTransport transport = Substitute.For<IConnection.ISocketTransport>();
        _ = transport.Unwrap().Returns(socket);
        _ = transport.ReceiveLoopTask.Returns(receiveLoop);
        _ = transport.StolenData.Returns(_ => stolen.Value);
        _ = connection.Transport.Returns(transport);
        return connection;
    }

    private static async Task<(Socket Peer, Socket Accepted)> ConnectPairAsync()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        Socket peer = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        Socket accepted = await listener.AcceptSocketAsync();
        return (peer, accepted);
    }

    private static async Task<string> ReceiveTextAsync(Socket socket, int length)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
        byte[] buffer = new byte[length];
        int total = 0;
        try
        {
            while (total < length)
            {
                int received = await socket.ReceiveAsync(buffer.AsMemory(total), SocketFlags.None, cts.Token);
                if (received <= 0)
                {
                    break;
                }

                total += received;
            }
        }
        catch (OperationCanceledException)
        {
        }

        return Encoding.ASCII.GetString(buffer, 0, total);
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
