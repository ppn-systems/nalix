// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

/// <summary>
/// Pins how <see cref="WebSocketListenerBase"/> answers each request it refuses, which check wins when several apply,
/// and that every path closes the socket and gives the connection guard slot back exactly once.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerUpgradeRejectionTests : IDisposable
{
    private const string UpgradeFields =
        "Host: a\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n";

    private static readonly IPEndPoint s_clientEndPoint = new(IPAddress.Parse("1.2.3.4"), 1111);

    private readonly ConfigurationOptionsScope<NetworkWebSocketOptions> _webSocket = new();
    private readonly ConfigurationOptionsScope<ForwardedHeadersOptions> _forwarded = new();
    private readonly IConnectionGuard _guard = Substitute.For<IConnectionGuard>();

    private sealed class StubWebSocketListener : WebSocketListenerBase
    {
        public StubWebSocketListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12358, "/ws", protocol, hub, guard) { }
    }

    public WebSocketListenerUpgradeRejectionTests()
    {
        _webSocket.Options.MaxUpgradeRequestSize = 1024;
        _webSocket.Options.AllowedOrigins = "https://allowed.example";
        _webSocket.Options.AllowMissingOrigin = true;
        _webSocket.Options.SubProtocol = "nalix.v1";
        _ = _guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
    }

    public void Dispose()
    {
        _forwarded.Dispose();
        _webSocket.Dispose();
    }

    [Theory]
    [InlineData("GET /ws HTTP/1.1\r\nno-colon\r\n\r\n", "HTTP/1.1 400 ")]
    [InlineData("GET /ws HTTP/1.1\r\nHost: a\r\nContent-Length: 4096\r\n\r\n", "HTTP/1.1 400 ")]
    [InlineData("POST /route HTTP/1.1\r\nHost: a\r\nContent-Length: 4096\r\n\r\n", "HTTP/1.1 413 ")]
    [InlineData("POST /none HTTP/1.1\r\nHost: a\r\nContent-Length: 2147483647\r\n\r\n", "HTTP/1.1 413 ")]
    [InlineData("GET /none HTTP/1.1\r\nHost: a\r\n\r\n", "HTTP/1.1 404 ")]
    [InlineData("GET /none HTTP/1.1\r\n" + UpgradeFields + "Origin: https://evil.example\r\n\r\n", "HTTP/1.1 404 ")]
    [InlineData("GET /ws HTTP/1.1\r\n" + UpgradeFields + "Origin: https://evil.example\r\nSec-WebSocket-Protocol: chat\r\n\r\n", "HTTP/1.1 403 ")]
    public async Task ProcessProxyAcceptedSocket_WithRefusedRequest_RespondsWithErrorAndRecordsIt(string request, string expectedStatus)
    {
        using StubWebSocketListener listener = this.CreateListener();

        string response = await ExchangeAsync(listener, request);

        response.Should().StartWith(expectedStatus);
        listener.Metrics.TotalErrors.Should().Be(1);
        _guard.Received(1).Release(s_clientEndPoint);
    }

    [Theory]
    [InlineData("OPTIONS /route HTTP/1.1\r\nHost: a\r\n\r\n", "HTTP/1.1 204 ")]
    [InlineData("POST /route HTTP/1.1\r\nHost: a\r\n\r\n", "HTTP/1.1 405 ")]
    [InlineData("GET /route HTTP/1.1\r\nHost: a\r\nSec-WebSocket-Version: 8\r\n\r\n", "HTTP/1.1 200 ")]
    public async Task ProcessProxyAcceptedSocket_WithRequestForARoute_AnswersBeforeTheUpgradeChecks(string request, string expectedStatus)
    {
        using StubWebSocketListener listener = this.CreateListener();

        string response = await ExchangeAsync(listener, request);

        response.Should().StartWith(expectedStatus);
        listener.Metrics.TotalErrors.Should().Be(0);
        _guard.Received(1).Release(s_clientEndPoint);
    }

    [Fact]
    public async Task ProcessProxyAcceptedSocket_WhenHeaderFillsTheLimitWithoutEnding_ClosesWithoutResponse()
    {
        using StubWebSocketListener listener = this.CreateListener();
        string request = "GET /ws HTTP/1.1\r\nHost: a\r\nX-Pad: ";

        string response = await ExchangeAsync(listener, request + new string('p', 1024 - request.Length));

        response.Should().BeEmpty();
        listener.Metrics.TotalErrors.Should().Be(1);
        _guard.Received(1).Release(s_clientEndPoint);
    }

    [Fact]
    public async Task ProcessProxyAcceptedSocket_WhenNoRequestedSubProtocolIsServed_ClosesWithoutResponse()
    {
        using StubWebSocketListener listener = this.CreateListener();

        string response = await ExchangeAsync(
            listener, "GET /ws HTTP/1.1\r\n" + UpgradeFields + "Sec-WebSocket-Protocol: chat, nalix.v10\r\n\r\n");

        response.Should().BeEmpty();
        listener.Metrics.TotalErrors.Should().Be(1);
        _guard.Received(1).Release(s_clientEndPoint);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(400)]
    public async Task ProcessProxyAcceptedSocket_WithRequestedSubProtocol_SendsTheWholeSwitchingProtocolsResponse(int length)
    {
        string subProtocol = new('s', length);
        _webSocket.Options.SubProtocol = subProtocol;
        using StubWebSocketListener listener = this.CreateListener();

        string response = await ExchangeAsync(
            listener, "GET /ws HTTP/1.1\r\n" + UpgradeFields + $"Sec-WebSocket-Protocol: chat, {subProtocol}\r\n\r\n");

        response.Should().StartWith(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\nSec-WebSocket-Protocol: {subProtocol}\r\n\r\n");
        listener.Metrics.TotalErrors.Should().Be(0);
        _guard.DidNotReceive().Release(Arg.Any<IPEndPoint>());
    }

    [Fact]
    public async Task ProcessAcceptedSocket_WhenForwardedHeaderComesFromUntrustedPeer_ClosesWithoutResponse()
    {
        _forwarded.Options.Enabled = true;
        _forwarded.Options.RequireTrustedProxy = true;
        using StubWebSocketListener listener = this.CreateListener();

        string response = await ExchangeAsync(
            listener, "GET /ws HTTP/1.1\r\n" + UpgradeFields + "X-Real-IP: 203.0.113.7\r\n\r\n", throughProxyProtocol: false);

        response.Should().BeEmpty();
        listener.Metrics.TotalLimiterRejections.Should().Be(1);
        _guard.Received(1).Release(Arg.Is<IPEndPoint>(ep => ep.Address.Equals(IPAddress.Loopback)));
    }

    [Fact]
    public async Task ProcessAcceptedSocket_WhenForwardedClientIsOverItsLimit_ReleasesOnlyThePhysicalSlot()
    {
        _forwarded.Options.Enabled = true;
        _ = _guard.IsTrustedProxy(Arg.Any<IPEndPoint?>()).Returns(true);
        _ = _guard.TryAccept(Arg.Is<IPEndPoint>(ep => !ep.Address.Equals(IPAddress.Loopback))).Returns(false);
        using StubWebSocketListener listener = this.CreateListener();

        string response = await ExchangeAsync(
            listener, "GET /ws HTTP/1.1\r\n" + UpgradeFields + "X-Real-IP: 203.0.113.7\r\n\r\n", throughProxyProtocol: false);

        response.Should().BeEmpty();
        listener.Metrics.TotalLimiterRejections.Should().Be(1);
        _guard.Received(1).Release(Arg.Any<IPEndPoint>());
        _guard.Received(1).Release(Arg.Is<IPEndPoint>(ep => ep.Address.Equals(IPAddress.Loopback)));
    }

    [Fact]
    public async Task ProcessAcceptedSocket_WhenForwardedClientIsAccepted_MovesTheSlotToTheClientBeforeResponding()
    {
        _forwarded.Options.Enabled = true;
        _ = _guard.IsTrustedProxy(Arg.Any<IPEndPoint?>()).Returns(true);
        using StubWebSocketListener listener = this.CreateListener();

        string response = await ExchangeAsync(
            listener, "GET /ws HTTP/1.1\r\n" + UpgradeFields + "X-Real-IP: 203.0.113.7\r\n\r\n", throughProxyProtocol: false);

        response.Should().StartWith("HTTP/1.1 101 ");
        _guard.Received(1).TryAccept(Arg.Is<IPEndPoint>(ep => ep.Address.Equals(IPAddress.Parse("203.0.113.7"))));
        _guard.Received(1).Release(Arg.Any<IPEndPoint>());
        _guard.Received(1).Release(Arg.Is<IPEndPoint>(ep => ep.Address.Equals(IPAddress.Loopback)));
    }

    private StubWebSocketListener CreateListener()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        _ = protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        _ = protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());

        StubWebSocketListener listener = new(protocol, Substitute.For<IConnectionHub>(), _guard);
        listener.MapGet("/route", static (in HttpRequestView _, ref HttpResponseWriter response) => response.Write("ok"u8));
        return listener;
    }

    /// <summary>
    /// Hands <paramref name="request"/> to the listener on a real socket and returns everything it sends until it
    /// closes. The listener is not activated, so an upgraded connection is closed right after its 101 response.
    /// </summary>
    private static async Task<string> ExchangeAsync(StubWebSocketListener listener, string request, bool throughProxyProtocol = true)
    {
        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(1);

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);
        using Socket server = await acceptor.AcceptAsync();

        byte[] bytes = Encoding.ASCII.GetBytes(request);
        if (throughProxyProtocol)
        {
            _ = listener.ProcessProxyAcceptedSocket(server, s_clientEndPoint, 0, bytes, bytes.Length);
        }
        else
        {
            _ = listener.ProcessAcceptedSocket(server, ObjectPoolManager.Shared.Get<PooledAcceptContext>());
            _ = await client.SendAsync(bytes, SocketFlags.None);
        }

        using MemoryStream received = new();
        byte[] buffer = new byte[1024];
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        while (true)
        {
            int read;
            try
            {
                read = await client.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
            }
            catch (SocketException)
            {
                read = 0;
            }

            if (read == 0)
            {
                break;
            }

            received.Write(buffer, 0, read);
        }

        return Encoding.Latin1.GetString(received.ToArray());
    }
}
