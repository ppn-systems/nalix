// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Network.Listeners.Web;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

/// <summary>
/// RFC 6455 section 4.4: an upgrade request with a <c>Sec-WebSocket-Version</c> the server does not speak is answered
/// with an error status and a <c>Sec-WebSocket-Version</c> header naming the version the server does speak.
/// </summary>
[Collection(TestCollections.AsyncCallback)]
public sealed class WebSocketListenerUpgradeVersionTests
{
    private sealed class StubWebSocketListener : WebSocketListenerBase
    {
        public StubWebSocketListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12353, "/ws", protocol, hub, guard) { }
    }

    [Fact]
    public async Task ProcessProxyAcceptedSocket_UpgradeWithUnsupportedVersion_Responds426WithSupportedVersion()
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using StubWebSocketListener listener = new(Substitute.For<IProtocol>(), Substitute.For<IConnectionHub>(), guard);

        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(1);
        Task<Socket> acceptTask = Task.Run(() => acceptor.Accept());

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);
        using Socket server = await acceptTask;

        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws HTTP/1.1\r\nHost: a\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 8\r\n\r\n");

        _ = listener.ProcessProxyAcceptedSocket(
            server, new IPEndPoint(IPAddress.Parse("1.2.3.4"), 1111), 0, request, request.Length);

        byte[] buffer = new byte[512];
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        int read;
        try
        {
            read = await client.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
        }
        catch (SocketException)
        {
            read = 0;
        }

        string response = Encoding.ASCII.GetString(buffer, 0, read);
        response.Should().StartWith("HTTP/1.1 426 ");
        response.Should().Contain("\r\nSec-WebSocket-Version: 13\r\n");
    }
}
