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
/// RFC 6455 section 4.2.2: when the requested resource is not served, the server answers with an HTTP error such as
/// 404 Not Found instead of dropping the connection.
/// </summary>
[Collection(TestCollections.AsyncCallback)]
public sealed class WebSocketListenerUpgradePathTests
{
    private sealed class StubWebSocketListener : WebSocketListenerBase
    {
        public StubWebSocketListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12357, "/ws", protocol, hub, guard) { }
    }

    [Fact]
    public async Task ProcessProxyAcceptedSocket_UpgradeForOtherPath_Responds404()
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
            "GET /chat HTTP/1.1\r\nHost: a\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");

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
        response.Should().StartWith("HTTP/1.1 404 ");
        guard.Received(1).Release(Arg.Is<IPEndPoint>(ep => ep.Address.Equals(IPAddress.Parse("1.2.3.4"))));
    }

    /// <summary>
    /// A configured path without its leading slash (as an INI value is easily written) is the path the SDK dials with
    /// one, and the default <c>/ws/</c> is commonly dialed without its trailing slash. Both used to answer 404.
    /// </summary>
    [Theory]
    [InlineData("ws", "/ws")]
    [InlineData(" ws ", "/ws")]
    [InlineData("/ws/", "/ws")]
    [InlineData("/ws/", "/ws?token=1")]
    [InlineData("/ws/", "/ws/room")]
    [InlineData("/ws", "/ws")]
    public async Task ProcessProxyAcceptedSocket_UpgradeForConfiguredPathVariant_Responds101(string configuredPath, string requestPath)
        => (await UpgradeAsync(configuredPath, requestPath)).Should().StartWith("HTTP/1.1 101 ");

    [Theory]
    [InlineData("/ws/", "/wsx")]
    [InlineData("ws", "/wsx")]
    public async Task ProcessProxyAcceptedSocket_UpgradeForLookalikePath_Responds404(string configuredPath, string requestPath)
        => (await UpgradeAsync(configuredPath, requestPath)).Should().StartWith("HTTP/1.1 404 ");

    private sealed class PathListener : WebSocketListenerBase
    {
        public PathListener(string path, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12358, path, protocol, hub, guard) { }
    }

    private static async Task<string> UpgradeAsync(string configuredPath, string requestPath)
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using PathListener listener = new(configuredPath, Substitute.For<IProtocol>(), Substitute.For<IConnectionHub>(), guard);

        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(1);
        Task<Socket> acceptTask = Task.Run(() => acceptor.Accept());

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);
        Socket server = await acceptTask;

        byte[] request = Encoding.ASCII.GetBytes(
            $"GET {requestPath} HTTP/1.1\r\nHost: a\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");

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

        return Encoding.ASCII.GetString(buffer, 0, read);
    }
}
