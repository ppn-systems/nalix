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
/// Hands bytes read after a PROXY protocol header to the WebSocket listener, the way the TCP proxy-header
/// reader does, and checks that an upgrade request split across reads still gets an HTTP response.
/// </summary>
[Collection(TestCollections.AsyncCallback)]
public sealed class WebSocketListenerProxyProtocolTests
{
    private const string ProxyHeader = "PROXY TCP4 1.2.3.4 5.6.7.8 1111 80\r\n";

    private sealed class StubWebSocketListener : WebSocketListenerBase
    {
        public StubWebSocketListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12352, "/ws", protocol, hub, guard) { }
    }

    [Theory]
    [InlineData(
        "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n",
        "HTTP/1.1 101")]
    [InlineData("\r\n", "HTTP/1.1 404")]
    public async Task ProcessProxyAcceptedSocket_WhenRequestAfterProxyHeaderIsIncomplete_ReadsTheRestAndResponds(string rest, string expectedStatus)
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

        // First segment as read by the proxy-header reader: the PROXY line plus the start of the upgrade request.
        byte[] firstSegment = Encoding.ASCII.GetBytes(ProxyHeader + "GET /ws/ HTTP/1.1\r\nHost: a\r\n");
        int headerBytes = Encoding.ASCII.GetByteCount(ProxyHeader);

        _ = listener.ProcessProxyAcceptedSocket(
            server, new IPEndPoint(IPAddress.Parse("1.2.3.4"), 1111), headerBytes, firstSegment, firstSegment.Length);

        // The rest of the request arrives in a later read.
        _ = await client.SendAsync(Encoding.ASCII.GetBytes(rest), SocketFlags.None);

        byte[] buffer = new byte[512];
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        int read;
        try
        {
            read = await client.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
        }
        catch (SocketException)
        {
            // Closed with the request bytes still unread surfaces as a reset rather than a zero-byte read.
            read = 0;
        }

        read.Should().BeGreaterThan(0, "the listener must answer the completed request instead of closing the connection");
        Encoding.ASCII.GetString(buffer, 0, read).Should().StartWith(expectedStatus);
    }
}
