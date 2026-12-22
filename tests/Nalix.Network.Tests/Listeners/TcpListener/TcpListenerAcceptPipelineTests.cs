// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Listeners.Tcp;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.TcpListener;

/// <summary>
/// Covers what an activated <see cref="TcpListenerBase"/> does with sockets still waiting for a PROXY header and with
/// connections the process channel cannot take.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class TcpListenerAcceptPipelineTests : IDisposable
{
    private readonly ConfigurationOptionsScope<ProxyProtocolOptions> _proxy = new();
    private readonly ConfigurationOptionsScope<NetworkSocketOptions> _socket = new();
    private readonly IProtocol _protocol = Substitute.For<IProtocol>();
    private readonly IConnectionGuard _guard = Substitute.For<IConnectionGuard>();

    private sealed class StubTcpListener(IProtocol protocol, IConnectionGuard guard)
        : TcpListenerBase((ushort)TestPorts.Next(), protocol, Substitute.For<IConnectionHub>(), guard)
    {
        public int Port => _port;

        public void BeginProxyHeaderRead(Socket socket)
        {
            _ = _proxyReader.TryReservePending();
            _proxyReader.BeginRead(socket);
        }

        public int PendingProxies
        {
            get
            {
                using MemoryStream stream = new();
                using (Utf8JsonWriter writer = new(stream))
                {
                    this.WriteReportData(writer);
                }

                using JsonDocument report = JsonDocument.Parse(stream.ToArray());
                return report.RootElement.GetProperty("Metrics").GetProperty("PendingProxyConnections").GetInt32();
            }
        }
    }

    public TcpListenerAcceptPipelineTests()
    {
        _ = _protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        _ = _protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());
        _ = _guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        _ = _guard.IsTrustedProxy(Arg.Any<IPEndPoint?>()).Returns(true);
    }

    public void Dispose()
    {
        _socket.Dispose();
        _proxy.Dispose();
    }

    [Fact]
    public async Task Activate_WhenProxyHeaderNeverArrives_ClosesTheSocketAfterTheHeaderTimeout()
    {
        this.EnableProxyProtocol(headerTimeoutMs: 200);
        using StubTcpListener listener = new(_protocol, _guard);
        listener.Activate();
        using Socket client = await ConnectAsync(listener);

        await AssertClosedByPeerAsync(client);

        SpinWait.SpinUntil(() => listener.Metrics.TotalProxyProtocolErrors == 1, 5_000).Should().BeTrue();
        listener.PendingProxies.Should().Be(0);
        _guard.DidNotReceive().TryAccept(Arg.Any<IPEndPoint>());
    }

    [Fact]
    public async Task Deactivate_WithSocketWaitingForItsProxyHeader_ClosesItAndCanBeActivatedAgain()
    {
        this.EnableProxyProtocol(headerTimeoutMs: 30_000);
        using StubTcpListener listener = new(_protocol, _guard);
        listener.Activate();
        using Socket client = await ConnectAsync(listener);
        SpinWait.SpinUntil(() => listener.PendingProxies == 1, 5_000).Should().BeTrue();

        listener.Deactivate();

        await AssertClosedByPeerAsync(client);
        SpinWait.SpinUntil(() => listener.PendingProxies == 0, 5_000).Should().BeTrue();

        listener.Activate();
        using Socket next = await ConnectAsync(listener);
        SpinWait.SpinUntil(() => listener.PendingProxies == 1, 5_000).Should().BeTrue();
    }

    [Fact]
    public async Task BeginRead_AfterDeactivateClosedTheWaitingSockets_ClosesTheSocket()
    {
        this.EnableProxyProtocol(headerTimeoutMs: 30_000);
        using StubTcpListener listener = new(_protocol, _guard);
        listener.Activate();
        listener.Deactivate();

        // An accept worker can finish its accept just before Deactivate and start the header read just after it.
        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(1);
        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);
        using Socket server = await acceptor.AcceptAsync();
        listener.BeginProxyHeaderRead(server);

        await AssertClosedByPeerAsync(client);
        listener.PendingProxies.Should().Be(0);
    }

    [Fact]
    public async Task CreateConnection_WhenPendingProxyHeadersAreAtTheCap_ClosesTheNewSocketOnly()
    {
        this.EnableProxyProtocol(headerTimeoutMs: 30_000);
        _proxy.Options.MaxPendingProxyConnections = 1;
        using StubTcpListener listener = new(_protocol, _guard);
        listener.Activate();
        using Socket waiting = await ConnectAsync(listener);
        SpinWait.SpinUntil(() => listener.PendingProxies == 1, 5_000).Should().BeTrue();

        using Socket refused = await ConnectAsync(listener);

        await AssertClosedByPeerAsync(refused);
        listener.Metrics.TotalLimiterRejections.Should().Be(1);
        listener.PendingProxies.Should().Be(1);
    }

    [Fact]
    public void DispatchConnection_WhenProcessChannelIsFull_DisconnectsTheNewConnection()
    {
        _socket.Options.ProcessChannelCapacity = 1;
        using ManualResetEventSlim accepting = new();
        using ManualResetEventSlim release = new();
        _protocol.When(p => p.OnAccept(Arg.Any<IConnection>(), Arg.Any<CancellationToken>())).Do(call =>
        {
            accepting.Set();
            _ = release.Wait(TimeSpan.FromSeconds(10));
        });
        using StubTcpListener listener = new(_protocol, _guard);
        listener.Activate();
        IConnection processing = Substitute.For<IConnection>();
        IConnection queued = Substitute.For<IConnection>();
        IConnection dropped = Substitute.For<IConnection>();

        listener.DISPATCH_CONNECTION(processing);
        accepting.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
        listener.DISPATCH_CONNECTION(queued);
        listener.DISPATCH_CONNECTION(dropped);

        listener.ProcessChannelCount.Should().Be(1);
        listener.Metrics.TotalQueueFullRejections.Should().Be(1);
        dropped.Received(1).Disconnect(Arg.Any<string?>());
        queued.DidNotReceive().Disconnect(Arg.Any<string?>());

        release.Set();
        SpinWait.SpinUntil(() => listener.Metrics.TotalAccepted == 2, 5_000).Should().BeTrue("the queued connection is still processed");
    }

    [Fact]
    public void DispatchConnection_BeforeActivateOrAfterDispose_DisposesTheConnection()
    {
        StubTcpListener listener = new(_protocol, _guard);
        IConnection early = Substitute.For<IConnection>();
        IConnection late = Substitute.For<IConnection>();

        listener.DISPATCH_CONNECTION(early);
        listener.Activate();
        listener.Dispose();
        listener.DISPATCH_CONNECTION(late);

        early.Received(1).Dispose();
        late.Received(1).Dispose();
        listener.Metrics.TotalQueueFullRejections.Should().Be(0);
    }

    [Fact]
    public void DispatchConnection_AfterDeactivate_DisconnectsTheConnection()
    {
        using StubTcpListener listener = new(_protocol, _guard);
        listener.Activate();
        listener.Deactivate();
        IConnection late = Substitute.For<IConnection>();

        listener.DISPATCH_CONNECTION(late);

        late.Received(1).Disconnect(Arg.Any<string?>());
        listener.Metrics.TotalQueueFullRejections.Should().Be(1);
    }

    private void EnableProxyProtocol(int headerTimeoutMs)
    {
        _proxy.Options.Enabled = true;
        _proxy.Options.RequireTrustedProxy = true;
        _proxy.Options.HeaderTimeoutMs = headerTimeoutMs;
    }

    private static async Task<Socket> ConnectAsync(StubTcpListener listener)
    {
        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, listener.Port);
        return client;
    }

    private static async Task AssertClosedByPeerAsync(Socket client)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        int read;
        try
        {
            read = await client.ReceiveAsync(new byte[1], SocketFlags.None, cts.Token);
        }
        catch (SocketException)
        {
            read = 0;
        }

        read.Should().Be(0, "the listener closes the socket without sending anything");
    }
}
